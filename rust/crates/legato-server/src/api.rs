//! The /api/v1 routes (API.md "Endpoints"). Each handler reads its body strictly, validates, changes the mixer and returns
//! the updated resource; the mixer publishes the deltas under the same lock.

use crate::http::{error_response, is_json_content_type, json_response, App};
use crate::mixer::{Mixer, METER_RATE_HZ};
use crate::problem::{parse_strict, ApiError, ApiResult, Obj, Validator};
use axum::body::{Body, Bytes};
use axum::extract::ws::WebSocketUpgrade;
use axum::extract::FromRequestParts;
use axum::http::request::Parts;
use axum::http::{header, HeaderValue, Method};
use axum::response::Response;
use legato_core::chain::{self as cchain, Chain, EffectType, Stage};
use legato_core::eq::{self, EqValues, FilterType};
use legato_core::json::tidy_numbers;
use legato_core::mic::{self, CompressorMode};
use legato_core::model::{Category, ChannelId};
use legato_core::names;
use legato_core::presets;
use legato_core::settings::{Fader, Settings};
use legato_platform::HelperError;
use serde_json::{json, Value};
use std::sync::Arc;

pub const API_VERSION: &str = "1.0.0";
const OPENAPI: &str = include_str!("../../../../api/openapi.json");
const EVENTS_SCHEMA: &str = include_str!("../../../../api/events.schema.json");

/// Every route: (method, pattern below /api/v1). `*` = any method.
const ROUTES: &[(&str, &str)] = &[
    ("GET", "version"),
    ("GET", "health"),
    ("GET", "state"),
    ("GET", "engine"),
    ("GET", "channels"),
    ("GET", "channels/{c}"),
    ("PATCH", "channels/{c}"),
    ("GET", "channels/mic/processing"),
    ("PATCH", "channels/mic/processing"),
    ("POST", "channels/mic/processing/reset"),
    ("GET", "master"),
    ("PATCH", "master"),
    ("GET", "chatmix"),
    ("PUT", "chatmix"),
    ("GET", "devices"),
    ("PUT", "devices/output"),
    ("PUT", "devices/input"),
    ("POST", "devices/refresh"),
    ("GET", "sessions"),
    ("GET", "sessions/{pid}"),
    ("PUT", "sessions/{pid}/route"),
    ("DELETE", "sessions/{pid}/route"),
    ("POST", "sessions/reset-routes"),
    ("GET", "settings"),
    ("PUT", "settings"),
    ("GET", "eq"),
    ("GET", "channels/{c}/eq"),
    ("PATCH", "channels/{c}/eq"),
    ("PUT", "channels/{c}/eq/preset"),
    ("GET", "channels/{c}/eq/response"),
    ("GET", "presets"),
    ("POST", "presets"),
    ("GET", "presets/{id}"),
    ("PATCH", "presets/{id}"),
    ("DELETE", "presets/{id}"),
    ("POST", "presets/import/sonar"),
    ("GET", "device-names"),
    ("PATCH", "device-names"),
    ("POST", "channels/{c}/rename-device"),
    ("POST", "master/streaming/rename-device"),
    ("GET", "effects"),
    ("GET", "channels/{c}/chain"),
    ("PUT", "channels/{c}/chain"),
    ("PATCH", "channels/{c}/chain/stages/{s}"),
    ("GET", "openapi.json"),
    ("GET", "events.schema.json"),
    ("*", "events"),
];

fn percent_decode(s: &str) -> String {
    let b = s.as_bytes();
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        if b[i] == b'%' && i + 2 < b.len() {
            if let Ok(x) = u8::from_str_radix(&s[i + 1..i + 3], 16) {
                out.push(x);
                i += 3;
                continue;
            }
        }
        out.push(b[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

/// Finds the route: literal segments beat parameters; a path known for other methods is 405, an unknown one 404.
fn route(method: &Method, path: &str) -> Result<(&'static str, Vec<String>), ApiError> {
    let rest = path[crate::http::PREFIX.len()..].trim_matches('/');
    let segs: Vec<&str> = if rest.is_empty() { Vec::new() } else { rest.split('/').collect() };
    let mut path_match = false;
    let mut best: Option<(&'static str, Vec<String>, usize)> = None;
    for (m, pat) in ROUTES {
        let ps: Vec<&str> = pat.split('/').collect();
        if ps.len() != segs.len() {
            continue;
        }
        let mut params = Vec::new();
        let ok = ps.iter().zip(&segs).all(|(p, s)| {
            if p.starts_with('{') {
                params.push(percent_decode(s));
                !s.is_empty()
            } else {
                p.eq_ignore_ascii_case(s)
            }
        });
        if !ok {
            continue;
        }
        path_match = true;
        if *m != "*" && *m != method.as_str() {
            continue;
        }
        if best.as_ref().is_none_or(|b| params.len() < b.2) {
            let n = params.len();
            best = Some((pat, params, n));
        }
    }
    match best {
        Some((p, params, _)) => Ok((p, params)),
        None if path_match => Err(ApiError::new(405, "method_not_allowed", "The HTTP method is not supported on this path.")),
        None => Err(ApiError::not_found("No such API route.")),
    }
}

fn query(parts: &Parts, key: &str) -> Option<String> {
    parts.uri.query()?.split('&').find_map(|kv| {
        let (k, v) = kv.split_once('=').unwrap_or((kv, ""));
        (percent_decode(k).eq_ignore_ascii_case(key)).then(|| percent_decode(&v.replace('+', " ")))
    })
}

/// The request body.
struct Body_<'a> {
    bytes: &'a [u8],
    content_type: Option<&'a str>,
}

impl Body_<'_> {
    /// A required JSON body: JSON content type (415), not empty, valid JSON, not null (400).
    fn required(&self) -> ApiResult<Value> {
        if !is_json_content_type(self.content_type) {
            return Err(ApiError::new(415, "unsupported_media_type", "Expected a supported JSON media type."));
        }
        if self.bytes.is_empty() {
            return Err(ApiError::bad_request("A JSON request body is required."));
        }
        let v = parse_strict(self.bytes).map_err(ApiError::bad_request)?;
        if v.is_null() {
            return Err(ApiError::bad_request("The request body must not be null."));
        }
        Ok(v)
    }

    /// An optional JSON body: absent or null is None.
    fn optional(&self) -> ApiResult<Option<Value>> {
        if self.bytes.is_empty() {
            return Ok(None);
        }
        if !is_json_content_type(self.content_type) {
            return Err(ApiError::new(415, "unsupported_media_type", "Expected a supported JSON media type."));
        }
        let v = parse_strict(self.bytes).map_err(ApiError::bad_request)?;
        Ok((!v.is_null()).then_some(v))
    }
}

struct Reply(Value, u64);

pub async fn dispatch(app: Arc<App>, mut parts: Parts, bytes: Bytes, content_type: Option<String>) -> Response {
    let path = parts.uri.path().to_string();
    let (pattern, params) = match route(&parts.method, &path) {
        Ok(r) => r,
        Err(e) => return error_response(&e, &path),
    };
    match pattern {
        "openapi.json" => return text(OPENAPI, "application/json; charset=utf-8"),
        "events.schema.json" => return text(EVENTS_SCHEMA, "application/schema+json"),
        "events" => return crate::ws::events(app, &mut parts, &path).await,
        _ => {}
    }
    let body = Body_ { bytes: &bytes, content_type: content_type.as_deref() };
    let result = if pattern == "presets/import/sonar" {
        import_sonar(&app, &body)
    } else {
        let method = parts.method.as_str().to_string();
        let mut m = app.lock();
        let r = handle(&app, &mut m, &method, pattern, &params, &parts, &body);
        r.map(|v| Reply(v, m.version()))
    };
    match result {
        Ok(Reply(mut v, version)) => {
            tidy_numbers(&mut v);
            json_response(&v, Some(version))
        }
        Err(e) => error_response(&e, &path),
    }
}

fn text(s: &'static str, ct: &'static str) -> Response {
    let mut r = Response::new(Body::from(s));
    r.headers_mut().insert(header::CONTENT_TYPE, HeaderValue::from_static(ct));
    r
}

fn channel_param(id: &str) -> ApiResult<ChannelId> {
    ChannelId::parse_api(id).ok_or_else(|| ApiError::not_found(format!("Unknown channel '{id}'.")))
}

fn pid_param(s: &str) -> ApiResult<u32> {
    if s.is_empty() || !s.bytes().all(|b| b.is_ascii_digit()) {
        return Err(ApiError::bad_request(format!("'{s}' is not a valid process id.")));
    }
    s.parse::<u32>().map_err(|_| ApiError::bad_request(format!("'{s}' is not a valid process id.")))
}

/// A fader update: `{ volume?, muted? }`.
#[derive(Default, Clone, Copy)]
struct FaderUpd {
    volume: Option<f64>,
    muted: Option<bool>,
}

fn fader_upd(o: &Obj, k: &str) -> ApiResult<Option<FaderUpd>> {
    Ok(match o.obj(k, &["volume", "muted"])? {
        None => None,
        Some(f) => Some(FaderUpd { volume: f.f64("volume")?, muted: f.bool("muted")? }),
    })
}

fn apply_fader(f: &mut Fader, u: Option<FaderUpd>) {
    let Some(u) = u else { return };
    if let Some(v) = u.volume.filter(|v| v.is_finite()) {
        f.volume = v.clamp(0.0, 100.0);
    }
    if let Some(m) = u.muted {
        f.muted = m;
    }
}

/// Display name: trimmed, cut to 40; empty = the default.
fn set_name(s: &mut Settings, c: ChannelId, name: &str) {
    let t = name.trim();
    let t = names::utf16_prefix(t, names::NAME_MAX);
    s.display_names[c.index()] = if t.is_empty() { c.name().to_string() } else { t.to_string() };
}

fn handle(app: &App, m: &mut Mixer, method: &str, pattern: &str, p: &[String], parts: &Parts, body: &Body_) -> ApiResult<Value> {
    match (method, pattern) {
        ("GET", "version") => Ok(version_json(app, m)),
        ("GET", "health") => Ok(m.health_json()),
        ("GET", "state") => {
            m.refresh_sessions();
            m.publish();
            Ok(m.state_json())
        }
        ("GET", "engine") => Ok(m.current().engine.clone()),
        ("GET", "channels") => Ok(Value::Array(m.current().channels.clone())),
        ("GET", "channels/{c}") => {
            let c = channel_param(&p[0])?;
            Ok(m.current().channels[c.index()].clone())
        }
        ("PATCH", "channels/{c}") => patch_channel(m, &p[0], body),
        ("GET", "channels/mic/processing") => Ok(m.current().mic_processing.clone()),
        ("PATCH", "channels/mic/processing") => patch_mic_processing(m, body),
        ("POST", "channels/mic/processing/reset") => {
            // The whole mic chain back to the default stages and values; the chain switch is kept.
            let mut chain = Chain::default_for(ChannelId::Mic);
            chain.enabled = m.settings.chain(ChannelId::Mic).enabled;
            m.set_chain(ChannelId::Mic, chain);
            Ok(m.publish().mic_processing.clone())
        }
        ("GET", "effects") => Ok(legato_core::chain::catalog().effects_json.clone()),
        ("GET", "channels/{c}/chain") => {
            let c = channel_param(&p[0])?;
            Ok(m.current().chains[c.index()].clone())
        }
        ("PUT", "channels/{c}/chain") => put_chain(m, &p[0], body),
        ("PATCH", "channels/{c}/chain/stages/{s}") => patch_stage(m, &p[0], &p[1], body),
        ("GET", "master") => Ok(m.current().master.clone()),
        ("PATCH", "master") => patch_master(m, body),
        ("GET", "chatmix") => Ok(m.current().chat_mix.clone()),
        ("PUT", "chatmix") => put_chatmix(m, body),
        ("GET", "devices") => Ok(m.current().devices.clone()),
        ("PUT", "devices/output") | ("PUT", "devices/input") => {
            let v = body.required()?;
            let o = Obj::new(&v, "", &["id"])?;
            let id = o.str("id")?;
            let Some(id) = id.filter(|i| !i.trim().is_empty()) else { return Err(ApiError::field("id", "Required.")) };
            if pattern == "devices/output" {
                m.set_output_device(id)?;
            } else {
                m.set_input_device(id)?;
            }
            Ok(m.publish().devices.clone())
        }
        ("POST", "devices/refresh") => {
            m.refresh_devices();
            Ok(m.publish().devices.clone())
        }
        ("GET", "sessions") => {
            m.refresh_sessions();
            Ok(m.publish().sessions.clone())
        }
        ("GET", "sessions/{pid}") => {
            let pid = pid_param(&p[0])?;
            find_session(m, pid)
        }
        ("PUT", "sessions/{pid}/route") => {
            let pid = pid_param(&p[0])?;
            let v = body.required()?;
            let o = Obj::new(&v, "", &["channel"])?;
            let ch = o.enumeration("channel", ChannelId::parse_api)?;
            let mut val = Validator::default();
            match ch {
                None => val.add("channel", "Required."),
                Some(ChannelId::Mic) => val.add("channel", "Apps can only be routed to game, chat, media or aux."),
                _ => {}
            }
            val.check()?;
            m.assign_app(pid, ch)?;
            find_session(m, pid)
        }
        ("DELETE", "sessions/{pid}/route") => {
            let pid = pid_param(&p[0])?;
            m.assign_app(pid, None)?;
            find_session(m, pid)
        }
        ("POST", "sessions/reset-routes") => {
            m.reset_all_apps()?;
            m.refresh_sessions();
            Ok(m.publish().sessions.clone())
        }
        ("GET", "settings") => Ok(settings_json(m)),
        ("PUT", "settings") => {
            let v = body.required()?;
            let o = Obj::new(&v, "", &["document"])?;
            let doc = match o.raw("document") {
                None | Some(Value::Null) => return Err(ApiError::field("document", "Required.")),
                Some(d) => d,
            };
            if !doc.is_object() {
                return Err(ApiError::bad_request("document must be a JSON object."));
            }
            let s = Settings::from_json(doc).map_err(|e| ApiError::bad_request(format!("Invalid settings document: {e}")))?;
            m.replace_settings(s);
            m.publish();
            Ok(settings_json(m))
        }
        ("GET", "eq") => Ok(Value::Array(m.current().eq.clone())),
        ("GET", "channels/{c}/eq") => {
            let c = eq_channel(&p[0])?;
            Ok(m.current().eq[c.index()].clone())
        }
        ("PATCH", "channels/{c}/eq") => {
            let v = body.required()?;
            let upd = EqUpdate::read(&v, "")?;
            let c = eq_channel(&p[0])?;
            let mut val = Validator::default();
            upd.validate(&mut val, "", c.category());
            val.check()?;
            m.update_eq(c, |values| upd.apply(values))?;
            Ok(m.publish().eq[c.index()].clone())
        }
        ("PUT", "channels/{c}/eq/preset") => {
            let v = body.required()?;
            let o = Obj::new(&v, "", &["presetId"])?;
            let id = o.str("presetId")?;
            let c = eq_channel(&p[0])?;
            let Some(id) = id.filter(|i| !i.trim().is_empty()) else { return Err(ApiError::field("presetId", "Required.")) };
            m.apply_preset(c, id)?;
            Ok(m.publish().eq[c.index()].clone())
        }
        ("GET", "channels/{c}/eq/response") => {
            let n = match query(parts, "points").filter(|s| !s.is_empty()) {
                None => eq::RESPONSE_POINTS_DEFAULT as i64,
                Some(s) => {
                    s.trim().parse::<i32>().map_err(|_| ApiError::bad_request(format!("'{s}' is not a valid value for points.")))?.into()
                }
            };
            let c = eq_channel(&p[0])?;
            let mut val = Validator::default();
            val.range("points", Some(n as f64), 2.0, eq::RESPONSE_POINTS_MAX as f64);
            val.check()?;
            let values = &m.settings.eq(c).values;
            let points: Vec<Value> = eq::response(values, n as usize)
                .into_iter()
                .map(
                    |pt| json!({ "frequency": legato_core::num::round(pt.frequency, 2), "gainDb": legato_core::num::round(pt.gain_db, 3) }),
                )
                .collect();
            Ok(json!({ "channel": c.wire(), "enabled": values.enabled, "sampleRate": eq::RESPONSE_SAMPLE_RATE as i64, "points": points }))
        }
        ("GET", "presets") => {
            let all = m.current().presets.clone();
            let Some(ch) = query(parts, "channel") else { return Ok(all) };
            let id = ChannelId::parse_api(&ch)
                .filter(|c| c.has_eq())
                .ok_or_else(|| ApiError::bad_request(format!("Unknown channel '{ch}': must be game, chat, media, aux or mic.")))?;
            let cat = id.category().wire();
            let list: Vec<Value> = all
                .as_array()
                .map(|a| {
                    a.iter().filter(|p| p["category"] == cat && (p["channel"].is_null() || p["channel"] == id.wire())).cloned().collect()
                })
                .unwrap_or_default();
            Ok(Value::Array(list))
        }
        ("GET", "presets/{id}") => find_preset(m, &p[0]),
        ("POST", "presets") => create_preset(m, body),
        ("PATCH", "presets/{id}") => update_preset(m, &p[0], body),
        ("DELETE", "presets/{id}") => {
            m.delete_preset(&p[0])?;
            Ok(m.publish().presets.clone())
        }
        ("GET", "device-names") => {
            m.check_helper();
            Ok(m.publish().device_names.clone())
        }
        ("PATCH", "device-names") => {
            let v = body.required()?;
            let o = Obj::new(&v, "", &["reapplyOnStart"])?;
            if let Some(r) = o.bool("reapplyOnStart")? {
                m.set_reapply(r);
            }
            Ok(m.publish().device_names.clone())
        }
        ("POST", "channels/{c}/rename-device") => {
            let v = body.required()?;
            let req = RenameReq::read(&v)?;
            let c = channel_param(&p[0])?;
            rename(m, c, req)
        }
        ("POST", "master/streaming/rename-device") => {
            let v = body.required()?;
            let req = RenameReq::read(&v)?;
            rename(m, ChannelId::Stream, req)
        }
        _ => Err(ApiError::new(405, "method_not_allowed", "The HTTP method is not supported on this path.")),
    }
}

fn version_json(app: &App, m: &Mixer) -> Value {
    let h = &m.helper;
    let eq_ranges = json!({
        "channelIds": ChannelId::EQ.map(|c| c.wire()), "bandCount": eq::BAND_COUNT,
        "frequencyMin": eq::FREQUENCY_MIN, "frequencyMax": eq::FREQUENCY_MAX, "gainMin": eq::GAIN_MIN, "gainMax": eq::GAIN_MAX,
        "qMin": eq::Q_MIN, "qMax": eq::Q_MAX, "toneMin": eq::TONE_MIN, "toneMax": eq::TONE_MAX,
        "bassFrequency": eq::BASS_FREQUENCY, "trebleFrequency": eq::TREBLE_FREQUENCY, "voiceClarityFrequency": eq::VOICE_CLARITY_FREQUENCY,
        "limiterCeilingDb": legato_core::num::round(20.0 * 1f64.log10(), 2), "presetNameMaxLength": eq::PRESET_NAME_MAX,
        "responsePointsMax": eq::RESPONSE_POINTS_MAX,
    });
    let mut mp = serde_json::Map::new();
    for (k, r) in mic::LIMITS {
        mp.insert(k.into(), json!({ "min": r.min, "max": r.max }));
    }
    json!({
        "api": API_VERSION,
        "app": env!("CARGO_PKG_VERSION"),
        "capabilities": {
            "channels": true, "channelRename": true, "chatMix": true, "deviceSelection": true, "appRouting": true, "meters": true,
            "settingsBackup": true, "eq": true, "presets": true, "micProcessing": true, "deviceRename": h.available, "appIcons": false,
            "micEq": true, "effectChains": true,
        },
        "limits": {
            "volumeMin": 0, "volumeMax": 100, "nameMaxLength": names::NAME_MAX, "chatMixMin": -1, "chatMixMax": 1,
            "meterRateHz": METER_RATE_HZ, "meterFloorDb": legato_core::num::METER_FLOOR_DB,
            "channelIds": ChannelId::API.map(|c| c.wire()), "routableChannelIds": ChannelId::APP.map(|c| c.wire()),
            "mixIds": ["monitoring", "streaming"], "eq": eq_ranges, "micProcessing": mp,
        },
        "deviceRenameError": if h.available { None } else { Some(h.error.clone().unwrap_or_else(|| "The rename helper has not been checked yet.".into())) },
        "routingSimulated": app.opts.routing_simulated() || m.routing_simulated(),
    })
}

fn settings_json(m: &Mixer) -> Value {
    json!({ "path": m.settings_path.to_string_lossy(), "document": m.settings.to_json() })
}

fn find_session(m: &mut Mixer, pid: u32) -> ApiResult<Value> {
    m.refresh_sessions();
    m.publish();
    m.find_app(pid).map(Mixer::app_json).ok_or_else(|| ApiError::not_found(format!("No audio session for process {pid}.")))
}

fn find_preset(m: &mut Mixer, id: &str) -> ApiResult<Value> {
    m.current()
        .presets
        .as_array()
        .and_then(|a| a.iter().find(|p| p["id"] == id).cloned())
        .ok_or_else(|| ApiError::not_found(format!("Unknown preset '{id}'.")))
}

fn eq_channel(id: &str) -> ApiResult<ChannelId> {
    let c = channel_param(id)?;
    if !c.has_eq() {
        return Err(ApiError::not_found(format!("Channel '{id}' has no EQ.")));
    }
    Ok(c)
}

fn patch_channel(m: &mut Mixer, id: &str, body: &Body_) -> ApiResult<Value> {
    let v = body.required()?;
    let o = Obj::new(&v, "", &["name", "main", "monitoring", "streaming"])?;
    let name = o.str("name")?;
    let main = fader_upd(&o, "main")?;
    let mon = fader_upd(&o, "monitoring")?;
    let st = fader_upd(&o, "streaming")?;
    let c = channel_param(id)?;
    let mut val = Validator::default();
    val.name("name", name, names::NAME_MAX);
    val.range("main.volume", main.and_then(|f| f.volume), 0.0, 100.0);
    val.range("monitoring.volume", mon.and_then(|f| f.volume), 0.0, 100.0);
    val.range("streaming.volume", st.and_then(|f| f.volume), 0.0, 100.0);
    if main.is_some() && c != ChannelId::Mic {
        val.add("main", "Only the mic channel has a main fader.");
    }
    val.check()?;
    let s = &mut m.settings;
    if let Some(n) = name {
        set_name(s, c, n);
    }
    if c == ChannelId::Mic {
        apply_fader(&mut s.mic.main, main);
        apply_fader(&mut s.mic.monitor, mon);
        apply_fader(&mut s.mic.stream, st);
    } else {
        let f = s.channel_mut(c);
        apply_fader(&mut f.monitor, mon);
        apply_fader(&mut f.stream, st);
    }
    m.after_change();
    Ok(m.publish().channels[c.index()].clone())
}

fn patch_master(m: &mut Mixer, body: &Body_) -> ApiResult<Value> {
    let v = body.required()?;
    let o = Obj::new(&v, "", &["monitoring", "streaming"])?;
    let keys = ["name", "volume", "muted"];
    let read = |k: &str| -> ApiResult<Option<(Option<String>, FaderUpd)>> {
        Ok(match o.obj(k, &keys)? {
            None => None,
            Some(x) => Some((x.str("name")?.map(str::to_string), FaderUpd { volume: x.f64("volume")?, muted: x.bool("muted")? })),
        })
    };
    let mon = read("monitoring")?;
    let st = read("streaming")?;
    let mut val = Validator::default();
    if mon.as_ref().is_some_and(|(n, _)| n.is_some()) {
        val.add("monitoring.name", "The monitoring mix cannot be renamed.");
    }
    val.range("monitoring.volume", mon.as_ref().and_then(|(_, f)| f.volume), 0.0, 100.0);
    val.range("streaming.volume", st.as_ref().and_then(|(_, f)| f.volume), 0.0, 100.0);
    val.name("streaming.name", st.as_ref().and_then(|(n, _)| n.as_deref()), names::NAME_MAX);
    val.check()?;
    let s = &mut m.settings;
    apply_fader(&mut s.master.monitor, mon.as_ref().map(|(_, f)| *f));
    apply_fader(&mut s.master.stream, st.as_ref().map(|(_, f)| *f));
    if let Some(n) = st.as_ref().and_then(|(n, _)| n.as_deref()) {
        set_name(s, ChannelId::Stream, n);
    }
    m.after_change();
    Ok(m.publish().master.clone())
}

fn put_chatmix(m: &mut Mixer, body: &Body_) -> ApiResult<Value> {
    let v = body.required()?;
    let o = Obj::new(&v, "", &["balance", "left", "right"])?;
    let balance = o.f64("balance")?;
    let left = o.enumeration("left", ChannelId::parse_api)?;
    let right = o.enumeration("right", ChannelId::parse_api)?;
    let mut val = Validator::default();
    val.range("balance", balance, -1.0, 1.0);
    if balance.is_none() && left.is_none() && right.is_none() {
        val.add("balance", "Send balance, left or right.");
    }
    for (f, id) in [("left", left), ("right", right)] {
        if id == Some(ChannelId::Mic) {
            val.add(f, "Must be game, chat, media or aux.");
        }
    }
    val.check()?;
    let s = &mut m.settings;
    let l = left.unwrap_or(s.chat_mix_left);
    let r = right.unwrap_or(s.chat_mix_right);
    if l == r {
        val.add(if right.is_some() { "right" } else { "left" }, "Left and right must be different channels.");
    }
    val.check()?;
    s.chat_mix_left = l;
    s.chat_mix_right = r;
    if let Some(b) = balance {
        s.chat_mix = if b.is_finite() { b.clamp(-1.0, 1.0) } else { 0.0 };
    }
    m.after_change();
    Ok(m.publish().chat_mix.clone())
}

fn patch_mic_processing(m: &mut Mixer, body: &Body_) -> ApiResult<Value> {
    let v = body.required()?;
    let o = Obj::new(&v, "", &["enabled", "inputGain", "highPass", "noiseSuppression", "gate", "compressor", "limiter"])?;
    let enabled = o.bool("enabled")?;
    let ig = o.obj("inputGain", &["enabled", "gainDb"])?;
    let hp = o.obj("highPass", &["enabled", "frequencyHz"])?;
    let ns = o.obj("noiseSuppression", &["enabled", "strength"])?;
    let gate = o.obj("gate", &["enabled", "thresholdDb", "hysteresisDb", "attackMs", "holdMs", "releaseMs", "rangeDb"])?;
    let comp =
        o.obj("compressor", &["enabled", "mode", "amount", "thresholdDb", "ratio", "attackMs", "releaseMs", "kneeDb", "makeupDb"])?;
    let lim = o.obj("limiter", &["enabled", "ceilingDb", "releaseMs"])?;
    // Read every value first (a wrong type is bad_request), then validate the ranges.
    type F = Option<f64>;
    let f = |x: &Option<Obj>, k: &str| -> ApiResult<F> { x.as_ref().map(|o| o.f64(k)).transpose().map(Option::flatten) };
    let b = |x: &Option<Obj>, k: &str| -> ApiResult<Option<bool>> { x.as_ref().map(|o| o.bool(k)).transpose().map(Option::flatten) };
    let mode = comp.as_ref().map(|c| c.enumeration("mode", CompressorMode::parse_api)).transpose()?.flatten();
    let vals: Vec<(&str, F, mic::Range)> = vec![
        ("inputGain.gainDb", f(&ig, "gainDb")?, mic::INPUT_GAIN_DB),
        ("highPass.frequencyHz", f(&hp, "frequencyHz")?, mic::HIGH_PASS_HZ),
        ("noiseSuppression.strength", f(&ns, "strength")?, mic::STRENGTH),
        ("gate.thresholdDb", f(&gate, "thresholdDb")?, mic::GATE_THRESHOLD_DB),
        ("gate.hysteresisDb", f(&gate, "hysteresisDb")?, mic::GATE_HYSTERESIS_DB),
        ("gate.attackMs", f(&gate, "attackMs")?, mic::GATE_ATTACK_MS),
        ("gate.holdMs", f(&gate, "holdMs")?, mic::GATE_HOLD_MS),
        ("gate.releaseMs", f(&gate, "releaseMs")?, mic::GATE_RELEASE_MS),
        ("gate.rangeDb", f(&gate, "rangeDb")?, mic::GATE_RANGE_DB),
        ("compressor.amount", f(&comp, "amount")?, mic::COMP_AMOUNT),
        ("compressor.thresholdDb", f(&comp, "thresholdDb")?, mic::COMP_THRESHOLD_DB),
        ("compressor.ratio", f(&comp, "ratio")?, mic::COMP_RATIO),
        ("compressor.attackMs", f(&comp, "attackMs")?, mic::COMP_ATTACK_MS),
        ("compressor.releaseMs", f(&comp, "releaseMs")?, mic::COMP_RELEASE_MS),
        ("compressor.kneeDb", f(&comp, "kneeDb")?, mic::COMP_KNEE_DB),
        ("compressor.makeupDb", f(&comp, "makeupDb")?, mic::COMP_MAKEUP_DB),
        ("limiter.ceilingDb", f(&lim, "ceilingDb")?, mic::LIMITER_CEILING_DB),
        ("limiter.releaseMs", f(&lim, "releaseMs")?, mic::LIMITER_RELEASE_MS),
    ];
    let switches =
        [b(&ig, "enabled")?, b(&hp, "enabled")?, b(&ns, "enabled")?, b(&gate, "enabled")?, b(&comp, "enabled")?, b(&lim, "enabled")?];
    let mut val = Validator::default();
    for (field, x, r) in &vals {
        val.range(field, *x, r.min, r.max);
    }
    if enabled.is_none() && ig.is_none() && hp.is_none() && ns.is_none() && gate.is_none() && comp.is_none() && lim.is_none() {
        val.add("enabled", "Send enabled or at least one stage.");
    }
    val.check()?;
    // Effect chains: every stage the request changes must exist in the mic chain (API.md "Legacy endpoints on chains").
    let chain = m.settings.chain(ChannelId::Mic);
    for (obj, ty, name) in [
        (&ig, EffectType::Gain, "gain"),
        (&hp, EffectType::HighPass, "highPass"),
        (&ns, EffectType::Denoiser, "denoiser"),
        (&gate, EffectType::Gate, "gate"),
        (&comp, EffectType::Compressor, "compressor"),
        (&lim, EffectType::Limiter, "limiter"),
    ] {
        if obj.is_some() && chain.first(ty).is_none() {
            return Err(ApiError::new(409, "stage_missing", format!("The mic chain has no {name} stage; add one or use the chain API.")));
        }
    }
    let get = |name: &str| vals.iter().find(|(f, _, _)| *f == name).and_then(|(_, x, _)| *x);
    m.update_mic_processing(|p| {
        if let Some(e) = enabled {
            p.enabled = e;
        }
        let set = |t: &mut f64, name: &str| {
            if let Some(x) = get(name) {
                *t = x;
            }
        };
        let sw = |t: &mut bool, x: Option<bool>| {
            if let Some(x) = x {
                *t = x;
            }
        };
        sw(&mut p.input_gain.enabled, switches[0]);
        set(&mut p.input_gain.gain_db, "inputGain.gainDb");
        sw(&mut p.high_pass.enabled, switches[1]);
        set(&mut p.high_pass.frequency_hz, "highPass.frequencyHz");
        sw(&mut p.noise_suppression.enabled, switches[2]);
        set(&mut p.noise_suppression.strength, "noiseSuppression.strength");
        sw(&mut p.gate.enabled, switches[3]);
        set(&mut p.gate.threshold_db, "gate.thresholdDb");
        set(&mut p.gate.hysteresis_db, "gate.hysteresisDb");
        set(&mut p.gate.attack_ms, "gate.attackMs");
        set(&mut p.gate.hold_ms, "gate.holdMs");
        set(&mut p.gate.release_ms, "gate.releaseMs");
        set(&mut p.gate.range_db, "gate.rangeDb");
        sw(&mut p.compressor.enabled, switches[4]);
        if let Some(md) = mode {
            p.compressor.mode = md;
        }
        set(&mut p.compressor.amount, "compressor.amount");
        set(&mut p.compressor.threshold_db, "compressor.thresholdDb");
        set(&mut p.compressor.ratio, "compressor.ratio");
        set(&mut p.compressor.attack_ms, "compressor.attackMs");
        set(&mut p.compressor.release_ms, "compressor.releaseMs");
        set(&mut p.compressor.knee_db, "compressor.kneeDb");
        set(&mut p.compressor.makeup_db, "compressor.makeupDb");
        sw(&mut p.limiter.enabled, switches[5]);
        set(&mut p.limiter.ceiling_db, "limiter.ceilingDb");
        set(&mut p.limiter.release_ms, "limiter.releaseMs");
    });
    Ok(m.publish().mic_processing.clone())
}

// ---------- effect chains ----------

/// One stage of a PUT body, read and validated.
struct StageIn {
    id: Option<String>,
    ty: Option<EffectType>,
    enabled: Option<bool>,
    edit: cchain::StageEdit,
}

fn add_errors(val: &mut Validator, errs: cchain::Errors) {
    for (f, msg) in errs {
        val.add(&f, msg);
    }
}

/// Applies a stage edit: the preset first (values and link), then the other params on top.
fn apply_stage_edit(m: &Mixer, c: ChannelId, s: &mut Stage, edit: &cchain::StageEdit) -> ApiResult<()> {
    if let (Some(link), Some(e)) = (&edit.preset, s.eq.as_mut()) {
        match link {
            Some(id) => {
                let values = m.preset_for_stage(c, id)?;
                e.set_values(&values);
                e.preset_id = Some(id.clone());
            }
            None => e.preset_id = None,
        }
    }
    s.apply_edit(edit);
    Ok(())
}

/// PUT /channels/{c}/chain: the whole stage list, atomically (API.md "Changing the structure: PUT").
fn put_chain(m: &mut Mixer, cid: &str, body: &Body_) -> ApiResult<Value> {
    let v = body.required()?;
    let o = Obj::new(&v, "", &["enabled", "stages"])?;
    let enabled = o.bool("enabled")?;
    let list = o.array("stages")?;
    // Shape first (bad_request): every stage an object with known properties of the right JSON types.
    let mut raw = Vec::new();
    for (i, s) in list.into_iter().flatten().enumerate() {
        let so = Obj::new(s, &format!("stages[{i}]"), &["id", "type", "enabled", "params"])?;
        raw.push((so.str("id")?.map(str::to_string), so.str("type")?.map(str::to_string), so.bool("enabled")?, so.raw("params").cloned()));
    }
    let c = channel_param(cid)?;
    let current = m.settings.chain(c).clone();
    let mut val = Validator::default();
    let Some(_) = list else {
        val.add("stages", "Required.");
        return Err(val.into_error());
    };
    if raw.len() > cchain::max_stages() {
        val.add("stages", format!("At most {} stages.", cchain::max_stages()));
    }
    let mut stages: Vec<StageIn> = Vec::new();
    for (i, (id, ty, en, params)) in raw.into_iter().enumerate() {
        let p = format!("stages[{i}]");
        let ty = match ty.as_deref() {
            None => {
                val.add(&format!("{p}.type"), "Required.");
                None
            }
            Some(t) => match EffectType::parse_api(t) {
                Some(t) => Some(t),
                None => {
                    val.add(&format!("{p}.type"), format!("Unknown effect type '{t}' (see GET /api/v1/effects)."));
                    None
                }
            },
        };
        if en.is_none() {
            val.add(&format!("{p}.enabled"), "Required.");
        }
        if let Some(id) = &id {
            match current.stage(id) {
                None => val.add(&format!("{p}.id"), "No stage with this id in the chain; leave id out for a new stage."),
                Some(old) if ty.is_some_and(|t| t != old.ty) => {
                    val.add(&format!("{p}.type"), format!("Stage '{id}' is a {}; a stage's type cannot change.", old.ty.wire()))
                }
                Some(_) => {}
            }
            if stages.iter().any(|s| s.id.as_deref() == Some(id.as_str())) {
                val.add(&format!("{p}.id"), "Each stage id may appear only once.");
            }
        }
        let mut errs = cchain::Errors::new();
        let edit = match (ty, params.filter(|x| !x.is_null())) {
            (Some(t), Some(pv)) => cchain::parse_edit(t, &pv, &format!("{p}.params"), &mut errs),
            _ => cchain::StageEdit::default(),
        };
        add_errors(&mut val, errs);
        stages.push(StageIn { id, ty, enabled: en, edit });
    }
    val.check()?;
    for (i, s) in stages.iter().enumerate() {
        let ty = s.ty.expect("validated");
        let def = ty.def();
        if !def.allowed_on(c) {
            return Err(ApiError::new(409, "stage_not_allowed", format!("stages[{i}]: {} is not allowed on {}.", ty.wire(), c.wire())));
        }
        if def.singleton && stages[..i].iter().any(|o| o.ty == Some(ty)) {
            return Err(ApiError::new(409, "stage_not_allowed", format!("stages[{i}]: a chain holds at most one {}.", ty.wire())));
        }
    }
    let mut next = Chain { enabled: enabled.unwrap_or(current.enabled), stages: Vec::new() };
    for s in &stages {
        let ty = s.ty.expect("validated");
        let mut st = match &s.id {
            Some(id) => current.stage(id).cloned().expect("validated"),
            None => {
                // A new id, unique among the old and the new stages.
                let mut probe = current.clone();
                probe.stages.extend(next.stages.iter().cloned());
                Stage::new(probe.new_id(c, ty), ty)
            }
        };
        st.enabled = s.enabled.expect("validated");
        apply_stage_edit(m, c, &mut st, &s.edit)?;
        next.stages.push(st);
    }
    m.set_chain(c, next);
    Ok(m.publish().chains[c.index()].clone())
}

/// PATCH /channels/{c}/chain/stages/{s}: one stage's switch and/or some params.
fn patch_stage(m: &mut Mixer, cid: &str, sid: &str, body: &Body_) -> ApiResult<Value> {
    let v = body.required()?;
    let o = Obj::new(&v, "", &["enabled", "params"])?;
    let enabled = o.bool("enabled")?;
    let params = o.raw("params").filter(|x| !x.is_null()).cloned();
    let c = channel_param(cid)?;
    let Some(stage) = m.settings.chain(c).stage(sid).cloned() else {
        return Err(ApiError::not_found(format!("No stage '{sid}' in the {} chain.", c.wire())));
    };
    let mut val = Validator::default();
    if enabled.is_none() && params.is_none() {
        val.add("enabled", "Send enabled, params or both.");
    }
    let mut errs = cchain::Errors::new();
    let edit = params.map(|p| cchain::parse_edit(stage.ty, &p, "params", &mut errs)).unwrap_or_default();
    add_errors(&mut val, errs);
    val.check()?;
    let mut st = stage;
    if let Some(e) = enabled {
        st.enabled = e;
    }
    apply_stage_edit(m, c, &mut st, &edit)?;
    let mut next = m.settings.chain(c).clone();
    if let Some(slot) = next.stage_mut(sid) {
        *slot = st;
    }
    m.set_chain(c, next);
    Ok(m.publish().chains[c.index()].clone())
}

// ---------- EQ ----------

struct BandUpd {
    index: Option<i64>,
    enabled: Option<bool>,
    ty: Option<FilterType>,
    frequency: Option<f64>,
    gain: Option<f64>,
    q: Option<f64>,
}

#[derive(Default)]
struct EqUpdate {
    enabled: Option<bool>,
    preamp: Option<f64>,
    bass: Option<f64>,
    treble: Option<f64>,
    voice: Option<f64>,
    limiter: Option<bool>,
    /// None entries were JSON null.
    bands: Option<Vec<Option<BandUpd>>>,
}

impl EqUpdate {
    fn read(v: &Value, path: &str) -> ApiResult<EqUpdate> {
        let o = Obj::new(v, path, &["enabled", "preamp", "bassBoost", "trebleBoost", "voiceClarity", "limiter", "bands"])?;
        let mut u = EqUpdate {
            enabled: o.bool("enabled")?,
            preamp: o.f64("preamp")?,
            bass: o.f64("bassBoost")?,
            treble: o.f64("trebleBoost")?,
            voice: o.f64("voiceClarity")?,
            limiter: o.bool("limiter")?,
            bands: None,
        };
        if let Some(arr) = o.array("bands")? {
            let mut bands = Vec::new();
            for (i, b) in arr.iter().enumerate() {
                if b.is_null() {
                    bands.push(None);
                    continue;
                }
                let bp = if path.is_empty() { format!("bands[{i}]") } else { format!("{path}.bands[{i}]") };
                let bo = Obj::new(b, &bp, &["index", "enabled", "type", "frequency", "gain", "q"])?;
                bands.push(Some(BandUpd {
                    index: bo.int("index")?,
                    enabled: bo.bool("enabled")?,
                    ty: bo.enumeration("type", FilterType::parse_api)?,
                    frequency: bo.f64("frequency")?,
                    gain: bo.f64("gain")?,
                    q: bo.f64("q")?,
                }));
            }
            u.bands = Some(bands);
        }
        Ok(u)
    }

    fn validate(&self, v: &mut Validator, prefix: &str, category: Category) {
        if category == Category::Mic && self.limiter == Some(true) {
            v.add(&format!("{prefix}limiter"), "The mic EQ has no limiter: the mic chain ends in its own (micProcessing.limiter).");
        }
        v.range(&format!("{prefix}preamp"), self.preamp, eq::TONE_MIN, eq::TONE_MAX);
        v.range(&format!("{prefix}bassBoost"), self.bass, eq::TONE_MIN, eq::TONE_MAX);
        v.range(&format!("{prefix}trebleBoost"), self.treble, eq::TONE_MIN, eq::TONE_MAX);
        v.range(&format!("{prefix}voiceClarity"), self.voice, eq::TONE_MIN, eq::TONE_MAX);
        let Some(bands) = &self.bands else { return };
        let mut seen = Vec::new();
        for (i, b) in bands.iter().enumerate() {
            let p = format!("{prefix}bands[{i}]");
            let Some(b) = b else {
                v.add(&p, "Must be an object.");
                continue;
            };
            match b.index {
                None => v.add(&format!("{p}.index"), "Required."),
                Some(idx) if !(0..eq::BAND_COUNT as i64).contains(&idx) => {
                    v.add(&format!("{p}.index"), format!("Must be between 0 and {}.", eq::BAND_COUNT - 1))
                }
                Some(idx) if seen.contains(&idx) => v.add(&format!("{p}.index"), "Each band index may appear only once."),
                Some(idx) => seen.push(idx),
            }
            v.range(&format!("{p}.frequency"), b.frequency, eq::FREQUENCY_MIN, eq::FREQUENCY_MAX);
            v.range(&format!("{p}.gain"), b.gain, eq::GAIN_MIN, eq::GAIN_MAX);
            v.range(&format!("{p}.q"), b.q, eq::Q_MIN, eq::Q_MAX);
        }
    }

    fn apply(&self, v: &mut EqValues) {
        if let Some(x) = self.enabled {
            v.enabled = x;
        }
        if let Some(x) = self.preamp {
            v.preamp = x;
        }
        if let Some(x) = self.bass {
            v.bass_boost = x;
        }
        if let Some(x) = self.treble {
            v.treble_boost = x;
        }
        if let Some(x) = self.voice {
            v.voice_clarity = x;
        }
        if let Some(x) = self.limiter {
            v.limiter = x;
        }
        for b in self.bands.iter().flatten().flatten() {
            let Some(band) = b.index.and_then(|i| v.bands.get_mut(i as usize)) else { continue };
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
    }
}

fn create_preset(m: &mut Mixer, body: &Body_) -> ApiResult<Value> {
    let v = body.required()?;
    let o = Obj::new(&v, "", &["name", "channel", "eq", "fromChannel"])?;
    let name = o.str("name")?;
    let channel = o.enumeration("channel", ChannelId::parse_api)?;
    let from = o.enumeration("fromChannel", ChannelId::parse_api)?;
    let upd = o.raw("eq").filter(|x| !x.is_null()).map(|x| EqUpdate::read(x, "eq")).transpose()?;
    let mut val = Validator::default();
    if name.is_none_or(|n| n.trim().is_empty()) {
        val.add("name", "Required.");
    }
    val.name("name", name, eq::PRESET_NAME_MAX);
    if upd.is_some() && from.is_some() {
        val.add("fromChannel", "Give eq or fromChannel, not both.");
    }
    if let (Some(h), Some(f)) = (channel, from) {
        if h.category() != f.category() {
            val.add("channel", "channel and fromChannel must both be mic, or both app channels (mic and channel presets are separate).");
        }
    }
    let category = channel.or(from).map(|c| c.category()).unwrap_or(Category::Channel);
    if let Some(u) = &upd {
        u.validate(&mut val, "eq.", category);
    }
    val.check()?;
    let values = if from.is_none() {
        let mut values = EqValues::flat(category);
        if let Some(u) = &upd {
            u.apply(&mut values);
        }
        Some(values)
    } else {
        None
    };
    let p = m.create_preset(name.unwrap_or(""), channel, values, from)?;
    m.publish();
    find_preset(m, &p.id)
}

fn update_preset(m: &mut Mixer, id: &str, body: &Body_) -> ApiResult<Value> {
    let v = body.required()?;
    let o = Obj::new(&v, "", &["name", "channel", "clearChannel", "eq"])?;
    let name = o.str("name")?;
    let channel = o.enumeration("channel", ChannelId::parse_api)?;
    let clear = o.bool("clearChannel")?;
    let upd = o.raw("eq").filter(|x| !x.is_null()).map(|x| EqUpdate::read(x, "eq")).transpose()?;
    let mut val = Validator::default();
    if name.is_some_and(|n| n.trim().is_empty()) {
        val.add("name", "Must not be empty.");
    }
    val.name("name", name, eq::PRESET_NAME_MAX);
    if channel.is_some() && clear == Some(true) {
        val.add("clearChannel", "Give channel or clearChannel, not both.");
    }
    let preset = m.presets.find(id).cloned().ok_or_else(|| ApiError::not_found(format!("Unknown preset '{id}'.")))?;
    let category = preset.category();
    if let Some(nc) = channel {
        if nc.category() != category {
            val.add(
                "channel",
                if category == Category::Mic {
                    "A mic preset's channel is always mic."
                } else {
                    "A channel preset cannot become a mic preset; create a mic preset instead."
                },
            );
        }
    }
    if clear == Some(true) && category == Category::Mic {
        val.add("clearChannel", "A mic preset's channel is always mic.");
    }
    if let Some(u) = &upd {
        u.validate(&mut val, "eq.", category);
    }
    val.check()?;
    let values = upd.as_ref().map(|u| {
        let mut values = preset.values.clone();
        u.apply(&mut values);
        values
    });
    let set_channel = channel.is_some() || clear == Some(true);
    m.update_preset(id, name, set_channel, channel, values)?;
    m.publish();
    find_preset(m, id)
}

// ---------- Sonar import ----------

fn import_sonar(app: &App, body: &Body_) -> ApiResult<Reply> {
    let v = body.optional()?;
    let include_builtin = match &v {
        None => false,
        Some(v) => Obj::new(v, "", &["includeBuiltIn"])?.bool("includeBuiltIn")?.unwrap_or(false),
    };
    let db = app.lock().sonar_db.clone();
    // Read the database outside the lock (file copy and SQLite).
    let rows = crate::sonar_db::read_configs(&db)?;
    let mut m = app.lock();
    let mut imported = Vec::new();
    let mut skipped = Vec::new();
    let mut builtin_skipped = 0;
    for row in rows {
        if row.is_preset && !include_builtin {
            builtin_skipped += 1;
            continue;
        }
        let Some(channel) = legato_core::sonar::channel_for_role(row.role) else {
            skipped.push(json!({ "name": row.name, "role": row.role, "reason": format!("Unknown Sonar role {}.", row.role) }));
            continue;
        };
        let mapped = match legato_core::sonar::map(&row.data, channel.category()) {
            Ok(x) => x,
            Err(e) => {
                skipped.push(json!({ "name": row.name, "role": row.role, "reason": format!("Invalid config JSON: {e}") }));
                continue;
            }
        };
        let existing = m
            .presets
            .stored
            .iter()
            .find(|p| p.source == presets::Source::Sonar && p.source_id.as_deref() == Some(&row.id))
            .map(|p| p.id.clone());
        if existing.is_none() && m.presets.stored.len() >= eq::MAX_USER_PRESETS {
            skipped
                .push(json!({ "name": row.name, "role": row.role, "reason": format!("Preset limit ({}) reached.", eq::MAX_USER_PRESETS) }));
            continue;
        }
        let preset = presets::Preset {
            id: existing.clone().unwrap_or_else(presets::new_id),
            name: legato_core::sonar::preset_name(channel, &row.name),
            channel: Some(channel),
            source: presets::Source::Sonar,
            source_id: Some(row.id.clone()),
            values: mapped.values,
        };
        imported.push(json!({ "preset": preset.to_api(), "replaced": existing.is_some(), "ignoredFields": mapped.ignored_fields, "warnings": mapped.warnings }));
        m.presets.upsert(preset);
    }
    if !imported.is_empty() {
        m.save_presets()?;
        m.after_change();
    }
    m.publish();
    let report = json!({ "source": db.to_string_lossy(), "imported": imported, "skipped": skipped, "builtInSkipped": builtin_skipped });
    Ok(Reply(report, m.version()))
}

// ---------- device rename ----------

struct RenameReq {
    name: Option<String>,
    restore: bool,
}

impl RenameReq {
    fn read(v: &Value) -> ApiResult<RenameReq> {
        let o = Obj::new(v, "", &["name", "restore"])?;
        Ok(RenameReq { name: o.str("name")?.map(str::to_string), restore: o.bool("restore")? == Some(true) })
    }
}

fn helper_problem(e: HelperError) -> ApiError {
    match e {
        HelperError::Unavailable(m) => ApiError::new(503, "helper_unavailable", m),
        HelperError::Rejected { code, message } => match code.as_str() {
            "rate_limited" => ApiError::new(429, "rate_limited", message),
            "invalid_name" => ApiError::field("name", message),
            "failed" => ApiError::new(502, "helper_failed", message),
            _ => ApiError::conflict(message),
        },
    }
}

fn rename(m: &mut Mixer, c: ChannelId, req: RenameReq) -> ApiResult<Value> {
    let mut val = Validator::default();
    if req.restore && req.name.is_some() {
        val.add("name", "Omit name when restore is true.");
    }
    if !req.restore {
        if let Some(n) = &req.name {
            match names::normalize_device_name(Some(n)) {
                Err(why) => val.add("name", why),
                Ok(t) if names::is_driver_label(&t) => val.add("name", "Driver labels such as \"Line 3\" are reserved; use restore."),
                Ok(_) => {}
            }
        }
    }
    val.check()?;
    let mut target = String::new();
    if !req.restore {
        let raw = req.name.clone().unwrap_or_else(|| m.settings.display_name(c).to_string());
        target = names::normalize_device_name(Some(&raw)).map_err(|e| ApiError::field("name", e))?;
        if names::is_driver_label(&target) {
            return Err(ApiError::field("name", "Driver labels such as \"Line 3\" are reserved; restore the line instead."));
        }
    }
    let ends = m.map.get(c).cloned().filter(|e| e.render.is_some() || e.capture.is_some());
    let Some(ends) = ends else { return Err(ApiError::conflict(format!("{} has no virtual cable line to rename.", c.name()))) };
    let mut changes = Vec::new();
    let mut failure = None;
    for ep in [&ends.render, &ends.capture].into_iter().flatten() {
        let r = if req.restore { m.platform.helper.restore(&ep.id) } else { m.platform.helper.rename(&ep.id, &target) };
        match r {
            Ok(list) => {
                for ch in list {
                    let dir = if ep.flow == legato_core::devices::Flow::Render { "render" } else { "capture" };
                    changes.push(json!({ "id": ch.endpoint_id, "direction": dir, "previousName": ch.previous_name, "name": ch.name }));
                }
            }
            Err(HelperError::Rejected { code, .. }) if req.restore && code == "not_renamed" => {}
            Err(e) => {
                failure = Some(helper_problem(e));
                break;
            }
        }
    }
    if failure.is_none() {
        m.settings.set_windows_device_name(ends.line, if req.restore { None } else { Some(target.clone()) });
        m.after_change();
    }
    if !changes.is_empty() {
        m.refresh_devices();
    }
    if let Some(e) = failure {
        m.publish();
        return Err(e);
    }
    let name = if req.restore {
        changes.first().and_then(|c| c["name"].as_str().map(str::to_string)).unwrap_or_else(|| format!("Line {}", ends.line))
    } else {
        target
    };
    let names = m.publish().device_names.clone();
    let tgt = if c == ChannelId::Stream { "streaming" } else { c.wire() };
    Ok(json!({ "line": ends.line, "target": tgt, "name": name, "endpoints": changes, "deviceNames": names }))
}

/// WebSocket upgrade, or 400 when the request is not one.
pub async fn ws_upgrade(parts: &mut Parts) -> Result<WebSocketUpgrade, Response> {
    WebSocketUpgrade::from_request_parts(parts, &())
        .await
        .map_err(|_| error_response(&ApiError::bad_request("WebSocket upgrade required."), parts.uri.path()))
}
