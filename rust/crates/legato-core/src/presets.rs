//! docs/BEHAVIOUR.md 6 and 8: the built-in presets (spec/presets.builtin.json, embedded) and presets.json.

use crate::eq::{EqBand, EqValues, FilterType, BAND_COUNT, PRESET_NAME_MAX};
use crate::json::{FileObj, FileResult};
use crate::model::{Category, ChannelId};
use crate::names::{utf16_len, utf16_prefix};
use serde_json::{json, Value};
use std::path::{Path, PathBuf};
use std::sync::OnceLock;

pub const FLAT_ID: &str = "flat";
pub const MIC_FLAT_ID: &str = "mic-flat";

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Source {
    BuiltIn,
    User,
    Sonar,
}

impl Source {
    pub fn name(self) -> &'static str {
        match self {
            Self::BuiltIn => "BuiltIn",
            Self::User => "User",
            Self::Sonar => "Sonar",
        }
    }

    /// API `origin`.
    pub fn origin(self) -> &'static str {
        match self {
            Self::BuiltIn => "builtIn",
            Self::User => "user",
            Self::Sonar => "sonar",
        }
    }

    fn parse_file(s: &str) -> Option<Self> {
        [Self::BuiltIn, Self::User, Self::Sonar].into_iter().find(|x| x.name().eq_ignore_ascii_case(s))
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Preset {
    pub id: String,
    pub name: String,
    /// The channel hint; Mic = a mic preset.
    pub channel: Option<ChannelId>,
    pub source: Source,
    pub source_id: Option<String>,
    pub values: EqValues,
}

impl Preset {
    pub fn category(&self) -> Category {
        if self.channel == Some(ChannelId::Mic) {
            Category::Mic
        } else {
            Category::Channel
        }
    }

    pub fn built_in(&self) -> bool {
        self.source == Source::BuiltIn
    }

    /// API shape (`Preset`).
    pub fn to_api(&self) -> Value {
        json!({
            "id": self.id, "name": self.name, "builtIn": self.built_in(), "origin": self.source.origin(),
            "channel": self.channel.map(|c| c.wire()), "eq": self.values.to_api(), "category": self.category().wire(),
        })
    }

    fn to_file(&self) -> Value {
        json!({
            "id": self.id, "name": self.name, "channel": self.channel.map(|c| c.name()), "source": self.source.name(),
            "sourceId": self.source_id, "values": self.values.to_file(),
        })
    }
}

/// The built-in presets, parsed once from the embedded spec file (strict: a bad spec edit panics at start and in tests).
pub fn builtins() -> &'static [Preset] {
    static ALL: OnceLock<Vec<Preset>> = OnceLock::new();
    ALL.get_or_init(|| parse_builtins(include_str!("../../../../spec/presets.builtin.json")).expect("spec/presets.builtin.json"))
}

pub fn find_builtin(id: &str) -> Option<&'static Preset> {
    builtins().iter().find(|p| p.id == id)
}

fn parse_builtins(text: &str) -> Result<Vec<Preset>, String> {
    let root: Value = serde_json::from_str(text).map_err(|e| e.to_string())?;
    let mut list: Vec<Preset> = Vec::new();
    for p in root["presets"].as_array().ok_or("presets")? {
        let id = p["id"].as_str().ok_or("id")?.to_string();
        let bad = |why: &str| format!("spec/presets.builtin.json, preset '{id}': {why}.");
        let channel = match &p["channel"] {
            Value::Null => None,
            Value::String(s) => Some(ChannelId::parse_api(s).ok_or_else(|| bad("unknown channel"))?),
            _ => return Err(bad("channel")),
        };
        let category = if channel == Some(ChannelId::Mic) { Category::Mic } else { Category::Channel };
        if p["category"].as_str() != Some(category.wire()) {
            return Err(bad("category does not follow channel"));
        }
        if p["builtIn"].as_bool() != Some(true) || p["origin"].as_str() != Some("builtIn") {
            return Err(bad("not marked built-in"));
        }
        let e = &p["eq"];
        let f = |k: &str| e[k].as_f64().ok_or_else(|| bad(k));
        let b = |k: &str| e[k].as_bool().ok_or_else(|| bad(k));
        let mut bands = Vec::new();
        for band in e["bands"].as_array().ok_or_else(|| bad("bands"))? {
            bands.push(EqBand {
                enabled: band["enabled"].as_bool().ok_or_else(|| bad("band enabled"))?,
                ty: band["type"].as_str().and_then(FilterType::parse_api).ok_or_else(|| bad("unknown band type"))?,
                frequency: band["frequency"].as_f64().ok_or_else(|| bad("frequency"))?,
                gain: band["gain"].as_f64().ok_or_else(|| bad("gain"))?,
                q: band["q"].as_f64().ok_or_else(|| bad("q"))?,
            });
        }
        let v = EqValues {
            enabled: b("enabled")?,
            preamp: f("preamp")?,
            bass_boost: f("bassBoost")?,
            treble_boost: f("trebleBoost")?,
            voice_clarity: f("voiceClarity")?,
            limiter: b("limiter")?,
            bands,
        };
        if v.bands.len() != BAND_COUNT {
            return Err(bad("needs 10 bands"));
        }
        if category == Category::Mic && v.limiter {
            return Err(bad("a mic preset cannot have the EQ limiter on"));
        }
        let mut n = v.clone();
        n.normalize(category);
        if !n.value_equals(&v) {
            return Err(bad("a value is out of range"));
        }
        if list.iter().any(|x| x.id == id) {
            return Err(bad("duplicate id"));
        }
        let name = p["name"].as_str().ok_or_else(|| bad("name"))?.to_string();
        list.push(Preset { id, name, channel, source: Source::BuiltIn, source_id: None, values: v });
    }
    Ok(list)
}

/// User and imported presets, persisted as presets.json next to settings.json.
pub struct PresetStore {
    pub path: PathBuf,
    pub stored: Vec<Preset>,
}

/// `presets.json` in the settings file's folder.
pub fn path_for(settings: &Path) -> PathBuf {
    let abs = std::path::absolute(settings).unwrap_or_else(|_| settings.to_path_buf());
    abs.parent().map(|d| d.join("presets.json")).unwrap_or_else(|| PathBuf::from("presets.json"))
}

/// A new user preset id: `u-` and 12 random lower-case hex digits.
pub fn new_id() -> String {
    format!("u-{}", crate::random_hex(12))
}

impl PresetStore {
    /// Loads presets.json; an unreadable file is copied to `presets.json.corrupt` and treated as empty.
    pub fn load(path: PathBuf) -> PresetStore {
        let stored = match std::fs::read(&path) {
            Err(_) => Vec::new(),
            Ok(bytes) => {
                let parsed: Result<Value, String> = serde_json::from_str(&crate::settings::decode_text(&bytes)).map_err(|e| e.to_string());
                match parsed.and_then(|v| read_document(&v)) {
                    Ok(list) => list,
                    Err(_) => {
                        let mut c = path.as_os_str().to_os_string();
                        c.push(".corrupt");
                        let _ = std::fs::copy(&path, PathBuf::from(c));
                        Vec::new()
                    }
                }
            }
        };
        PresetStore { path, stored }
    }

    /// Built-ins first, then stored presets in creation order.
    pub fn all(&self) -> impl Iterator<Item = &Preset> {
        builtins().iter().chain(self.stored.iter())
    }

    pub fn find(&self, id: &str) -> Option<&Preset> {
        find_builtin(id).or_else(|| self.stored.iter().find(|p| p.id == id))
    }

    pub fn find_stored_mut(&mut self, id: &str) -> Option<&mut Preset> {
        self.stored.iter_mut().find(|p| p.id == id)
    }

    pub fn upsert(&mut self, p: Preset) {
        match self.stored.iter_mut().find(|x| x.id == p.id) {
            Some(x) => *x = p,
            None => self.stored.push(p),
        }
    }

    pub fn remove(&mut self, id: &str) -> bool {
        let n = self.stored.len();
        self.stored.retain(|p| p.id != id);
        self.stored.len() != n
    }

    pub fn save(&self) -> std::io::Result<()> {
        let mut doc = json!({ "version": 1, "presets": self.stored.iter().map(Preset::to_file).collect::<Vec<_>>() });
        crate::json::tidy_numbers(&mut doc);
        let text = crate::settings::to_text(&doc);
        if let Some(dir) = self.path.parent() {
            std::fs::create_dir_all(dir)?;
        }
        let mut tmp = self.path.as_os_str().to_os_string();
        tmp.push(".tmp");
        std::fs::write(&tmp, text)?;
        std::fs::rename(&tmp, &self.path)
    }
}

fn read_document(v: &Value) -> FileResult<Vec<Preset>> {
    let Some(o) = FileObj::from(v, "")? else { return Ok(Vec::new()) };
    let _ = o.i32("version")?;
    let mut list: Vec<Preset> = Vec::new();
    let Some(items) = o.arr("presets")? else { return Ok(list) };
    for (i, item) in items.iter().enumerate() {
        let Some(po) = FileObj::from(item, &format!("presets[{i}]"))? else { continue };
        let id = po.str("id")?.unwrap_or("").to_string();
        let name = po.str("name")?.map(str::to_string);
        let channel = po.nullable_enumeration("channel", ChannelId::parse_file)?;
        let source = po.enumeration("source", Source::parse_file)?.unwrap_or(Source::User);
        let source_id = po.str("sourceId")?.map(str::to_string);
        let values = po.obj("values")?.map(|vo| EqValues::from_file(&vo)).transpose()?;
        if id.trim().is_empty() || source == Source::BuiltIn || find_builtin(&id).is_some() || list.iter().any(|x| x.id == id) {
            continue;
        }
        let mut name = match name {
            Some(n) if !n.trim().is_empty() => n.trim().to_string(),
            _ => id.clone(),
        };
        if utf16_len(&name) > PRESET_NAME_MAX {
            name = utf16_prefix(&name, PRESET_NAME_MAX).to_string();
        }
        let channel = channel.filter(|c| c.has_eq());
        let category = if channel == Some(ChannelId::Mic) { Category::Mic } else { Category::Channel };
        let mut values = values.unwrap_or_else(|| EqValues::flat(category));
        values.normalize(category);
        list.push(Preset { id, name, channel, source, source_id, values });
    }
    Ok(list)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn builtins_match_the_spec_in_order() {
        let ids: Vec<&str> = builtins().iter().map(|p| p.id.as_str()).collect();
        assert_eq!(
            ids,
            [
                "flat",
                "bass-boost",
                "bright",
                "loudness",
                "footsteps",
                "voice-clarity",
                "movie-dialog",
                "mic-flat",
                "mic-broadcast",
                "mic-warm",
                "mic-clarity"
            ]
        );
        let spec: Value = serde_json::from_str(include_str!("../../../../spec/presets.builtin.json")).unwrap();
        for (p, s) in builtins().iter().zip(spec["presets"].as_array().unwrap()) {
            let mut api = p.to_api();
            crate::json::tidy_numbers(&mut api);
            assert_eq!(&api, s);
        }
    }

    #[test]
    fn store_round_trip_and_load_rules() {
        let dir = std::env::temp_dir().join(format!("legato-presets-test-{}", crate::random_hex(8)));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("presets.json");
        std::fs::write(
            &path,
            r#"{ "version": 1, "presets": [
                { "id": "u-000000000001", "name": "  Night  ", "channel": "media", "source": "user", "values": { "preamp": 40 } },
                { "id": "flat", "name": "Fake", "source": "User" },
                { "id": "u-000000000001", "name": "Dup" },
                { "id": "", "name": "No id" },
                { "id": "u-000000000002", "name": "Mic", "channel": "Mic", "source": "Sonar", "sourceId": "x", "values": { "limiter": true } },
                { "id": "u-000000000003", "name": "Odd", "channel": "Stream" }
            ] }"#,
        )
        .unwrap();
        let s = PresetStore::load(path.clone());
        assert_eq!(s.stored.len(), 3);
        assert_eq!(s.stored[0].name, "Night");
        assert_eq!(s.stored[0].values.preamp, 12.0);
        assert!(!s.stored[1].values.limiter);
        assert_eq!(s.stored[2].channel, None);
        s.save().unwrap();
        let again = PresetStore::load(path.clone());
        assert_eq!(again.stored, s.stored);
        std::fs::write(&path, "not json").unwrap();
        assert!(PresetStore::load(path.clone()).stored.is_empty());
        assert!(dir.join("presets.json.corrupt").exists());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
