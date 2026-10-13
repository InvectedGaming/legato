//! RFC 7807 problems with the stable `code` (API.md "Errors"), the field validator, and strict request-body reading
//! (BEHAVIOUR.md 13: exact property names, no unknown or repeated properties, JSON numbers and booleans, exact enum strings).

use serde::de::{self, Deserializer, MapAccess, SeqAccess, Visitor};
use serde::Deserialize;
use serde_json::{json, Map, Value};
use std::fmt;

#[derive(Debug)]
pub struct ApiError {
    pub status: u16,
    pub code: &'static str,
    pub detail: String,
    pub errors: Option<Vec<(String, Vec<String>)>>,
}

impl ApiError {
    pub fn new(status: u16, code: &'static str, detail: impl Into<String>) -> Self {
        ApiError { status, code, detail: detail.into(), errors: None }
    }

    pub fn bad_request(detail: impl Into<String>) -> Self {
        Self::new(400, "bad_request", detail)
    }

    pub fn not_found(detail: impl Into<String>) -> Self {
        Self::new(404, "not_found", detail)
    }

    pub fn conflict(detail: impl Into<String>) -> Self {
        Self::new(409, "conflict", detail)
    }

    /// 400 validation_failed with one field.
    pub fn field(field: &str, message: impl Into<String>) -> Self {
        let mut v = Validator::default();
        v.add(field, message);
        v.into_error()
    }

    pub fn title(&self) -> &'static str {
        if self.errors.is_some() {
            return "Validation failed";
        }
        title_for(self.status)
    }

    pub fn body(&self, instance: &str) -> Value {
        let mut m = Map::new();
        m.insert("type".into(), json!("about:blank"));
        m.insert("title".into(), json!(self.title()));
        m.insert("status".into(), json!(self.status));
        m.insert("detail".into(), json!(self.detail));
        m.insert("instance".into(), json!(instance));
        m.insert("code".into(), json!(self.code));
        if let Some(errs) = &self.errors {
            let mut e = Map::new();
            for (k, v) in errs {
                e.insert(k.clone(), json!(v));
            }
            m.insert("errors".into(), Value::Object(e));
        }
        Value::Object(m)
    }
}

pub fn title_for(status: u16) -> &'static str {
    match status {
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        415 => "Unsupported Media Type",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        _ => "Error",
    }
}

pub type ApiResult<T> = Result<T, ApiError>;

/// Collects field errors; `check` turns them into one 400 validation_failed.
#[derive(Default)]
pub struct Validator {
    errors: Vec<(String, Vec<String>)>,
}

fn fmt_num(x: f64) -> String {
    legato_core::sonar::format_number(x)
}

impl Validator {
    pub fn add(&mut self, field: &str, message: impl Into<String>) {
        let m = message.into();
        match self.errors.iter_mut().find(|(f, _)| f == field) {
            Some((_, v)) => v.push(m),
            None => self.errors.push((field.to_string(), vec![m])),
        }
    }

    pub fn range(&mut self, field: &str, value: Option<f64>, min: f64, max: f64) {
        if let Some(v) = value {
            if !v.is_finite() || v < min || v > max {
                self.add(field, format!("Must be between {} and {}.", fmt_num(min), fmt_num(max)));
            }
        }
    }

    /// Display-name rules: at most `max` characters after trimming, no control characters.
    pub fn name(&mut self, field: &str, value: Option<&str>, max: usize) {
        let Some(v) = value else { return };
        let t = v.trim();
        if legato_core::names::utf16_len(t) > max {
            self.add(field, format!("Must be at most {max} characters."));
        }
        if legato_core::names::has_control(t) {
            self.add(field, "Must not contain control characters.");
        }
    }

    pub fn into_error(self) -> ApiError {
        ApiError { status: 400, code: "validation_failed", detail: "One or more fields are invalid.".into(), errors: Some(self.errors) }
    }

    pub fn check(&mut self) -> ApiResult<()> {
        if self.errors.is_empty() {
            Ok(())
        } else {
            Err(std::mem::take(self).into_error())
        }
    }
}

// ---------- strict JSON ----------

struct Strict(Value);

impl<'de> Deserialize<'de> for Strict {
    fn deserialize<D: Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        d.deserialize_any(StrictVisitor).map(Strict)
    }
}

struct StrictVisitor;

impl<'de> Visitor<'de> for StrictVisitor {
    type Value = Value;

    fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
        f.write_str("JSON")
    }
    fn visit_bool<E>(self, v: bool) -> Result<Value, E> {
        Ok(Value::Bool(v))
    }
    fn visit_i64<E>(self, v: i64) -> Result<Value, E> {
        Ok(Value::from(v))
    }
    fn visit_u64<E>(self, v: u64) -> Result<Value, E> {
        Ok(Value::from(v))
    }
    fn visit_f64<E: de::Error>(self, v: f64) -> Result<Value, E> {
        serde_json::Number::from_f64(v).map(Value::Number).ok_or_else(|| E::custom("invalid number"))
    }
    fn visit_str<E>(self, v: &str) -> Result<Value, E> {
        Ok(Value::String(v.to_string()))
    }
    fn visit_string<E>(self, v: String) -> Result<Value, E> {
        Ok(Value::String(v))
    }
    fn visit_unit<E>(self) -> Result<Value, E> {
        Ok(Value::Null)
    }
    fn visit_none<E>(self) -> Result<Value, E> {
        Ok(Value::Null)
    }
    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Value, A::Error> {
        let mut v = Vec::new();
        while let Some(Strict(x)) = seq.next_element()? {
            v.push(x);
        }
        Ok(Value::Array(v))
    }
    fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Value, A::Error> {
        let mut m = Map::new();
        while let Some(k) = map.next_key::<String>()? {
            if m.contains_key(&k) {
                return Err(de::Error::custom(format!("Property '{k}' appears more than once in one object.")));
            }
            let Strict(v) = map.next_value()?;
            m.insert(k, v);
        }
        Ok(Value::Object(m))
    }
}

/// Parses JSON and rejects a property repeated within one object.
pub fn parse_strict(bytes: &[u8]) -> Result<Value, String> {
    let mut de = serde_json::Deserializer::from_slice(bytes);
    let Strict(v) = Strict::deserialize(&mut de).map_err(|e| e.to_string())?;
    de.end().map_err(|e| e.to_string())?;
    Ok(v)
}

/// A request object: unknown properties are 400, values are read with exact types.
pub struct Obj<'a> {
    map: &'a Map<String, Value>,
    path: String,
}

fn wrong(path: &str, key: &str, what: &str) -> ApiError {
    let p = if path.is_empty() { key.to_string() } else { format!("{path}.{key}") };
    ApiError::bad_request(format!("The JSON value of '{p}' could not be converted: expected {what}."))
}

impl<'a> Obj<'a> {
    /// `v` must be an object with only `allowed` properties.
    pub fn new(v: &'a Value, path: &str, allowed: &[&str]) -> ApiResult<Obj<'a>> {
        let Value::Object(map) = v else {
            return Err(ApiError::bad_request(if path.is_empty() {
                "The request body must be a JSON object.".to_string()
            } else {
                format!("'{path}' must be a JSON object.")
            }));
        };
        for k in map.keys() {
            if !allowed.contains(&k.as_str()) {
                let p = if path.is_empty() { k.clone() } else { format!("{path}.{k}") };
                return Err(ApiError::bad_request(format!("The JSON property '{p}' could not be mapped to any member.")));
            }
        }
        Ok(Obj { map, path: path.to_string() })
    }

    fn get(&self, k: &str) -> Option<&'a Value> {
        self.map.get(k).filter(|v| !v.is_null())
    }

    pub fn f64(&self, k: &str) -> ApiResult<Option<f64>> {
        match self.get(k) {
            None => Ok(None),
            Some(Value::Number(n)) => Ok(n.as_f64()),
            Some(_) => Err(wrong(&self.path, k, "a number")),
        }
    }

    pub fn int(&self, k: &str) -> ApiResult<Option<i64>> {
        match self.get(k) {
            None => Ok(None),
            Some(Value::Number(n)) => match n.as_i64().filter(|i| i32::try_from(*i).is_ok()) {
                Some(i) => Ok(Some(i)),
                None => Err(wrong(&self.path, k, "an integer")),
            },
            Some(_) => Err(wrong(&self.path, k, "an integer")),
        }
    }

    pub fn bool(&self, k: &str) -> ApiResult<Option<bool>> {
        match self.get(k) {
            None => Ok(None),
            Some(Value::Bool(b)) => Ok(Some(*b)),
            Some(_) => Err(wrong(&self.path, k, "true or false")),
        }
    }

    pub fn str(&self, k: &str) -> ApiResult<Option<&'a str>> {
        match self.get(k) {
            None => Ok(None),
            Some(Value::String(s)) => Ok(Some(s)),
            Some(_) => Err(wrong(&self.path, k, "a string")),
        }
    }

    /// An enum string matched exactly.
    pub fn enumeration<T>(&self, k: &str, parse: impl Fn(&str) -> Option<T>) -> ApiResult<Option<T>> {
        match self.get(k) {
            None => Ok(None),
            Some(Value::String(s)) => parse(s).map(Some).ok_or_else(|| wrong(&self.path, k, "a known value")),
            Some(_) => Err(wrong(&self.path, k, "a string")),
        }
    }

    pub fn obj(&self, k: &str, allowed: &[&str]) -> ApiResult<Option<Obj<'a>>> {
        match self.get(k) {
            None => Ok(None),
            Some(v) => {
                let p = if self.path.is_empty() { k.to_string() } else { format!("{}.{k}", self.path) };
                Obj::new(v, &p, allowed).map(Some)
            }
        }
    }

    pub fn array(&self, k: &str) -> ApiResult<Option<&'a Vec<Value>>> {
        match self.get(k) {
            None => Ok(None),
            Some(Value::Array(a)) => Ok(Some(a)),
            Some(_) => Err(wrong(&self.path, k, "an array")),
        }
    }

    /// The raw value (null included), for opaque properties.
    pub fn raw(&self, k: &str) -> Option<&'a Value> {
        self.map.get(k)
    }
}
