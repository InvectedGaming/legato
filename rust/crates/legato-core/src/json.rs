//! JSON helpers shared by the file readers and the server.

use serde_json::{Map, Number, Value};

/// Writes integral finite floats as integers (`100` instead of `100.0`), as .NET and JavaScript print them. Numbers compare by
/// value everywhere, so this only keeps the files and responses readable and identical to the .NET output. Negative zero is
/// kept as `-0.0` (a rounded -0.004 dB is -0, as .NET writes it).
pub fn tidy_numbers(v: &mut Value) {
    match v {
        Value::Number(n) => {
            if let Some(f) = n.as_f64() {
                if n.is_f64() && f.is_finite() && f.fract() == 0.0 && f.abs() < 1e15 && !(f == 0.0 && f.is_sign_negative()) {
                    *n = Number::from(f as i64);
                }
            }
        }
        Value::Array(a) => a.iter_mut().for_each(tidy_numbers),
        Value::Object(m) => m.values_mut().for_each(tidy_numbers),
        _ => {}
    }
}

/// A float as a JSON value (non-finite becomes null, which never happens for normalized values).
pub fn num(x: f64) -> Value {
    Number::from_f64(x).map(Value::Number).unwrap_or(Value::Null)
}

/// Reader for the shared file formats (settings.json, presets.json) with System.Text.Json's rules, which docs/BEHAVIOUR.md
/// section 10.3 makes normative: property names match exactly, unknown properties are ignored, `null` for an object or string
/// means "not set", and a value of the wrong JSON type makes the whole document invalid (`Err`).
pub struct FileObj<'a> {
    pub map: &'a Map<String, Value>,
    path: String,
}

pub type FileResult<T> = Result<T, String>;

impl<'a> FileObj<'a> {
    /// `None` for null.
    pub fn from(v: &'a Value, path: &str) -> FileResult<Option<FileObj<'a>>> {
        match v {
            Value::Null => Ok(None),
            Value::Object(map) => Ok(Some(FileObj { map, path: path.to_string() })),
            _ => Err(format!("{path}: expected an object")),
        }
    }

    fn p(&self, key: &str) -> String {
        if self.path.is_empty() {
            key.to_string()
        } else {
            format!("{}.{}", self.path, key)
        }
    }

    pub fn get(&self, key: &str) -> Option<&'a Value> {
        self.map.get(key)
    }

    /// A number (not null: a value type in .NET).
    pub fn f64(&self, key: &str) -> FileResult<Option<f64>> {
        match self.map.get(key) {
            None => Ok(None),
            Some(Value::Number(n)) => n.as_f64().map(Some).ok_or_else(|| format!("{}: not a number", self.p(key))),
            Some(_) => Err(format!("{}: expected a number", self.p(key))),
        }
    }

    /// A 32-bit integer.
    pub fn i32(&self, key: &str) -> FileResult<Option<i64>> {
        match self.map.get(key) {
            None => Ok(None),
            Some(Value::Number(n)) => match n.as_i64() {
                Some(i) if i32::try_from(i).is_ok() => Ok(Some(i)),
                _ => Err(format!("{}: expected an integer", self.p(key))),
            },
            Some(_) => Err(format!("{}: expected an integer", self.p(key))),
        }
    }

    pub fn bool(&self, key: &str) -> FileResult<Option<bool>> {
        match self.map.get(key) {
            None => Ok(None),
            Some(Value::Bool(b)) => Ok(Some(*b)),
            Some(_) => Err(format!("{}: expected true or false", self.p(key))),
        }
    }

    /// A string; null counts as not set.
    pub fn str(&self, key: &str) -> FileResult<Option<&'a str>> {
        match self.map.get(key) {
            None | Some(Value::Null) => Ok(None),
            Some(Value::String(s)) => Ok(Some(s)),
            Some(_) => Err(format!("{}: expected a string", self.p(key))),
        }
    }

    /// Present with an explicit null (as opposed to missing).
    pub fn is_null(&self, key: &str) -> bool {
        matches!(self.map.get(key), Some(Value::Null))
    }

    /// An object; null counts as not set.
    pub fn obj(&self, key: &str) -> FileResult<Option<FileObj<'a>>> {
        match self.map.get(key) {
            None => Ok(None),
            Some(v) => FileObj::from(v, &self.p(key)),
        }
    }

    /// An array; null counts as not set.
    pub fn arr(&self, key: &str) -> FileResult<Option<&'a Vec<Value>>> {
        match self.map.get(key) {
            None | Some(Value::Null) => Ok(None),
            Some(Value::Array(a)) => Ok(Some(a)),
            Some(_) => Err(format!("{}: expected an array", self.p(key))),
        }
    }

    /// An enum name, matched in any letter case; never a number.
    pub fn enumeration<T>(&self, key: &str, parse: impl Fn(&str) -> Option<T>) -> FileResult<Option<T>> {
        match self.map.get(key) {
            None => Ok(None),
            Some(Value::String(s)) => parse(s).map(Some).ok_or_else(|| format!("{}: unknown value '{s}'", self.p(key))),
            Some(_) => Err(format!("{}: expected an enum name", self.p(key))),
        }
    }

    /// A nullable enum: null counts as not set.
    pub fn nullable_enumeration<T>(&self, key: &str, parse: impl Fn(&str) -> Option<T>) -> FileResult<Option<T>> {
        if self.is_null(key) {
            return Ok(None);
        }
        self.enumeration(key, parse)
    }

    pub fn path(&self) -> &str {
        &self.path
    }
}
