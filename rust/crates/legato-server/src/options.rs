//! Process options (BEHAVIOUR.md 14). Precedence, low to high: `appsettings.json` next to the executable (section
//! "AudioMixer"), `AUDIOMIXER_*` environment variables, the command line.

use std::collections::HashMap;
use std::path::PathBuf;

pub const DEFAULT_PORT: u16 = 47800;

#[derive(Clone, Debug)]
pub struct Options {
    pub port: u16,
    pub settings_path: Option<PathBuf>,
    pub open_browser: bool,
    pub audio: bool,
    pub fake_routing: bool,
    pub token: Option<String>,
    pub fixture_devices: bool,
    /// With `fixture_devices`: the fake engine reports silence (every meter level 0).
    pub fixture_silent: bool,
    pub no_rename_helper: bool,
    pub allow_rename_helper: bool,
    pub sonar_db: Option<PathBuf>,
    pub session_poll_ms: u64,
    /// `--buffer-ms`: target fill of every output's drift reader (10..=60), None for the defaults (monitor 25, cables 30).
    pub buffer_ms: Option<f64>,
}

impl Options {
    /// Routing is simulated with --fake-routing and always without audio.
    pub fn routing_simulated(&self) -> bool {
        self.fake_routing || !self.audio
    }

    /// The flag that keeps this instance away from the rename helper, or None when it may contact it.
    pub fn rename_helper_disabled_reason(&self) -> Option<&'static str> {
        if self.no_rename_helper {
            Some("--no-rename-helper")
        } else if self.fixture_devices {
            Some("--fixture-devices")
        } else if self.allow_rename_helper {
            None
        } else if !self.audio {
            Some("--no-audio")
        } else if self.fake_routing {
            Some("--fake-routing")
        } else {
            None
        }
    }
}

pub const TOKEN_RULE: &str = "The API token must be 16 to 200 characters from A-Z a-z 0-9 - _ (base64url).";

pub fn is_valid_token(t: &str) -> bool {
    (16..=200).contains(&t.len()) && t.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
}

fn bare_flag(a: &str) -> Option<(&'static str, &'static str)> {
    Some(match a {
        "--no-browser" => ("openbrowser", "false"),
        "--no-audio" => ("audio", "false"),
        "--fake-routing" => ("fakerouting", "true"),
        "--fixture-devices" => ("fixturedevices", "true"),
        "--fixture-silent" => ("fixturesilent", "true"),
        "--no-rename-helper" => ("norenamehelper", "true"),
        "--allow-rename-helper" => ("allowrenamehelper", "true"),
        _ => return None,
    })
}

fn switch_key(k: &str) -> String {
    let k = k.trim_start_matches('-').trim_start_matches('/');
    let lower = k.to_ascii_lowercase();
    match lower.as_str() {
        "port" => "port".into(),
        "settings" => "settingspath".into(),
        "token" => "token".into(),
        "sonar-db" => "sonardbpath".into(),
        "buffer-ms" => "bufferms".into(),
        _ => lower.strip_prefix("audiomixer:").unwrap_or(&lower).to_string(),
    }
}

/// Collects raw key/value pairs (keys lower-case, without the section).
pub fn collect(args: &[String]) -> HashMap<String, String> {
    let mut kv: HashMap<String, String> = HashMap::new();
    // appsettings.json next to the executable
    if let Some(dir) = std::env::current_exe().ok().and_then(|p| p.parent().map(|d| d.to_path_buf())) {
        if let Ok(text) = std::fs::read_to_string(dir.join("appsettings.json")) {
            if let Ok(serde_json::Value::Object(root)) = serde_json::from_str::<serde_json::Value>(&text) {
                if let Some((_, serde_json::Value::Object(sec))) = root.iter().find(|(k, _)| k.eq_ignore_ascii_case("AudioMixer")) {
                    for (k, v) in sec {
                        let s = match v {
                            serde_json::Value::String(s) => s.clone(),
                            serde_json::Value::Null => continue,
                            other => other.to_string(),
                        };
                        kv.insert(k.to_ascii_lowercase(), s);
                    }
                }
            }
        }
    }
    let env = |name: &str| std::env::var(name).ok().filter(|v| !v.is_empty());
    let on = |name: &str| env(name).is_some_and(|v| v != "0");
    if let Some(v) = env("AUDIOMIXER_PORT") {
        kv.insert("port".into(), v);
    }
    if let Some(v) = env("AUDIOMIXER_SETTINGS") {
        kv.insert("settingspath".into(), v);
    }
    if let Some(v) = env("AUDIOMIXER_TOKEN") {
        kv.insert("token".into(), v);
    }
    if on("AUDIOMIXER_NO_BROWSER") {
        kv.insert("openbrowser".into(), "false".into());
    }
    if on("AUDIOMIXER_NO_AUDIO") {
        kv.insert("audio".into(), "false".into());
    }
    if on("AUDIOMIXER_FAKE_ROUTING") {
        kv.insert("fakerouting".into(), "true".into());
    }
    if on("AUDIOMIXER_FIXTURE_DEVICES") {
        kv.insert("fixturedevices".into(), "true".into());
    }
    if on("AUDIOMIXER_FIXTURE_SILENT") {
        kv.insert("fixturesilent".into(), "true".into());
    }
    if on("AUDIOMIXER_NO_RENAME_HELPER") {
        kv.insert("norenamehelper".into(), "true".into());
    }
    if on("AUDIOMIXER_ALLOW_RENAME_HELPER") {
        kv.insert("allowrenamehelper".into(), "true".into());
    }
    if let Some(v) = env("AUDIOMIXER_SONAR_DB") {
        kv.insert("sonardbpath".into(), v);
    }
    let mut i = 0;
    while i < args.len() {
        let a = &args[i];
        i += 1;
        if let Some((k, v)) = bare_flag(a) {
            kv.insert(k.into(), v.into());
            continue;
        }
        if !(a.starts_with("--") || a.starts_with('/')) {
            continue;
        }
        if let Some((k, v)) = a.split_once('=') {
            kv.insert(switch_key(k), v.to_string());
        } else if i < args.len() {
            kv.insert(switch_key(a), args[i].clone());
            i += 1;
        }
    }
    kv
}

fn parse_bool(kv: &HashMap<String, String>, key: &str, default: bool) -> Result<bool, String> {
    match kv.get(key) {
        None => Ok(default),
        Some(v) if v.eq_ignore_ascii_case("true") => Ok(true),
        Some(v) if v.eq_ignore_ascii_case("false") => Ok(false),
        Some(v) => Err(format!("invalid option value: '{v}' is not a valid Boolean for {key}.")),
    }
}

/// Validated options, or the one-line reason for exit code 2 (the rejected token is never echoed).
pub fn parse(args: &[String]) -> Result<Options, String> {
    let kv = collect(args);
    let port = match kv.get("port") {
        None => i64::from(DEFAULT_PORT),
        Some(p) => p.trim().parse::<i64>().map_err(|_| format!("invalid option value: '{p}' is not a valid port number."))?,
    };
    if !(1..=65535).contains(&port) {
        return Err(format!("--port must be 1 to 65535 (got {port})."));
    }
    let token = kv.get("token").filter(|t| !t.is_empty()).cloned();
    if let Some(t) = &token {
        if !is_valid_token(t) {
            return Err(TOKEN_RULE.into());
        }
    }
    let session_poll_ms = kv.get("sessionpollms").and_then(|v| v.parse::<u64>().ok()).unwrap_or(2000).max(10);
    let buffer_ms = match kv.get("bufferms") {
        None => None,
        Some(v) => {
            let (lo, hi) = legato_engine::dsp::drift::BUFFER_MS_RANGE;
            let n = v.trim().parse::<f64>().ok().filter(|n| n.is_finite() && (lo..=hi).contains(n));
            Some(n.ok_or_else(|| format!("--buffer-ms must be {lo} to {hi} (got '{v}')."))?)
        }
    };
    Ok(Options {
        buffer_ms,
        port: port as u16,
        settings_path: kv.get("settingspath").filter(|s| !s.is_empty()).map(PathBuf::from),
        open_browser: parse_bool(&kv, "openbrowser", true)?,
        audio: parse_bool(&kv, "audio", true)?,
        fake_routing: parse_bool(&kv, "fakerouting", false)?,
        token,
        fixture_devices: parse_bool(&kv, "fixturedevices", false)?,
        fixture_silent: parse_bool(&kv, "fixturesilent", false)?,
        no_rename_helper: parse_bool(&kv, "norenamehelper", false)?,
        allow_rename_helper: parse_bool(&kv, "allowrenamehelper", false)?,
        sonar_db: kv.get("sonardbpath").filter(|s| !s.is_empty()).map(PathBuf::from),
        session_poll_ms,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn a(v: &[&str]) -> Vec<String> {
        v.iter().map(|s| s.to_string()).collect()
    }

    #[test]
    fn harness_flags() {
        let o = parse(&a(&[
            "--port",
            "47811",
            "--no-audio",
            "--fake-routing",
            "--no-browser",
            "--settings",
            "x.json",
            "--token",
            "conf-token-0123456789",
            "--fixture-devices",
            "--no-rename-helper",
            "--sonar-db",
            "db",
        ]))
        .unwrap();
        assert_eq!(o.port, 47811);
        assert!(!o.audio && o.fake_routing && !o.open_browser && o.fixture_devices && o.no_rename_helper);
        assert_eq!(o.token.as_deref(), Some("conf-token-0123456789"));
        assert_eq!(o.rename_helper_disabled_reason(), Some("--no-rename-helper"));
        assert!(o.routing_simulated());
    }

    #[test]
    fn bad_values_exit_2() {
        assert!(parse(&a(&["--port", "0"])).is_err());
        assert!(parse(&a(&["--port", "65536"])).is_err());
        assert!(parse(&a(&["--port", "http"])).is_err());
        let e = parse(&a(&["--token", "has spaces in it 1234567890"])).unwrap_err();
        assert!(!e.contains("has spaces"));
        assert!(parse(&a(&["--token", &"x".repeat(201)])).is_err());
        assert!(parse(&a(&["--token", "abcDEF012-_ghijk"])).is_ok());
        assert!(parse(&a(&["--port=47900"])).is_ok_and(|o| o.port == 47900));
        assert!(parse(&a(&["--buffer-ms", "9"])).is_err());
        assert!(parse(&a(&["--buffer-ms", "61"])).is_err());
        assert!(parse(&a(&["--buffer-ms", "x"])).is_err());
        assert_eq!(parse(&a(&["--buffer-ms", "35"])).unwrap().buffer_ms, Some(35.0));
        assert_eq!(parse(&a(&[])).unwrap().buffer_ms, None);
    }
}
