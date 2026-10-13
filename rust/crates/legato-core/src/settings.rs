//! docs/BEHAVIOUR.md 10: settings.json, version 5 (10.4: version 4 plus the effect chains). Reads every earlier format (by the
//! fields present), normalizes, writes atomically, and keeps a one-time backup of a file written by an older version before it
//! is rewritten. The version 4 fields `eq` and `mic.processing` are written as a mirror of the chains for older builds.

use crate::chain::{self, Chain};
use crate::eq::EqValues;
use crate::json::{num, FileObj, FileResult};
use crate::mic::MicProcessing;
use crate::model::ChannelId;
use crate::names;
use serde_json::{json, Map, Value};
use std::path::{Path, PathBuf};

pub const CURRENT_VERSION: i64 = 5;

#[derive(Clone, Debug, PartialEq)]
pub struct Fader {
    pub volume: f64,
    pub muted: bool,
}

impl Default for Fader {
    fn default() -> Self {
        Fader { volume: 100.0, muted: false }
    }
}

impl Fader {
    fn to_file(&self) -> Value {
        json!({ "volume": num(self.volume), "muted": self.muted })
    }

    /// A fader object from the file. Missing properties get the defaults of a new fader (100, unmuted).
    fn from_file(o: &FileObj) -> FileResult<Fader> {
        let mut f = Fader::default();
        if let Some(v) = o.f64("volume")? {
            f.volume = v;
        }
        if let Some(m) = o.bool("muted")? {
            f.muted = m;
        }
        Ok(f)
    }

    fn read(parent: &FileObj, key: &str, missing: Fader) -> FileResult<Fader> {
        if parent.get(key).is_none() {
            return Ok(missing);
        }
        match parent.obj(key)? {
            Some(o) => Fader::from_file(&o),
            None => Ok(missing), // null: the defaults
        }
    }

    pub fn gain(&self) -> f64 {
        crate::num::fader_gain_muted(self.volume, self.muted)
    }
}

#[derive(Clone, Debug, PartialEq, Default)]
pub struct ChannelFaders {
    pub monitor: Fader,
    pub stream: Fader,
}

#[derive(Clone, Debug, PartialEq, Default)]
pub struct Master {
    pub monitor: Fader,
    pub stream: Fader,
    pub output_device_id: Option<String>,
    pub output_device_name: Option<String>,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Mic {
    pub input_device_id: Option<String>,
    pub input_device_name: Option<String>,
    pub main: Fader,
    pub monitor: Fader,
    pub stream: Fader,
}

/// The sidetone default: half way, muted.
pub fn mic_monitor_default() -> Fader {
    Fader { volume: 50.0, muted: true }
}

impl Default for Mic {
    fn default() -> Self {
        Mic {
            input_device_id: None,
            input_device_name: None,
            main: Fader::default(),
            monitor: mic_monitor_default(),
            stream: Fader::default(),
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct ChannelEq {
    pub preset_id: Option<String>,
    pub values: EqValues,
}

impl ChannelEq {
    /// Default EQ of a channel: Flat; the mic gets mic Flat without the EQ limiter.
    pub fn default_for(c: ChannelId) -> ChannelEq {
        let cat = c.category();
        ChannelEq {
            preset_id: Some(if c == ChannelId::Mic { crate::presets::MIC_FLAT_ID } else { crate::presets::FLAT_ID }.to_string()),
            values: EqValues::flat(cat),
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Settings {
    pub version: i64,
    /// Display names of all six channels, indexed by `ChannelId`.
    pub display_names: [String; 6],
    /// Game, Chat, Media, Aux.
    pub channels: [ChannelFaders; 4],
    pub master: Master,
    pub mic: Mic,
    pub chat_mix: f64,
    pub chat_mix_left: ChannelId,
    pub chat_mix_right: ChannelId,
    /// Process name to channel; keys compare case-insensitively, first spelling kept.
    pub app_assignments: Vec<(String, ChannelId)>,
    /// Line number to Windows name, sorted by line.
    pub windows_device_names: Vec<(i64, String)>,
    pub reapply_device_names: bool,
    /// Effect chains of Game, Chat, Media, Aux, Mic.
    pub chains: [Chain; 5],
}

impl Default for Settings {
    fn default() -> Self {
        let mut s = Settings {
            version: CURRENT_VERSION,
            display_names: ChannelId::ALL.map(|c| c.name().to_string()),
            channels: Default::default(),
            master: Master::default(),
            mic: Mic::default(),
            chat_mix: 0.0,
            chat_mix_left: ChannelId::Game,
            chat_mix_right: ChannelId::Chat,
            app_assignments: Vec::new(),
            windows_device_names: Vec::new(),
            reapply_device_names: true,
            chains: chain::CHANNELS.map(Chain::default_for),
        };
        s.normalize();
        s
    }
}

/// A valid ChatMix pair: two different app channels.
pub fn is_valid_pair(l: ChannelId, r: ChannelId) -> bool {
    l != r && l.is_app() && r.is_app()
}

impl Settings {
    pub fn display_name(&self, c: ChannelId) -> &str {
        let n = &self.display_names[c.index()];
        if n.trim().is_empty() {
            c.name()
        } else {
            n
        }
    }

    pub fn channel(&self, c: ChannelId) -> &ChannelFaders {
        &self.channels[c.index()]
    }

    pub fn channel_mut(&mut self, c: ChannelId) -> &mut ChannelFaders {
        &mut self.channels[c.index()]
    }

    pub fn chain(&self, c: ChannelId) -> &Chain {
        &self.chains[c.index()]
    }

    pub fn chain_mut(&mut self, c: ChannelId) -> &mut Chain {
        &mut self.chains[c.index()]
    }

    /// The legacy EQ view of a channel (its first eq stage).
    pub fn eq(&self, c: ChannelId) -> ChannelEq {
        self.chain(c).legacy_eq(c)
    }

    /// The legacy mic processing view (the mic chain).
    pub fn mic_processing(&self) -> MicProcessing {
        self.chain(ChannelId::Mic).legacy_mic()
    }

    pub fn windows_device_name(&self, line: i64) -> Option<&str> {
        self.windows_device_names.iter().find(|(l, _)| *l == line).map(|(_, n)| n.as_str())
    }

    pub fn set_windows_device_name(&mut self, line: i64, name: Option<String>) {
        self.windows_device_names.retain(|(l, _)| *l != line);
        if let Some(n) = name {
            self.windows_device_names.push((line, n));
            self.windows_device_names.sort_by_key(|(l, _)| *l);
        }
    }

    /// Sets an assignment (case-insensitive key; the first spelling is kept).
    pub fn set_assignment(&mut self, process: &str, channel: ChannelId) {
        if let Some(e) = self.app_assignments.iter_mut().find(|(k, _)| k.to_lowercase() == process.to_lowercase()) {
            e.1 = channel;
        } else {
            self.app_assignments.push((process.to_string(), channel));
        }
    }

    pub fn remove_assignment(&mut self, process: &str) {
        self.app_assignments.retain(|(k, _)| k.to_lowercase() != process.to_lowercase());
    }

    fn faders_mut(&mut self) -> Vec<&mut Fader> {
        let mut v = Vec::new();
        for c in self.channels.iter_mut() {
            v.push(&mut c.monitor);
            v.push(&mut c.stream);
        }
        v.push(&mut self.master.monitor);
        v.push(&mut self.master.stream);
        v.push(&mut self.mic.main);
        v.push(&mut self.mic.monitor);
        v.push(&mut self.mic.stream);
        v
    }

    /// BEHAVIOUR.md 10.3 rules that apply after reading (clamping, names, pair, assignments, EQ, device names, version).
    pub fn normalize(&mut self) {
        for c in ChannelId::ALL {
            let n = names::normalize_display_name(c.name(), Some(&self.display_names[c.index()]));
            self.display_names[c.index()] = n;
        }
        let mut merged: Vec<(String, ChannelId)> = Vec::new();
        for (k, ch) in std::mem::take(&mut self.app_assignments) {
            if k.trim().is_empty() || !ch.is_app() {
                continue;
            }
            match merged.iter_mut().find(|(m, _)| m.to_lowercase() == k.to_lowercase()) {
                Some(e) => e.1 = ch,
                None => merged.push((k, ch)),
            }
        }
        self.app_assignments = merged;
        self.chat_mix = if self.chat_mix.is_finite() { self.chat_mix.clamp(-1.0, 1.0) } else { 0.0 };
        if !is_valid_pair(self.chat_mix_left, self.chat_mix_right) {
            self.chat_mix_left = ChannelId::Game;
            self.chat_mix_right = ChannelId::Chat;
        }
        for f in self.faders_mut() {
            f.volume = if f.volume.is_finite() { f.volume.clamp(0.0, 100.0) } else { 100.0 };
        }
        for c in chain::CHANNELS {
            self.chains[c.index()].normalize(c);
        }
        let mut names: Vec<(i64, String)> = std::mem::take(&mut self.windows_device_names)
            .into_iter()
            .filter(|(k, v)| (1..=64).contains(k) && names::normalize_device_name(Some(v)).is_ok() && !names::is_driver_label(v))
            .map(|(k, v)| (k, v.trim().to_string()))
            .collect();
        names.sort_by_key(|(k, _)| *k);
        names.dedup_by_key(|(k, _)| *k);
        self.windows_device_names = names;
        self.version = CURRENT_VERSION;
    }

    /// The written document (BEHAVIOUR.md 10.2).
    pub fn to_json(&self) -> Value {
        let mut dn = Map::new();
        for c in ChannelId::ALL {
            dn.insert(c.name().into(), Value::String(self.display_names[c.index()].clone()));
        }
        let mut ch = Map::new();
        for c in ChannelId::APP {
            let f = self.channel(c);
            ch.insert(c.name().into(), json!({ "monitor": f.monitor.to_file(), "stream": f.stream.to_file() }));
        }
        let mut aa = Map::new();
        for (k, v) in &self.app_assignments {
            aa.insert(k.clone(), Value::String(v.name().into()));
        }
        let mut wdn = Map::new();
        for (k, v) in &self.windows_device_names {
            wdn.insert(k.to_string(), Value::String(v.clone()));
        }
        let mut eq = Map::new();
        let mut chains = Map::new();
        for c in chain::CHANNELS {
            let e = self.eq(c);
            eq.insert(c.name().into(), json!({ "presetId": e.preset_id, "values": e.values.to_file() }));
            chains.insert(c.name().into(), self.chain(c).to_file());
        }
        let mut v = json!({
            "version": self.version,
            "displayNames": dn,
            "channels": ch,
            "master": {
                "monitor": self.master.monitor.to_file(), "stream": self.master.stream.to_file(),
                "outputDeviceId": self.master.output_device_id, "outputDeviceName": self.master.output_device_name,
            },
            "mic": {
                "inputDeviceId": self.mic.input_device_id, "inputDeviceName": self.mic.input_device_name,
                "main": self.mic.main.to_file(), "monitor": self.mic.monitor.to_file(), "stream": self.mic.stream.to_file(),
                "processing": self.mic_processing().to_file(),
            },
            "chatMix": num(self.chat_mix),
            "chatMixLeft": self.chat_mix_left.name(),
            "chatMixRight": self.chat_mix_right.name(),
            "appAssignments": aa,
            "windowsDeviceNames": wdn,
            "reapplyDeviceNames": self.reapply_device_names,
            "eq": eq,
            "chains": chains,
        });
        crate::json::tidy_numbers(&mut v);
        v
    }

    /// Reads a settings document of any version and normalizes it. `Err` = the document is invalid (wrong JSON type, an enum
    /// as a number or an unknown enum name); the caller treats the file as corrupt. A JSON `null` document is the defaults.
    pub fn from_json(v: &Value) -> FileResult<Settings> {
        let Some(o) = FileObj::from(v, "")? else { return Ok(Settings::default()) };
        let mut s = Settings::default();
        // The version 4 fields: what a channel without a stored chain migrates from (BEHAVIOUR.md 17.4).
        let mut legacy_eq: [ChannelEq; 5] = ChannelId::EQ.map(ChannelEq::default_for);
        let mut legacy_mic = MicProcessing::default();
        if let Some(x) = o.i32("version")? {
            s.version = x;
        }
        if let Some(d) = o.obj("displayNames")? {
            for (k, val) in d.map {
                let c = ChannelId::parse_file(k).ok_or_else(|| format!("displayNames: unknown channel '{k}'"))?;
                s.display_names[c.index()] = match val {
                    Value::Null => String::new(),
                    Value::String(n) => n.clone(),
                    _ => return Err(format!("displayNames.{k}: expected a string")),
                };
            }
        }
        if let Some(d) = o.obj("channels")? {
            for (k, val) in d.map {
                let c = ChannelId::parse_file(k).ok_or_else(|| format!("channels: unknown channel '{k}'"))?;
                let Some(co) = FileObj::from(val, &format!("channels.{k}"))? else {
                    if c.is_app() {
                        *s.channel_mut(c) = ChannelFaders::default();
                    }
                    continue;
                };
                let f = ChannelFaders {
                    monitor: Fader::read(&co, "monitor", Fader::default())?,
                    stream: Fader::read(&co, "stream", Fader::default())?,
                };
                if c.is_app() {
                    *s.channel_mut(c) = f;
                }
            }
        }
        if let Some(m) = o.obj("master")? {
            s.master.monitor = Fader::read(&m, "monitor", Fader::default())?;
            s.master.stream = Fader::read(&m, "stream", Fader::default())?;
            s.master.output_device_id = m.str("outputDeviceId")?.map(str::to_string);
            s.master.output_device_name = m.str("outputDeviceName")?.map(str::to_string);
        }
        if let Some(m) = o.obj("mic")? {
            s.mic.input_device_id = m.str("inputDeviceId")?.map(str::to_string);
            s.mic.input_device_name = m.str("inputDeviceName")?.map(str::to_string);
            s.mic.main = Fader::read(&m, "main", Fader::default())?;
            s.mic.monitor = Fader::read(&m, "monitor", mic_monitor_default())?;
            s.mic.stream = Fader::read(&m, "stream", Fader::default())?;
            if let Some(p) = m.obj("processing")? {
                legacy_mic = MicProcessing::from_file(&p)?;
            }
        }
        if let Some(x) = o.f64("chatMix")? {
            s.chat_mix = x;
        }
        if let Some(x) = o.enumeration("chatMixLeft", ChannelId::parse_file)? {
            s.chat_mix_left = x;
        }
        if let Some(x) = o.enumeration("chatMixRight", ChannelId::parse_file)? {
            s.chat_mix_right = x;
        }
        if let Some(d) = o.obj("appAssignments")? {
            s.app_assignments.clear();
            for (k, val) in d.map {
                let Value::String(name) = val else { return Err(format!("appAssignments.{k}: expected a channel name")) };
                let c = ChannelId::parse_file(name).ok_or_else(|| format!("appAssignments.{k}: unknown channel '{name}'"))?;
                s.app_assignments.push((k.clone(), c));
            }
        }
        if let Some(d) = o.obj("windowsDeviceNames")? {
            for (k, val) in d.map {
                let line = parse_int_key(k).ok_or_else(|| format!("windowsDeviceNames: '{k}' is not a line number"))?;
                match val {
                    Value::Null => {} // not a valid name: dropped
                    Value::String(n) => s.windows_device_names.push((line, n.clone())),
                    _ => return Err(format!("windowsDeviceNames.{k}: expected a string")),
                }
            }
        }
        if let Some(x) = o.bool("reapplyDeviceNames")? {
            s.reapply_device_names = x;
        }
        if let Some(d) = o.obj("eq")? {
            // A file with `eq` lists the channels it has; the others get their defaults.
            for (k, val) in d.map {
                let c = ChannelId::parse_file(k).ok_or_else(|| format!("eq: unknown channel '{k}'"))?;
                let entry = match FileObj::from(val, &format!("eq.{k}"))? {
                    None => ChannelEq::default_for(c),
                    Some(eo) => {
                        let preset_id = if eo.get("presetId").is_some() {
                            eo.str("presetId")?.map(str::to_string)
                        } else {
                            Some(crate::presets::FLAT_ID.to_string()) // the .NET default of a ChannelEqSettings read from a file
                        };
                        let values = match eo.obj("values")? {
                            Some(vo) => EqValues::from_file(&vo)?,
                            None => EqValues::flat(c.category()),
                        };
                        ChannelEq { preset_id, values }
                    }
                };
                if c.has_eq() {
                    legacy_eq[c.index()] = entry;
                }
            }
        }
        legacy_mic.normalize();
        for (i, c) in ChannelId::EQ.into_iter().enumerate() {
            let e = &mut legacy_eq[i];
            e.values.normalize(c.category());
            if e.preset_id.as_deref().is_some_and(|p| p.trim().is_empty()) {
                e.preset_id = None;
            }
            s.chains[i] = Chain::from_legacy(c, e, &legacy_mic);
        }
        if let Some(d) = o.obj("chains")? {
            // Version 5: a stored chain wins over the version 4 fields (which are only its mirror).
            for (k, val) in d.map {
                let c = ChannelId::parse_file(k).ok_or_else(|| format!("chains: unknown channel '{k}'"))?;
                let Some(co) = FileObj::from(val, &format!("chains.{k}"))? else { continue };
                if c.has_eq() {
                    s.chains[c.index()] = Chain::from_file(&co, Chain::default_for(c).enabled)?;
                }
            }
        }
        s.normalize();
        Ok(s)
    }
}

fn parse_int_key(k: &str) -> Option<i64> {
    let digits = k.strip_prefix('-').unwrap_or(k);
    if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    k.parse::<i32>().ok().map(i64::from)
}

/// Result of reading the settings file at start.
pub struct Loaded {
    pub settings: Settings,
    /// The file was unreadable and was copied to `<path>.corrupt`.
    pub corrupt: bool,
    /// The file's `version` when it is older than the current one (it will be migrated).
    pub old_version: Option<i64>,
    /// The bytes read, for the migration backup.
    pub original: Option<Vec<u8>>,
}

/// Default path: `%APPDATA%\audiomixer\settings.json`.
pub fn default_path() -> PathBuf {
    let base = std::env::var_os("APPDATA").map(PathBuf::from).unwrap_or_else(|| PathBuf::from("."));
    base.join("audiomixer").join("settings.json")
}

fn with_suffix(path: &Path, suffix: &str) -> PathBuf {
    let mut s = path.as_os_str().to_os_string();
    s.push(suffix);
    PathBuf::from(s)
}

/// Decodes file bytes like .NET `File.ReadAllText` (UTF-8, BOM skipped).
pub fn decode_text(bytes: &[u8]) -> String {
    let b = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(bytes);
    String::from_utf8_lossy(b).into_owned()
}

/// Loads the settings file. A missing file is the defaults; an unreadable one is copied to `<path>.corrupt` (overwriting).
pub fn load(path: &Path) -> Loaded {
    let Ok(bytes) = std::fs::read(path) else {
        return Loaded { settings: Settings::default(), corrupt: false, old_version: None, original: None };
    };
    let parsed: Result<Value, String> = serde_json::from_str(&decode_text(&bytes)).map_err(|e| e.to_string());
    let result = parsed.and_then(|v| {
        let old = v.get("version").and_then(Value::as_i64).filter(|&x| x < CURRENT_VERSION);
        Settings::from_json(&v).map(|s| (s, old))
    });
    match result {
        Ok((settings, old_version)) => Loaded { settings, corrupt: false, old_version, original: Some(bytes) },
        Err(_) => {
            let _ = std::fs::copy(path, with_suffix(path, ".corrupt"));
            Loaded { settings: Settings::default(), corrupt: true, old_version: None, original: None }
        }
    }
}

/// Keeps a one-time copy of a file written by an older version (`settings.json.bak-v<old>`) before it is rewritten in the
/// current format. An existing backup is never overwritten. Returns the backup path when one was written.
pub fn backup_before_migration(path: &Path, loaded: &Loaded) -> std::io::Result<Option<PathBuf>> {
    let (Some(old), Some(bytes)) = (loaded.old_version, loaded.original.as_ref()) else { return Ok(None) };
    let backup = with_suffix(path, &format!(".bak-v{old}"));
    if backup.exists() {
        return Ok(None);
    }
    std::fs::write(&backup, bytes)?;
    Ok(Some(backup))
}

/// Pretty JSON with two-space indentation.
pub fn to_text(v: &Value) -> String {
    serde_json::to_string_pretty(v).unwrap_or_default()
}

/// Writes atomically (`<path>.tmp`, then rename). A write whose content equals the file's is skipped; returns whether it wrote.
pub fn write_atomic(path: &Path, text: &str) -> std::io::Result<bool> {
    if let Some(dir) = path.parent().filter(|d| !d.as_os_str().is_empty()) {
        std::fs::create_dir_all(dir)?;
    }
    if let Ok(cur) = std::fs::read(path) {
        if decode_text(&cur) == text {
            return Ok(false);
        }
    }
    let tmp = with_suffix(path, ".tmp");
    std::fs::write(&tmp, text)?;
    std::fs::rename(&tmp, path)?;
    Ok(true)
}

pub fn save(path: &Path, s: &Settings) -> std::io::Result<bool> {
    write_atomic(path, &to_text(&s.to_json()))
}

#[cfg(test)]
mod tests {
    use super::*;

    const SPEC: &str = concat!(env!("CARGO_MANIFEST_DIR"), "/../../../spec/settings");

    fn read(name: &str) -> String {
        std::fs::read_to_string(format!("{SPEC}/{name}")).unwrap()
    }

    /// `LEGATO_UPDATE_SPEC=1 cargo test -p legato-core migration_fixtures` writes the `expectedV5` files from this
    /// implementation (review the diff before committing).
    fn update() -> bool {
        std::env::var("LEGATO_UPDATE_SPEC").is_ok_and(|v| v == "1")
    }

    /// Every case of spec/settings/fixtures.json: reading `input` gives exactly `expectedV5`, and reading `expectedV5` gives it
    /// back. The version 4 mirror in `expectedV5` is exactly the .NET `expected` document (BEHAVIOUR.md 10.4).
    #[test]
    fn migration_fixtures() {
        let manifest: Value = serde_json::from_str(&read("fixtures.json")).unwrap();
        for c in manifest["cases"].as_array().unwrap() {
            let name = c["name"].as_str().unwrap();
            let file = c["expectedV5"].as_str().unwrap();
            let input = read(c["input"].as_str().unwrap());
            let got = serde_json::from_str::<Value>(&input).map_err(|e| e.to_string()).and_then(|v| Settings::from_json(&v));
            let corrupt = c["corrupt"].as_bool().unwrap();
            if update() && !corrupt && file != c["input"].as_str().unwrap() {
                let s = got.as_ref().expect("readable");
                std::fs::write(format!("{SPEC}/{file}"), to_text(&s.to_json()) + "\n").unwrap();
            }
            let expected: Value = serde_json::from_str(&read(file)).unwrap();
            match got {
                Ok(s) => {
                    assert!(!corrupt, "{name}: should be invalid");
                    assert_eq!(s.to_json(), expected, "{name}");
                }
                Err(e) => assert!(corrupt, "{name}: unexpected error {e}"),
            }
            let again = Settings::from_json(&expected).unwrap();
            assert_eq!(again.to_json(), expected, "{name}: expectedV5 is not stable");
            let mut mirror = expected.clone();
            mirror.as_object_mut().unwrap().remove("chains");
            mirror["version"] = json!(4);
            let dotnet: Value = serde_json::from_str(&read(c["expected"].as_str().unwrap())).unwrap();
            assert_eq!(mirror, dotnet, "{name}: the version 4 mirror differs from the .NET expected document");
        }
    }

    #[test]
    fn defaults_are_the_empty_case() {
        let expected: Value = serde_json::from_str(&read("empty.expected.v5.json")).unwrap();
        assert_eq!(Settings::default().to_json(), expected);
        assert_eq!(Settings::from_json(&Value::Null).unwrap().to_json(), expected);
    }

    #[test]
    fn load_corrupt_and_backup() {
        let dir = std::env::temp_dir().join(format!("legato-settings-test-{}", crate::random_hex(8)));
        std::fs::create_dir_all(&dir).unwrap();
        let p = dir.join("settings.json");
        std::fs::write(&p, "{ \"chatMix\": ").unwrap();
        let l = load(&p);
        assert!(l.corrupt);
        assert_eq!(std::fs::read_to_string(dir.join("settings.json.corrupt")).unwrap(), "{ \"chatMix\": ");

        std::fs::write(&p, read("v1.input.json")).unwrap();
        let l = load(&p);
        assert_eq!(l.old_version, Some(1));
        let b = backup_before_migration(&p, &l).unwrap().unwrap();
        assert_eq!(std::fs::read_to_string(&b).unwrap(), read("v1.input.json"));
        assert!(save(&p, &l.settings).unwrap());
        assert!(!save(&p, &l.settings).unwrap(), "unchanged content is not rewritten");
        // A second start does not touch the backup again.
        std::fs::write(&p, "{\"version\": 1, \"chatMix\": 0.5}").unwrap();
        let l2 = load(&p);
        assert!(backup_before_migration(&p, &l2).unwrap().is_none());
        assert_eq!(std::fs::read_to_string(&b).unwrap(), read("v1.input.json"));
        // A missing file needs no backup; a version 4 file gets one (it is rewritten as version 5).
        let none = load(&dir.join("missing.json"));
        assert!(none.old_version.is_none());
        let p4 = dir.join("v4.json");
        std::fs::write(&p4, read("v4.input.json")).unwrap();
        let l4 = load(&p4);
        assert_eq!(l4.old_version, Some(4));
        assert_eq!(backup_before_migration(&p4, &l4).unwrap().unwrap(), dir.join("v4.json.bak-v4"));
        let _ = std::fs::remove_dir_all(&dir);
    }
}
