//! docs/BEHAVIOUR.md 17: effect chains. The catalog (spec/effects.catalog.json, embedded), the stage and chain model, request
//! parsing and validation of stage params, the settings-file shape (10.4), the default chains and the migration from the
//! version 4 fields (17.4), and the legacy views (API.md "Legacy endpoints on chains").

use crate::eq::{self, EqBand, EqValues, FilterType};
use crate::json::{num, FileObj, FileResult};
use crate::mic::{self, CompressorMode, MicProcessing};
use crate::model::{Category, ChannelId};
use crate::settings::ChannelEq;
use serde_json::{json, Map, Value};
use std::sync::OnceLock;

/// Stage types, in catalog order.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum EffectType {
    Gain,
    HighPass,
    LowPass,
    Denoiser,
    Gate,
    Expander,
    Eq,
    Compressor,
    Limiter,
    DeEsser,
    Saturation,
}

impl EffectType {
    pub const ALL: [EffectType; 11] = [
        Self::Gain,
        Self::HighPass,
        Self::LowPass,
        Self::Denoiser,
        Self::Gate,
        Self::Expander,
        Self::Eq,
        Self::Compressor,
        Self::Limiter,
        Self::DeEsser,
        Self::Saturation,
    ];

    /// API id ("highPass").
    pub fn wire(self) -> &'static str {
        match self {
            Self::Gain => "gain",
            Self::HighPass => "highPass",
            Self::LowPass => "lowPass",
            Self::Denoiser => "denoiser",
            Self::Gate => "gate",
            Self::Expander => "expander",
            Self::Eq => "eq",
            Self::Compressor => "compressor",
            Self::Limiter => "limiter",
            Self::DeEsser => "deEsser",
            Self::Saturation => "saturation",
        }
    }

    /// Declared name, as written in settings files ("HighPass").
    pub fn name(self) -> &'static str {
        match self {
            Self::Gain => "Gain",
            Self::HighPass => "HighPass",
            Self::LowPass => "LowPass",
            Self::Denoiser => "Denoiser",
            Self::Gate => "Gate",
            Self::Expander => "Expander",
            Self::Eq => "Eq",
            Self::Compressor => "Compressor",
            Self::Limiter => "Limiter",
            Self::DeEsser => "DeEsser",
            Self::Saturation => "Saturation",
        }
    }

    pub fn parse_api(s: &str) -> Option<Self> {
        Self::ALL.into_iter().find(|t| t.wire() == s)
    }

    pub fn parse_file(s: &str) -> Option<Self> {
        Self::ALL.into_iter().find(|t| t.name().eq_ignore_ascii_case(s))
    }

    pub fn def(self) -> &'static EffectDef {
        catalog().def(self)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ParamType {
    Number,
    Enum,
    EqBands,
    Preset,
}

#[derive(Clone, Debug)]
pub struct ParamDef {
    pub key: String,
    pub ty: ParamType,
    pub min: f64,
    pub max: f64,
    /// Number default (enum: the option index).
    pub default: f64,
    pub options: Vec<String>,
}

impl ParamDef {
    pub fn clamp(&self, v: f64) -> f64 {
        match self.ty {
            ParamType::Number if v.is_finite() => v.clamp(self.min, self.max),
            ParamType::Number => self.default,
            ParamType::Enum if v.is_finite() && v >= 0.0 && (v as usize) < self.options.len() => v.trunc(),
            _ => self.default,
        }
    }
}

#[derive(Clone, Debug)]
pub struct EffectDef {
    pub ty: EffectType,
    pub allowed_mic: bool,
    pub allowed_app: bool,
    pub singleton: bool,
    pub latency_ms: f64,
    pub params: Vec<ParamDef>,
}

impl EffectDef {
    pub fn allowed_on(&self, c: ChannelId) -> bool {
        if c == ChannelId::Mic {
            self.allowed_mic
        } else {
            self.allowed_app
        }
    }

    /// Index of a number or enum param.
    pub fn index(&self, key: &str) -> Option<usize> {
        self.params.iter().position(|p| p.key == key && matches!(p.ty, ParamType::Number | ParamType::Enum))
    }

    pub fn param(&self, key: &str) -> Option<&ParamDef> {
        self.params.iter().find(|p| p.key == key)
    }

    /// Default number/enum values in catalog order (eq: empty).
    fn default_nums(&self) -> Vec<f64> {
        if self.ty == EffectType::Eq {
            return Vec::new();
        }
        self.params.iter().map(|p| p.default).collect()
    }
}

/// One stage of a default chain (spec `defaultChains`).
#[derive(Clone, Debug)]
pub struct DefaultStage {
    pub id: String,
    pub ty: EffectType,
    pub params: Map<String, Value>,
}

#[derive(Clone, Debug)]
pub struct Catalog {
    pub max_stages: usize,
    pub effects: Vec<EffectDef>,
    /// `effects` as in the spec file (GET /effects).
    pub effects_json: Value,
    mic_default: (bool, Vec<DefaultStage>),
    app_default: (bool, Vec<DefaultStage>),
}

impl Catalog {
    pub fn def(&self, ty: EffectType) -> &EffectDef {
        self.effects.iter().find(|d| d.ty == ty).expect("every type is in the catalog")
    }
}

/// The embedded catalog (spec/effects.catalog.json). Parsed once; a bad file is a build bug and panics loudly.
pub fn catalog() -> &'static Catalog {
    static C: OnceLock<Catalog> = OnceLock::new();
    C.get_or_init(|| parse_catalog(include_str!("../../../../spec/effects.catalog.json")).expect("spec/effects.catalog.json"))
}

pub fn max_stages() -> usize {
    catalog().max_stages
}

fn parse_catalog(text: &str) -> Result<Catalog, String> {
    let v: Value = serde_json::from_str(text).map_err(|e| e.to_string())?;
    let max_stages = v["maxStages"].as_u64().ok_or("maxStages")? as usize;
    let list = v["effects"].as_array().ok_or("effects")?;
    let mut effects = Vec::new();
    for e in list {
        let tys = e["type"].as_str().ok_or("type")?;
        let ty = EffectType::parse_api(tys).ok_or_else(|| format!("unknown type {tys}"))?;
        let allowed: Vec<&str> = e["allowedOn"].as_array().ok_or("allowedOn")?.iter().filter_map(Value::as_str).collect();
        let mut params = Vec::new();
        for p in e["params"].as_array().ok_or("params")? {
            let key = p["key"].as_str().ok_or("key")?.to_string();
            let pty = match p["type"].as_str() {
                Some("number") => ParamType::Number,
                Some("enum") => ParamType::Enum,
                Some("eqBands") => ParamType::EqBands,
                Some("preset") => ParamType::Preset,
                other => return Err(format!("{tys}.{key}: param type {other:?}")),
            };
            let options: Vec<String> =
                p["options"].as_array().map(|a| a.iter().filter_map(|o| o.as_str().map(str::to_string)).collect()).unwrap_or_default();
            let (min, max, default) = match pty {
                ParamType::Number => {
                    let min = p["min"].as_f64().ok_or("min")?;
                    let max = p["max"].as_f64().ok_or("max")?;
                    let d = p["default"].as_f64().ok_or("default")?;
                    if !(min <= d && d <= max) {
                        return Err(format!("{tys}.{key}: default outside the range"));
                    }
                    (min, max, d)
                }
                ParamType::Enum => {
                    let d = p["default"].as_str().ok_or("default")?;
                    let i = options.iter().position(|o| o == d).ok_or_else(|| format!("{tys}.{key}: default not an option"))?;
                    (0.0, (options.len() - 1) as f64, i as f64)
                }
                _ => (0.0, 0.0, 0.0),
            };
            params.push(ParamDef { key, ty: pty, min, max, default, options });
        }
        effects.push(EffectDef {
            ty,
            allowed_mic: allowed.contains(&"mic"),
            allowed_app: allowed.contains(&"app"),
            singleton: e["singleton"].as_bool().ok_or("singleton")?,
            latency_ms: e["latencyMs"].as_f64().ok_or("latencyMs")?,
            params,
        });
    }
    for t in EffectType::ALL {
        if !effects.iter().any(|d| d.ty == t) {
            return Err(format!("{} is missing from the catalog", t.wire()));
        }
    }
    let defaults = |k: &str| -> Result<(bool, Vec<DefaultStage>), String> {
        let d = &v["defaultChains"][k];
        let enabled = d["enabled"].as_bool().ok_or("defaultChains.enabled")?;
        let mut stages = Vec::new();
        for s in d["stages"].as_array().ok_or("defaultChains.stages")? {
            let ty = s["type"].as_str().and_then(EffectType::parse_api).ok_or("defaultChains type")?;
            stages.push(DefaultStage {
                id: s["id"].as_str().ok_or("defaultChains id")?.to_string(),
                ty,
                params: s["params"].as_object().cloned().unwrap_or_default(),
            });
        }
        Ok((enabled, stages))
    };
    Ok(Catalog { max_stages, mic_default: defaults("mic")?, app_default: defaults("app")?, effects_json: v["effects"].clone(), effects })
}

/// An eq stage's values (always `enabled: true`, `limiter: false`: the switch is the stage's, the limiter its own stage) and
/// its preset link.
#[derive(Clone, Debug, PartialEq)]
pub struct EqStage {
    pub preset_id: Option<String>,
    pub values: EqValues,
}

impl EqStage {
    pub fn flat() -> Self {
        EqStage { preset_id: None, values: EqValues::flat(Category::Mic) }
    }

    /// Takes values from a preset or the legacy view: the switch and the limiter are not part of the stage.
    pub fn set_values(&mut self, v: &EqValues) {
        let mut v = v.clone();
        v.normalize(Category::Mic);
        v.enabled = true;
        v.limiter = false;
        self.values = v;
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Stage {
    pub id: String,
    pub ty: EffectType,
    pub enabled: bool,
    /// Number and enum params of the type in catalog order (an enum as its option index). Empty for eq.
    pub nums: Vec<f64>,
    /// Eq stages only.
    pub eq: Option<EqStage>,
}

impl Stage {
    /// A stage with the catalog defaults, switched on.
    pub fn new(id: impl Into<String>, ty: EffectType) -> Stage {
        Stage { id: id.into(), ty, enabled: true, nums: ty.def().default_nums(), eq: (ty == EffectType::Eq).then(EqStage::flat) }
    }

    pub fn def(&self) -> &'static EffectDef {
        self.ty.def()
    }

    /// A number or enum param by key (eq tone values included). Panics on a key the type does not have (a programming error).
    pub fn num(&self, key: &str) -> f64 {
        if let Some(e) = &self.eq {
            return match key {
                "preamp" => e.values.preamp,
                "bassBoost" => e.values.bass_boost,
                "trebleBoost" => e.values.treble_boost,
                "voiceClarity" => e.values.voice_clarity,
                _ => panic!("eq has no number param {key}"),
            };
        }
        let i = self.def().index(key).unwrap_or_else(|| panic!("{} has no param {key}", self.ty.wire()));
        self.nums[i]
    }

    /// Sets a number or enum param (clamped to the catalog range).
    pub fn set_num(&mut self, key: &str, v: f64) {
        let def = self.def();
        if let Some(e) = &mut self.eq {
            let p = def.param(key).expect("eq param");
            let v = p.clamp(v);
            match key {
                "preamp" => e.values.preamp = v,
                "bassBoost" => e.values.bass_boost = v,
                "trebleBoost" => e.values.treble_boost = v,
                "voiceClarity" => e.values.voice_clarity = v,
                _ => panic!("eq has no number param {key}"),
            }
            return;
        }
        let i = def.index(key).unwrap_or_else(|| panic!("{} has no param {key}", self.ty.wire()));
        self.nums[i] = def.params[i].clamp(v);
    }

    pub fn compressor_mode(&self) -> CompressorMode {
        if self.num("mode") >= 1.0 {
            CompressorMode::Manual
        } else {
            CompressorMode::Simple
        }
    }

    /// Clamps every value into the catalog range (and the EQ values into theirs).
    pub fn normalize(&mut self) {
        let def = self.def();
        if self.ty == EffectType::Eq {
            self.nums.clear();
            let e = self.eq.get_or_insert_with(EqStage::flat);
            let v = e.values.clone();
            e.set_values(&v);
            for k in ["preamp", "bassBoost", "trebleBoost", "voiceClarity"] {
                let x = self.num(k);
                self.set_num(k, x);
            }
            return;
        }
        self.eq = None;
        let defaults = def.default_nums();
        self.nums.resize(defaults.len(), f64::NAN);
        for (i, p) in def.params.iter().enumerate() {
            self.nums[i] = p.clamp(self.nums[i]);
        }
    }

    /// The `params` object of the API: every param by key. `preset_exists` turns a dangling preset link into null.
    pub fn params_api(&self, preset_exists: &dyn Fn(&str) -> bool) -> Value {
        let mut m = Map::new();
        for p in &self.def().params {
            let v = match p.ty {
                ParamType::Number => num(self.num(&p.key)),
                ParamType::Enum => Value::String(p.options[self.num(&p.key) as usize].clone()),
                ParamType::EqBands => bands_api(&self.eq.as_ref().expect("eq").values),
                ParamType::Preset => {
                    json!(self.eq.as_ref().and_then(|e| e.preset_id.clone()).filter(|id| preset_exists(id)))
                }
            };
            m.insert(p.key.clone(), v);
        }
        Value::Object(m)
    }

    /// Settings-file shape (BEHAVIOUR.md 10.4).
    pub fn to_file(&self) -> Value {
        let mut m = Map::new();
        for p in &self.def().params {
            let v = match p.ty {
                ParamType::Number => num(self.num(&p.key)),
                ParamType::Enum => Value::String(pascal(&p.options[self.num(&p.key) as usize])),
                ParamType::EqBands => self.eq.as_ref().expect("eq").values.to_file()["bands"].clone(),
                ParamType::Preset => json!(self.eq.as_ref().and_then(|e| e.preset_id.clone())),
            };
            m.insert(p.key.clone(), v);
        }
        json!({ "id": self.id, "type": self.ty.name(), "enabled": self.enabled, "params": m })
    }

    /// Applies validated edits (not the preset: the caller applies a preset first).
    pub fn apply_edit(&mut self, e: &StageEdit) {
        for (k, v) in &e.nums {
            self.set_num(k, *v);
        }
        if let Some(eq) = &mut self.eq {
            for b in &e.bands {
                let Some(band) = eq.values.bands.get_mut(b.index) else { continue };
                if let Some(x) = b.enabled {
                    band.enabled = x;
                }
                if let Some(x) = b.ty {
                    band.ty = x;
                }
                if let Some(x) = b.frequency {
                    band.frequency = x;
                }
                if let Some(x) = b.gain {
                    band.gain = x;
                }
                if let Some(x) = b.q {
                    band.q = x;
                }
            }
            let v = eq.values.clone();
            eq.set_values(&v);
        }
    }
}

fn pascal(s: &str) -> String {
    let mut c = s.chars();
    match c.next() {
        Some(f) => f.to_uppercase().collect::<String>() + c.as_str(),
        None => String::new(),
    }
}

fn bands_api(v: &EqValues) -> Value {
    v.to_api()["bands"].clone()
}

/// One band change of an eq stage edit.
#[derive(Clone, Debug, Default)]
pub struct BandEdit {
    pub index: usize,
    pub enabled: Option<bool>,
    pub ty: Option<FilterType>,
    pub frequency: Option<f64>,
    pub gain: Option<f64>,
    pub q: Option<f64>,
}

/// Validated param changes of one stage.
#[derive(Clone, Debug, Default)]
pub struct StageEdit {
    pub nums: Vec<(String, f64)>,
    pub bands: Vec<BandEdit>,
    /// `Some(Some(id))`: apply that preset; `Some(None)`: unlink.
    pub preset: Option<Option<String>>,
}

impl StageEdit {
    pub fn is_empty(&self) -> bool {
        self.nums.is_empty() && self.bands.is_empty() && self.preset.is_none()
    }
}

/// Field errors: (path, message).
pub type Errors = Vec<(String, String)>;

fn fmt(x: f64) -> String {
    crate::sonar::format_number(x)
}

/// Reads and validates a `params` object for a stage of type `ty` (API.md "Effect chains"). Errors go to `errs` with paths
/// below `prefix` (for example `stages[2].params`); the edit holds only the valid parts.
pub fn parse_edit(ty: EffectType, params: &Value, prefix: &str, errs: &mut Errors) -> StageEdit {
    let mut edit = StageEdit::default();
    let Value::Object(map) = params else {
        errs.push((prefix.to_string(), "Must be an object.".into()));
        return edit;
    };
    let def = ty.def();
    for (k, v) in map {
        let path = format!("{prefix}.{k}");
        let Some(p) = def.param(k) else {
            errs.push((path, format!("Unknown parameter of {}.", ty.wire())));
            continue;
        };
        match p.ty {
            ParamType::Number => match v.as_f64() {
                None => errs.push((path, "Must be a number.".into())),
                Some(x) if !x.is_finite() || x < p.min || x > p.max => {
                    errs.push((path, format!("Must be between {} and {}.", fmt(p.min), fmt(p.max))))
                }
                Some(x) if k == "slope" && x != 12.0 && x != 24.0 => errs.push((path, "Must be 12 or 24.".into())),
                Some(x) => edit.nums.push((k.clone(), x)),
            },
            ParamType::Enum => match v.as_str().and_then(|s| p.options.iter().position(|o| o == s)) {
                Some(i) => edit.nums.push((k.clone(), i as f64)),
                None => errs.push((path, format!("Must be one of {}.", p.options.join(", ")))),
            },
            ParamType::Preset => match v {
                Value::Null => edit.preset = Some(None),
                Value::String(s) if !s.trim().is_empty() => edit.preset = Some(Some(s.clone())),
                _ => errs.push((path, "Must be a preset id or null.".into())),
            },
            ParamType::EqBands => parse_bands(v, &path, &mut edit, errs),
        }
    }
    edit
}

fn parse_bands(v: &Value, path: &str, edit: &mut StageEdit, errs: &mut Errors) {
    let Value::Array(list) = v else {
        errs.push((path.to_string(), "Must be an array of bands.".into()));
        return;
    };
    if list.len() > eq::BAND_COUNT {
        errs.push((path.to_string(), format!("At most {} bands.", eq::BAND_COUNT)));
        return;
    }
    let mut seen = Vec::new();
    for (i, b) in list.iter().enumerate() {
        let bp = format!("{path}[{i}]");
        let Value::Object(o) = b else {
            errs.push((bp, "Must be an object.".into()));
            continue;
        };
        let mut be = BandEdit { index: i, ..Default::default() };
        let mut ok = true;
        for (k, x) in o {
            let fp = format!("{bp}.{k}");
            let mut bad = |m: &str| {
                errs.push((fp.clone(), m.to_string()));
                ok = false;
            };
            match k.as_str() {
                "index" => match x.as_u64() {
                    Some(n) if n < eq::BAND_COUNT as u64 => be.index = n as usize,
                    _ => bad(&format!("Must be an integer between 0 and {}.", eq::BAND_COUNT - 1)),
                },
                "enabled" => match x.as_bool() {
                    Some(e) => be.enabled = Some(e),
                    None => bad("Must be true or false."),
                },
                "type" => match x.as_str().and_then(FilterType::parse_api) {
                    Some(t) => be.ty = Some(t),
                    None => bad("Must be peaking, lowShelf, highShelf, lowPass, highPass or notch."),
                },
                "frequency" | "gain" | "q" => {
                    let (min, max) = match k.as_str() {
                        "frequency" => (eq::FREQUENCY_MIN, eq::FREQUENCY_MAX),
                        "gain" => (eq::GAIN_MIN, eq::GAIN_MAX),
                        _ => (eq::Q_MIN, eq::Q_MAX),
                    };
                    match x.as_f64() {
                        Some(n) if n.is_finite() && n >= min && n <= max => match k.as_str() {
                            "frequency" => be.frequency = Some(n),
                            "gain" => be.gain = Some(n),
                            _ => be.q = Some(n),
                        },
                        Some(_) => bad(&format!("Must be between {} and {}.", fmt(min), fmt(max))),
                        None => bad("Must be a number."),
                    }
                }
                _ => bad("Unknown band property."),
            }
        }
        if seen.contains(&be.index) {
            errs.push((format!("{bp}.index"), "Each band index may appear only once.".into()));
            ok = false;
        }
        seen.push(be.index);
        if ok {
            edit.bands.push(be);
        }
    }
}

/// A channel's chain.
#[derive(Clone, Debug, PartialEq)]
pub struct Chain {
    pub enabled: bool,
    pub stages: Vec<Stage>,
}

/// Channels with a chain, in API order (game, chat, media, aux, mic).
pub const CHANNELS: [ChannelId; 5] = ChannelId::EQ;

/// Chain index of a channel (game 0 .. mic 4).
pub fn index(c: ChannelId) -> usize {
    c.index()
}

/// True when `id` is a valid stage id: 1..64 characters of A-Z a-z 0-9 - _.
pub fn valid_id(id: &str) -> bool {
    !id.is_empty() && id.len() <= 64 && id.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
}

impl Chain {
    /// The default chain of a channel (spec `defaultChains`).
    pub fn default_for(c: ChannelId) -> Chain {
        let cat = catalog();
        let (enabled, stages) = if c == ChannelId::Mic { &cat.mic_default } else { &cat.app_default };
        let stages = stages
            .iter()
            .map(|d| {
                let mut s = Stage::new(d.id.replace("{channel}", c.wire()), d.ty);
                let mut errs = Errors::new();
                let edit = parse_edit(d.ty, &Value::Object(d.params.clone()), "", &mut errs);
                assert!(errs.is_empty(), "defaultChains params: {errs:?}");
                if let (Some(Some(p)), Some(e)) = (&edit.preset, &mut s.eq) {
                    e.preset_id = Some(p.clone());
                }
                s.apply_edit(&edit);
                s
            })
            .collect();
        Chain { enabled: *enabled, stages }
    }

    pub fn first(&self, ty: EffectType) -> Option<&Stage> {
        self.stages.iter().find(|s| s.ty == ty)
    }

    pub fn first_mut(&mut self, ty: EffectType) -> Option<&mut Stage> {
        self.stages.iter_mut().find(|s| s.ty == ty)
    }

    pub fn stage(&self, id: &str) -> Option<&Stage> {
        self.stages.iter().find(|s| s.id == id)
    }

    pub fn stage_mut(&mut self, id: &str) -> Option<&mut Stage> {
        self.stages.iter_mut().find(|s| s.id == id)
    }

    /// A new id `<channel>-<type>-<6 hex>` not used in this chain.
    pub fn new_id(&self, c: ChannelId, ty: EffectType) -> String {
        loop {
            let id = format!("{}-{}-{}", c.wire(), ty.wire().to_ascii_lowercase(), crate::random_hex(6));
            if self.stage(&id).is_none() {
                return id;
            }
        }
    }

    /// Migration from the version 4 values (BEHAVIOUR.md 17.4).
    pub fn from_legacy(c: ChannelId, eq: &ChannelEq, mic: &MicProcessing) -> Chain {
        let mut chain = Chain::default_for(c);
        if let Some(s) = chain.first_mut(EffectType::Eq) {
            s.enabled = eq.values.enabled;
            let e = s.eq.as_mut().expect("eq");
            e.preset_id = eq.preset_id.clone();
            e.set_values(&eq.values);
        }
        if c != ChannelId::Mic {
            if let Some(s) = chain.first_mut(EffectType::Limiter) {
                s.enabled = eq.values.limiter;
            }
            chain.enabled = true;
            return chain;
        }
        let p = mic;
        chain.enabled = p.enabled;
        for s in chain.stages.iter_mut() {
            match s.ty {
                EffectType::Gain => {
                    s.enabled = p.input_gain.enabled;
                    s.set_num("gainDb", p.input_gain.gain_db);
                }
                EffectType::HighPass => {
                    s.enabled = p.high_pass.enabled;
                    s.set_num("frequencyHz", p.high_pass.frequency_hz);
                }
                EffectType::Denoiser => {
                    s.enabled = p.noise_suppression.enabled;
                    s.set_num("strength", p.noise_suppression.strength);
                }
                EffectType::Gate => {
                    let g = &p.gate;
                    s.enabled = g.enabled;
                    for (k, v) in [
                        ("thresholdDb", g.threshold_db),
                        ("hysteresisDb", g.hysteresis_db),
                        ("attackMs", g.attack_ms),
                        ("holdMs", g.hold_ms),
                        ("releaseMs", g.release_ms),
                        ("rangeDb", g.range_db),
                    ] {
                        s.set_num(k, v);
                    }
                }
                EffectType::Compressor => {
                    let cp = &p.compressor;
                    s.enabled = cp.enabled;
                    s.set_num("mode", if cp.mode == CompressorMode::Manual { 1.0 } else { 0.0 });
                    for (k, v) in [
                        ("amount", cp.amount),
                        ("thresholdDb", cp.threshold_db),
                        ("ratio", cp.ratio),
                        ("attackMs", cp.attack_ms),
                        ("releaseMs", cp.release_ms),
                        ("kneeDb", cp.knee_db),
                        ("makeupDb", cp.makeup_db),
                    ] {
                        s.set_num(k, v);
                    }
                }
                EffectType::Limiter => {
                    s.enabled = p.limiter.enabled;
                    s.set_num("ceilingDb", p.limiter.ceiling_db);
                    s.set_num("releaseMs", p.limiter.release_ms);
                }
                _ => {}
            }
        }
        chain
    }

    /// The legacy EQ view of a channel (`ChannelEq`): the first eq stage; `limiter` = the first limiter stage is present and on
    /// (never for the mic). Without an eq stage: flat, `enabled: false`, no preset.
    pub fn legacy_eq(&self, c: ChannelId) -> ChannelEq {
        let limiter = c != ChannelId::Mic && self.first(EffectType::Limiter).is_some_and(|s| s.enabled);
        match self.first(EffectType::Eq) {
            Some(s) => {
                let e = s.eq.as_ref().expect("eq");
                let mut values = e.values.clone();
                values.enabled = s.enabled;
                values.limiter = limiter;
                ChannelEq { preset_id: e.preset_id.clone(), values }
            }
            None => {
                let mut values = EqValues::flat(c.category());
                values.enabled = false;
                values.limiter = limiter;
                ChannelEq { preset_id: None, values }
            }
        }
    }

    /// The legacy mic processing view: the chain switch and the first stage of each legacy type (a missing one: its defaults,
    /// switched off).
    pub fn legacy_mic(&self) -> MicProcessing {
        let mut p = MicProcessing { enabled: self.enabled, ..Default::default() };
        match self.first(EffectType::Gain) {
            Some(s) => {
                p.input_gain.enabled = s.enabled;
                p.input_gain.gain_db = s.num("gainDb");
            }
            None => p.input_gain.enabled = false,
        }
        match self.first(EffectType::HighPass) {
            Some(s) => {
                p.high_pass.enabled = s.enabled;
                p.high_pass.frequency_hz = s.num("frequencyHz");
            }
            None => p.high_pass.enabled = false,
        }
        match self.first(EffectType::Denoiser) {
            Some(s) => {
                p.noise_suppression.enabled = s.enabled;
                p.noise_suppression.strength = s.num("strength");
            }
            None => p.noise_suppression.enabled = false,
        }
        match self.first(EffectType::Gate) {
            Some(s) => {
                let g = &mut p.gate;
                g.enabled = s.enabled;
                g.threshold_db = s.num("thresholdDb");
                g.hysteresis_db = s.num("hysteresisDb");
                g.attack_ms = s.num("attackMs");
                g.hold_ms = s.num("holdMs");
                g.release_ms = s.num("releaseMs");
                g.range_db = s.num("rangeDb");
            }
            None => p.gate.enabled = false,
        }
        match self.first(EffectType::Compressor) {
            Some(s) => {
                let c = &mut p.compressor;
                c.enabled = s.enabled;
                c.mode = s.compressor_mode();
                c.amount = s.num("amount");
                c.threshold_db = s.num("thresholdDb");
                c.ratio = s.num("ratio");
                c.attack_ms = s.num("attackMs");
                c.release_ms = s.num("releaseMs");
                c.knee_db = s.num("kneeDb");
                c.makeup_db = s.num("makeupDb");
            }
            None => p.compressor.enabled = false,
        }
        match self.first(EffectType::Limiter) {
            Some(s) => {
                p.limiter.enabled = s.enabled;
                p.limiter.ceiling_db = s.num("ceilingDb");
                p.limiter.release_ms = s.num("releaseMs");
            }
            None => p.limiter.enabled = false,
        }
        p
    }

    /// Writes a legacy mic processing view back: the chain switch and the first stage of each legacy type that exists (the
    /// caller has checked that every stage it changes exists).
    pub fn set_legacy_mic(&mut self, p: &MicProcessing) {
        self.enabled = p.enabled;
        if let Some(s) = self.first_mut(EffectType::Gain) {
            s.enabled = p.input_gain.enabled;
            s.set_num("gainDb", p.input_gain.gain_db);
        }
        if let Some(s) = self.first_mut(EffectType::HighPass) {
            s.enabled = p.high_pass.enabled;
            s.set_num("frequencyHz", p.high_pass.frequency_hz);
        }
        if let Some(s) = self.first_mut(EffectType::Denoiser) {
            s.enabled = p.noise_suppression.enabled;
            s.set_num("strength", p.noise_suppression.strength);
        }
        if let Some(s) = self.first_mut(EffectType::Gate) {
            let g = &p.gate;
            s.enabled = g.enabled;
            for (k, v) in [
                ("thresholdDb", g.threshold_db),
                ("hysteresisDb", g.hysteresis_db),
                ("attackMs", g.attack_ms),
                ("holdMs", g.hold_ms),
                ("releaseMs", g.release_ms),
                ("rangeDb", g.range_db),
            ] {
                s.set_num(k, v);
            }
        }
        if let Some(s) = self.first_mut(EffectType::Compressor) {
            let c = &p.compressor;
            s.enabled = c.enabled;
            s.set_num("mode", if c.mode == CompressorMode::Manual { 1.0 } else { 0.0 });
            for (k, v) in [
                ("amount", c.amount),
                ("thresholdDb", c.threshold_db),
                ("ratio", c.ratio),
                ("attackMs", c.attack_ms),
                ("releaseMs", c.release_ms),
                ("kneeDb", c.knee_db),
                ("makeupDb", c.makeup_db),
            ] {
                s.set_num(k, v);
            }
        }
        if let Some(s) = self.first_mut(EffectType::Limiter) {
            s.enabled = p.limiter.enabled;
            s.set_num("ceilingDb", p.limiter.ceiling_db);
            s.set_num("releaseMs", p.limiter.release_ms);
        }
    }

    /// Writes a legacy EQ view back into the first eq stage (values, switch, preset link) and, for an app channel, the
    /// first limiter stage's switch. Returns false (and changes nothing) without an eq stage.
    pub fn set_legacy_eq(&mut self, c: ChannelId, e: &ChannelEq) -> bool {
        let Some(s) = self.first_mut(EffectType::Eq) else { return false };
        s.enabled = e.values.enabled;
        let st = s.eq.as_mut().expect("eq");
        st.preset_id = e.preset_id.clone();
        st.set_values(&e.values);
        if c != ChannelId::Mic {
            if let Some(l) = self.first_mut(EffectType::Limiter) {
                l.enabled = e.values.limiter;
            }
        }
        true
    }

    /// The legacy stage ids (`micProcessing.order`) in the order their first stages appear, then the missing ones.
    pub fn legacy_order(&self) -> Vec<&'static str> {
        const LEGACY: [(&str, EffectType); 7] = [
            ("inputGain", EffectType::Gain),
            ("highPass", EffectType::HighPass),
            ("noiseSuppression", EffectType::Denoiser),
            ("gate", EffectType::Gate),
            ("eq", EffectType::Eq),
            ("compressor", EffectType::Compressor),
            ("limiter", EffectType::Limiter),
        ];
        let mut out: Vec<&'static str> = Vec::new();
        for s in &self.stages {
            if let Some((name, _)) = LEGACY.iter().find(|(_, t)| *t == s.ty) {
                if !out.contains(name) {
                    out.push(name);
                }
            }
        }
        for (name, _) in LEGACY {
            if !out.contains(&name) {
                out.push(name);
            }
        }
        out
    }

    /// Settings-file shape.
    pub fn to_file(&self) -> Value {
        json!({ "enabled": self.enabled, "stages": self.stages.iter().map(Stage::to_file).collect::<Vec<_>>() })
    }

    /// Reads a chain from the settings file (not normalised; see [`Chain::normalize`]). A missing `enabled` is the channel's
    /// default.
    pub fn from_file(o: &FileObj, default_enabled: bool) -> FileResult<Chain> {
        let mut chain = Chain { enabled: default_enabled, stages: Vec::new() };
        if let Some(e) = o.bool("enabled")? {
            chain.enabled = e;
        }
        let Some(list) = o.arr("stages")? else { return Ok(chain) };
        for (i, v) in list.iter().enumerate() {
            let Some(so) = FileObj::from(v, &format!("{}.stages[{i}]", o.path()))? else { continue };
            let Some(tys) = so.str("type")? else { continue };
            let Some(ty) = EffectType::parse_file(tys) else { continue }; // a newer build's type: dropped
            let mut s = Stage::new(so.str("id")?.unwrap_or("").to_string(), ty);
            if let Some(e) = so.bool("enabled")? {
                s.enabled = e;
            }
            if let Some(po) = so.obj("params")? {
                read_file_params(&mut s, &po)?;
            }
            chain.stages.push(s);
        }
        Ok(chain)
    }

    /// BEHAVIOUR.md 10.4: drops stages not allowed on the channel and second singletons, cuts to maxStages, repairs ids and
    /// clamps every value.
    pub fn normalize(&mut self, c: ChannelId) {
        let mut kept: Vec<Stage> = Vec::new();
        for mut s in std::mem::take(&mut self.stages) {
            let def = s.def();
            if !def.allowed_on(c) || (def.singleton && kept.iter().any(|k| k.ty == s.ty)) {
                continue;
            }
            if kept.len() >= max_stages() {
                break;
            }
            s.normalize();
            kept.push(s);
        }
        // Ids: invalid or repeated ones get <channel>-<type>[-n] with the smallest free n.
        for i in 0..kept.len() {
            let ok = valid_id(&kept[i].id) && !kept[..i].iter().any(|k| k.id == kept[i].id);
            if ok {
                continue;
            }
            let base = format!("{}-{}", c.wire(), kept[i].ty.wire().to_ascii_lowercase());
            let taken = |id: &str, kept: &[Stage]| kept.iter().enumerate().any(|(j, k)| j != i && k.id == id);
            let mut id = base.clone();
            let mut n = 2;
            while taken(&id, &kept) {
                id = format!("{base}-{n}");
                n += 1;
            }
            kept[i].id = id;
        }
        self.stages = kept;
    }

    /// Unlinks every eq stage from a preset (the preset was deleted).
    pub fn unlink_preset(&mut self, preset_id: &str) {
        for s in &mut self.stages {
            if let Some(e) = &mut s.eq {
                if e.preset_id.as_deref() == Some(preset_id) {
                    e.preset_id = None;
                }
            }
        }
    }
}

fn read_file_params(s: &mut Stage, o: &FileObj) -> FileResult<()> {
    let def = s.def();
    for p in &def.params {
        match p.ty {
            ParamType::Number => {
                if let Some(x) = o.f64(&p.key)? {
                    // Clamped (non-finite: the default) by normalize; store raw here.
                    if let Some(e) = &mut s.eq {
                        match p.key.as_str() {
                            "preamp" => e.values.preamp = x,
                            "bassBoost" => e.values.bass_boost = x,
                            "trebleBoost" => e.values.treble_boost = x,
                            "voiceClarity" => e.values.voice_clarity = x,
                            _ => {}
                        }
                    } else if let Some(i) = def.index(&p.key) {
                        s.nums[i] = x;
                    }
                }
            }
            ParamType::Enum => {
                let opts = &p.options;
                if let Some(i) = o.enumeration(&p.key, |v| opts.iter().position(|x| x.eq_ignore_ascii_case(v)))? {
                    if let Some(k) = def.index(&p.key) {
                        s.nums[k] = i as f64;
                    }
                }
            }
            ParamType::Preset => {
                if let Some(e) = &mut s.eq {
                    e.preset_id = o.str(&p.key)?.map(str::to_string).filter(|x| !x.trim().is_empty());
                }
            }
            ParamType::EqBands => {
                if o.get(&p.key).is_some() {
                    // The EQ values reader takes a { bands } object.
                    let mut wrapper = Map::new();
                    wrapper.insert("bands".into(), o.get(&p.key).cloned().unwrap_or(Value::Null));
                    let wv = Value::Object(wrapper);
                    let fo = FileObj::from(&wv, o.path())?.expect("object");
                    let read = EqValues::from_file(&fo)?;
                    if let Some(e) = &mut s.eq {
                        e.values.bands = read.bands;
                    }
                }
            }
        }
    }
    Ok(())
}

/// The mic legacy ranges (`limits.micProcessing`) map onto these stage params; kept here so the two stay aligned.
pub fn legacy_mic_ranges_fit_the_catalog() -> bool {
    let fits = |ty: EffectType, key: &str, r: mic::Range| {
        let p = ty.def().param(key).expect("param");
        p.min <= r.min && r.max <= p.max
    };
    fits(EffectType::Gain, "gainDb", mic::INPUT_GAIN_DB)
        && fits(EffectType::HighPass, "frequencyHz", mic::HIGH_PASS_HZ)
        && fits(EffectType::Denoiser, "strength", mic::STRENGTH)
        && fits(EffectType::Gate, "thresholdDb", mic::GATE_THRESHOLD_DB)
        && fits(EffectType::Gate, "releaseMs", mic::GATE_RELEASE_MS)
        && fits(EffectType::Compressor, "ratio", mic::COMP_RATIO)
        && fits(EffectType::Compressor, "makeupDb", mic::COMP_MAKEUP_DB)
        && fits(EffectType::Limiter, "ceilingDb", mic::LIMITER_CEILING_DB)
        && fits(EffectType::Limiter, "releaseMs", mic::LIMITER_RELEASE_MS)
}

/// A band in API shape, for tests and the server.
pub fn band_api(b: &EqBand) -> Value {
    json!({ "enabled": b.enabled, "type": b.ty.wire(), "frequency": num(b.frequency), "gain": num(b.gain), "q": num(b.q) })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_catalog_parses_and_lists_every_type() {
        let c = catalog();
        assert_eq!(c.max_stages, 16);
        assert_eq!(c.effects.len(), EffectType::ALL.len());
        assert!(EffectType::Denoiser.def().singleton && EffectType::Denoiser.def().allowed_app && EffectType::Denoiser.def().allowed_mic);
        assert!(legacy_mic_ranges_fit_the_catalog());
        // Every number default lies in its range, and the defaults of a new stage are those defaults.
        for t in EffectType::ALL {
            let s = Stage::new("x", t);
            for p in &t.def().params {
                if p.ty == ParamType::Number {
                    assert_eq!(s.num(&p.key), p.default, "{}.{}", t.wire(), p.key);
                }
            }
        }
    }

    #[test]
    fn default_chains() {
        let mic = Chain::default_for(ChannelId::Mic);
        assert!(!mic.enabled);
        let ids: Vec<_> = mic.stages.iter().map(|s| s.id.as_str()).collect();
        assert_eq!(ids, ["mic-gain", "mic-highpass", "mic-denoiser", "mic-gate", "mic-eq", "mic-compressor", "mic-limiter"]);
        assert_eq!(mic.first(EffectType::Eq).unwrap().eq.as_ref().unwrap().preset_id.as_deref(), Some("mic-flat"));
        let game = Chain::default_for(ChannelId::Game);
        assert!(game.enabled);
        assert_eq!(game.stages[0].id, "game-eq");
        assert_eq!(game.stages[1].num("ceilingDb"), 0.0);
        assert_eq!(game.stages[1].num("releaseMs"), 80.0);
    }

    #[test]
    fn legacy_round_trip() {
        let mut p = MicProcessing { enabled: true, ..Default::default() };
        p.gate.threshold_db = -41.5;
        p.compressor.mode = CompressorMode::Manual;
        p.compressor.ratio = 7.0;
        p.noise_suppression.enabled = false;
        let mut eq = ChannelEq::default_for(ChannelId::Mic);
        eq.values.bands[3].gain = 4.0;
        eq.values.enabled = false;
        let chain = Chain::from_legacy(ChannelId::Mic, &eq, &p);
        assert_eq!(chain.legacy_mic(), p);
        assert_eq!(chain.legacy_eq(ChannelId::Mic), eq);
        let mut ce = ChannelEq::default_for(ChannelId::Chat);
        ce.values.limiter = false;
        ce.values.preamp = -3.0;
        let chat = Chain::from_legacy(ChannelId::Chat, &ce, &MicProcessing::default());
        assert_eq!(chat.legacy_eq(ChannelId::Chat), ce);
        assert_eq!(Chain::from_legacy(ChannelId::Game, &ChannelEq::default_for(ChannelId::Game), &p), Chain::default_for(ChannelId::Game));
    }

    #[test]
    fn missing_stages_read_as_defaults_switched_off() {
        let mut chain = Chain::default_for(ChannelId::Mic);
        chain.stages.retain(|s| s.ty != EffectType::Gate && s.ty != EffectType::Eq);
        let p = chain.legacy_mic();
        assert!(!p.gate.enabled);
        assert_eq!(p.gate.threshold_db, -50.0);
        let e = chain.legacy_eq(ChannelId::Mic);
        assert!(!e.values.enabled && e.preset_id.is_none());
        assert_eq!(chain.legacy_order(), ["inputGain", "highPass", "noiseSuppression", "compressor", "limiter", "gate", "eq"]);
    }

    #[test]
    fn param_validation() {
        let mut errs = Errors::new();
        let e = parse_edit(
            EffectType::Gate,
            &json!({ "thresholdDb": 5, "holdMs": 250, "bogus": 1, "rangeDb": "x" }),
            "stages[1].params",
            &mut errs,
        );
        let fields: Vec<_> = errs.iter().map(|(f, _)| f.as_str()).collect();
        assert!(fields.contains(&"stages[1].params.thresholdDb"));
        assert!(fields.contains(&"stages[1].params.bogus"));
        assert!(fields.contains(&"stages[1].params.rangeDb"));
        assert_eq!(e.nums, vec![("holdMs".to_string(), 250.0)]);
        let mut errs = Errors::new();
        parse_edit(EffectType::HighPass, &json!({ "slope": 18 }), "params", &mut errs);
        parse_edit(EffectType::Compressor, &json!({ "mode": "heavy" }), "params", &mut errs);
        parse_edit(EffectType::Eq, &json!({ "bands": [{ "index": 3, "gain": 40 }, { "index": 3 }] }), "params", &mut errs);
        let fields: Vec<_> = errs.iter().map(|(f, _)| f.as_str()).collect();
        assert_eq!(fields, ["params.slope", "params.mode", "params.bands[0].gain", "params.bands[1].index"]);
    }

    #[test]
    fn eq_edits_accept_both_band_shapes_and_presets() {
        let mut s = Stage::new("e", EffectType::Eq);
        let mut errs = Errors::new();
        let e = parse_edit(
            EffectType::Eq,
            &json!({ "preamp": -2, "bands": [{ "enabled": true, "type": "highPass", "frequency": 90, "gain": 0, "q": 0.7 }, { "index": 5, "gain": 3 }], "presetId": "mic-warm" }),
            "params",
            &mut errs,
        );
        assert!(errs.is_empty(), "{errs:?}");
        assert_eq!(e.preset, Some(Some("mic-warm".into())));
        s.apply_edit(&e);
        let v = &s.eq.as_ref().unwrap().values;
        assert_eq!(v.preamp, -2.0);
        assert_eq!(v.bands[0].ty, FilterType::HighPass);
        assert_eq!(v.bands[5].gain, 3.0);
        let api = s.params_api(&|_| true);
        assert_eq!(api["bands"][0]["type"], "highPass");
        assert_eq!(api["bands"].as_array().unwrap().len(), 10);
    }

    #[test]
    fn file_round_trip_and_repair() {
        let mut chain = Chain::default_for(ChannelId::Mic);
        chain.stages[3].set_num("thresholdDb", -33.0);
        chain.stages.push(Stage::new("mic-sat", EffectType::Saturation));
        let v = chain.to_file();
        assert_eq!(v["stages"][5]["params"]["mode"], "Simple");
        let back = Chain::from_file(&FileObj::from(&v, "chains.Mic").unwrap().unwrap(), false).unwrap();
        assert_eq!(back, chain);

        let bad = json!({ "enabled": true, "stages": [
            { "id": "x", "type": "gate", "params": { "thresholdDb": 99, "nope": 1 } },
            { "id": "x", "type": "Gate" },
            { "id": "bad id!", "type": "denoiser" },
            { "type": "Denoiser" },
            { "type": "Reverb" },
            { "id": "", "type": "Gate" } ] });
        let mut c = Chain::from_file(&FileObj::from(&bad, "chains.Game").unwrap().unwrap(), true).unwrap();
        c.normalize(ChannelId::Game);
        let ids: Vec<_> = c.stages.iter().map(|s| s.id.as_str()).collect();
        assert_eq!(ids, ["x", "game-gate", "game-denoiser", "game-gate-2"]); // one denoiser only, Reverb is unknown
        assert_eq!(c.stages[0].num("thresholdDb"), 0.0);
        let mut m = Chain::from_file(&FileObj::from(&bad, "chains.Mic").unwrap().unwrap(), false).unwrap();
        m.normalize(ChannelId::Mic);
        let ids: Vec<_> = m.stages.iter().map(|s| s.id.as_str()).collect();
        assert_eq!(ids, ["x", "mic-gate", "mic-denoiser", "mic-gate-2"]); // one denoiser only
        let wrong = json!({ "stages": [ { "type": "Gate", "params": { "thresholdDb": "loud" } } ] });
        assert!(Chain::from_file(&FileObj::from(&wrong, "c").unwrap().unwrap(), true).is_err());
    }
}
