//! docs/BEHAVIOUR.md 9: mapping one SteelSeries Sonar config (`configs.data`) to EQ values. Pure; the database is read by
//! the server.

use crate::eq::{
    EqValues, FilterType, BAND_COUNT, FREQUENCY_MAX, FREQUENCY_MIN, GAIN_MAX, GAIN_MIN, PRESET_NAME_MAX, Q_MAX, Q_MIN, TONE_MAX, TONE_MIN,
};
use crate::model::{Category, ChannelId};
use crate::names::{utf16_len, utf16_prefix};
use serde_json::{Map, Value};

/// `configs.vad` to channel: 1 Game, 2 Chat, 3 Mic, 4 Media, 5 Aux.
pub fn channel_for_role(role: i64) -> Option<ChannelId> {
    match role {
        1 => Some(ChannelId::Game),
        2 => Some(ChannelId::Chat),
        3 => Some(ChannelId::Mic),
        4 => Some(ChannelId::Media),
        5 => Some(ChannelId::Aux),
        _ => None,
    }
}

pub fn filter_type(sonar: &str) -> Option<FilterType> {
    match sonar {
        "peakingEQ" => Some(FilterType::Peaking),
        "lowShelving" => Some(FilterType::LowShelf),
        "highShelving" => Some(FilterType::HighShelf),
        "lowPass" => Some(FilterType::LowPass),
        "highPass" => Some(FilterType::HighPass),
        "notchFilter" => Some(FilterType::Notch),
        _ => None,
    }
}

const TOP_LEVEL: [&str; 6] =
    ["bassBoostState", "trebleBoostState", "voiceClarityState", "generalGain", "parametricEQ", "globalEnableState"];
const FILTER_KEYS: [&str; 5] = ["enabled", "frequency", "gain", "qFactor", "type"];

pub struct Mapped {
    pub values: EqValues,
    pub ignored_fields: Vec<String>,
    pub warnings: Vec<String>,
}

/// .NET's shortest round-trip number formatting ("15", "2.5", "1E+21").
pub fn format_number(d: f64) -> String {
    if d.fract() == 0.0 && d.abs() < 1e15 {
        return format!("{}", d as i64);
    }
    let s = format!("{d}");
    if d.abs() >= 1e15 || (d != 0.0 && d.abs() < 1e-4) {
        // .NET switches to exponent form: 1E+21, 1E-05
        let e = format!("{d:E}");
        let (m, exp) = e.split_once('E').unwrap_or((&e, "0"));
        let exp: i32 = exp.parse().unwrap_or(0);
        return format!("{m}E{}{:02}", if exp < 0 { '-' } else { '+' }, exp.abs());
    }
    s
}

fn num(obj: &Map<String, Value>, key: &str, fallback: f64, warnings: &mut Vec<String>, min: f64, max: f64, path: Option<&str>) -> f64 {
    let Some(Value::Number(n)) = obj.get(key) else { return fallback };
    let Some(d) = n.as_f64().filter(|d| d.is_finite()) else { return fallback };
    if d < min || d > max {
        let p = path.map(|p| format!("{p}.{key}")).unwrap_or_else(|| key.to_string());
        warnings.push(format!("{p}: {} clamped to {}..{}.", format_number(d), format_number(min), format_number(max)));
        return d.clamp(min, max);
    }
    d
}

fn tone(root: &Map<String, Value>, key: &str, warnings: &mut Vec<String>) -> f64 {
    let Some(Value::Object(s)) = root.get(key) else { return 0.0 };
    if matches!(s.get("enabled"), Some(Value::Bool(false))) {
        return 0.0;
    }
    num(s, "value", 0.0, warnings, TONE_MIN, TONE_MAX, Some(key))
}

fn filter_index(name: &str) -> Option<usize> {
    let n: i64 = name.strip_prefix("filter")?.trim().parse().ok()?;
    (1..=BAND_COUNT as i64).contains(&n).then(|| (n - 1) as usize)
}

/// Maps one config. `Err` when the data is not a JSON object.
pub fn map(json: &str, category: Category) -> Result<Mapped, String> {
    let root: Value = serde_json::from_str(json).map_err(|e| e.to_string())?;
    let Value::Object(root) = root else { return Err("Config data is not a JSON object.".into()) };
    let mut ignored = Vec::new();
    let mut warnings = Vec::new();
    let mut v = EqValues::flat(category);
    for k in root.keys() {
        if !TOP_LEVEL.contains(&k.as_str()) {
            ignored.push(k.clone());
        }
    }
    if let Some(Value::Bool(b)) = root.get("globalEnableState") {
        v.enabled = *b;
    }
    v.preamp = num(&root, "generalGain", 0.0, &mut warnings, TONE_MIN, TONE_MAX, None);
    v.bass_boost = tone(&root, "bassBoostState", &mut warnings);
    v.treble_boost = tone(&root, "trebleBoostState", &mut warnings);
    v.voice_clarity = tone(&root, "voiceClarityState", &mut warnings);
    if let Some(Value::Object(peq)) = root.get("parametricEQ") {
        let eq_on = !matches!(peq.get("enabled"), Some(Value::Bool(false)));
        for (name, f) in peq {
            if name == "enabled" {
                continue;
            }
            let (Some(idx), Value::Object(f)) = (filter_index(name), f) else {
                ignored.push(format!("parametricEQ.{name}"));
                continue;
            };
            let path = format!("parametricEQ.{name}");
            for k in f.keys() {
                if !FILTER_KEYS.contains(&k.as_str()) {
                    ignored.push(format!("{path}.{k}"));
                }
            }
            let band = &mut v.bands[idx];
            band.enabled = eq_on && !matches!(f.get("enabled"), Some(Value::Bool(false)));
            band.frequency = num(f, "frequency", band.frequency, &mut warnings, FREQUENCY_MIN, FREQUENCY_MAX, Some(&path));
            band.gain = num(f, "gain", 0.0, &mut warnings, GAIN_MIN, GAIN_MAX, Some(&path));
            band.q = num(f, "qFactor", 0.7071, &mut warnings, Q_MIN, Q_MAX, Some(&path));
            let type_name = match f.get("type") {
                Some(Value::String(s)) => s.as_str(),
                _ => "peakingEQ",
            };
            match filter_type(type_name) {
                Some(t) => band.ty = t,
                None => {
                    band.enabled = false;
                    ignored.push(format!("{path}.type ({type_name})"));
                    warnings.push(format!("{path}: unknown filter type '{type_name}', band disabled."));
                }
            }
        }
        if !eq_on {
            for b in &mut v.bands {
                b.enabled = false;
            }
        }
    }
    v.normalize(category);
    Ok(Mapped { values: v, ignored_fields: ignored, warnings })
}

/// "Sonar Game: Custom" (empty name: Unnamed), control characters removed, at most 40 characters.
pub fn preset_name(channel: ChannelId, name: &str) -> String {
    let n = if name.trim().is_empty() { "Unnamed" } else { name.trim() };
    let full: String = format!("Sonar {}: {n}", channel.name()).chars().filter(|c| !c.is_control()).collect();
    if utf16_len(&full) > PRESET_NAME_MAX {
        utf16_prefix(&full, PRESET_NAME_MAX).to_string()
    } else {
        full
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn numbers_are_formatted_like_dotnet() {
        assert_eq!(format_number(20.0), "20");
        assert_eq!(format_number(-12.0), "-12");
        assert_eq!(format_number(2.5), "2.5");
        assert_eq!(format_number(0.1), "0.1");
        assert_eq!(format_number(1e21), "1E+21");
    }

    #[test]
    fn fixture_configs_map_to_the_expected_report() {
        let rows: Value = serde_json::from_str(include_str!("../../../../conformance/fixtures/sonar-configs.json")).unwrap();
        let expected: Value = serde_json::from_str(include_str!("../../../../conformance/fixtures/sonar-import.expected.json")).unwrap();
        let mut i = 0;
        for row in rows.as_array().unwrap() {
            let Some(ch) = channel_for_role(row["role"].as_i64().unwrap()) else { continue };
            let data = match &row["data"] {
                Value::String(s) => s.clone(),
                v => v.to_string(),
            };
            let Ok(m) = map(&data, ch.category()) else { continue };
            let want = &expected["imported"][i];
            i += 1;
            let mut api = m.values.to_api();
            crate::json::tidy_numbers(&mut api);
            assert_eq!(api, want["preset"]["eq"], "{}", row["name"]);
            assert_eq!(preset_name(ch, row["name"].as_str().unwrap()), want["preset"]["name"].as_str().unwrap());
            let mut ig = m.ignored_fields.clone();
            ig.sort();
            let want_ig: Vec<String> = want["ignoredFields"].as_array().unwrap().iter().map(|x| x.as_str().unwrap().to_string()).collect();
            assert_eq!(ig, want_ig);
            let mut wf: Vec<String> = m.warnings.iter().map(|w| w.split(": ").next().unwrap().to_string()).collect();
            wf.sort();
            let want_wf: Vec<String> = want["warningFields"].as_array().unwrap().iter().map(|x| x.as_str().unwrap().to_string()).collect();
            assert_eq!(wf, want_wf);
        }
        assert_eq!(i, expected["imported"].as_array().unwrap().len());
    }
}
