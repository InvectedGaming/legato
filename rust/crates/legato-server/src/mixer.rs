//! The mixer state (settings, presets, device map, sessions, rename helper status) and the published v1 state with its
//! version: every change is diffed per section (BEHAVIOUR.md 12) and each changed section becomes one delta event.
//! One lock guards all of it, so a response's `X-State-Version` always matches its own deltas.

use crate::problem::{ApiError, ApiResult};
use legato_core::chain::{self as chain, Chain, EffectType};
use legato_core::devices::{self, ChannelMap, EndpointInfo, Flow};
use legato_core::eq::{self, EqValues};
use legato_core::json::{num, tidy_numbers};
use legato_core::mic::MicProcessing;
use legato_core::model::{Category, ChannelId};
use legato_core::num as n;
use legato_core::presets::{self, Preset, PresetStore, Source};
use legato_core::settings::{self, Fader, Settings};
use legato_platform::{EngineTargets, GainTable, GlitchEvent, HelperError, HelperInfo, Platform, Slot, SlotStatus, StreamState};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::PathBuf;
use std::time::Instant;
use tokio::sync::mpsc;

/// Event queue length per WebSocket client; a full queue on a state event closes the client (1013).
pub const QUEUE_CAPACITY: usize = 512;
/// A client with this many unsent frames gets no meter frames until it catches up.
pub const METER_BACKLOG_LIMIT: usize = 4;
pub const METER_RATE_HZ: u32 = 25;

/// Rename helper reachability from the last ping.
#[derive(Clone, Debug, PartialEq)]
pub struct HelperStatus {
    pub available: bool,
    pub version: Option<String>,
    pub method: Option<String>,
    pub error: Option<String>,
}

/// One app with audio sessions, as listed last.
#[derive(Clone, Debug)]
pub struct App {
    pub pid: u32,
    pub process_name: String,
    pub display_name: String,
    pub active: bool,
    pub channel: Option<ChannelId>,
    pub pinned_id: Option<String>,
    pub pinned_name: Option<String>,
    pub playing_on: Vec<(String, Option<ChannelId>)>,
}

pub struct Subscriber {
    pub id: u64,
    pub wants_meters: bool,
    pub tx: mpsc::Sender<String>,
    pub overflow: std::sync::Arc<std::sync::atomic::AtomicBool>,
}

/// The published state, section by section (API shapes).
#[derive(Clone, Default)]
pub struct Published {
    pub channels: Vec<Value>,
    pub master: Value,
    pub chat_mix: Value,
    pub devices: Value,
    pub sessions: Value,
    pub engine: Value,
    pub eq: Vec<Value>,
    pub presets: Value,
    pub mic_processing: Value,
    pub device_names: Value,
    /// Effect chains of game..mic (`Chain` shape).
    pub chains: Vec<Value>,
}

impl Published {
    pub fn state(&self, version: u64) -> Value {
        json!({
            "version": version, "channels": self.channels, "master": self.master, "chatMix": self.chat_mix,
            "devices": self.devices, "sessions": self.sessions, "engine": self.engine, "eq": self.eq, "presets": self.presets,
            "micProcessing": self.mic_processing, "deviceNames": self.device_names, "chains": self.chains,
        })
    }
}

/// Changes that follow a request: what the caller must do after releasing nothing (the lock is held throughout).
pub struct Mixer {
    pub settings: Settings,
    pub settings_path: PathBuf,
    pub presets: PresetStore,
    pub platform: Platform,
    pub sonar_db: PathBuf,
    all_endpoints: Vec<EndpointInfo>,
    pub map: ChannelMap,
    outputs: Vec<EndpointInfo>,
    inputs: Vec<EndpointInfo>,
    monitor_device: Option<EndpointInfo>,
    mic_device: Option<EndpointInfo>,
    default_out: Option<String>,
    default_in: Option<String>,
    apps: Vec<App>,
    pub helper: HelperStatus,
    // published state
    version: u64,
    sections: HashMap<String, String>,
    published: Option<Published>,
    pub subscribers: Vec<Subscriber>,
    next_sub: u64,
    started: Instant,
    /// Set after every settings change; the saver writes the file 0.5 s after the last one.
    pub dirty: bool,
    pushed_chains: [Option<Chain>; 5],
    /// Platform change counters last acted on (EndpointSource/SessionSource::generation).
    seen_device_gen: u64,
    seen_session_gen: u64,
}

fn fader_json(f: &Fader) -> Value {
    json!({ "volume": num(f.volume), "muted": f.muted, "gainDb": n::gain_to_db(n::fader_gain(f.volume)) })
}

/// "CaptureGame" to "captureGame".
fn camel(s: &str) -> String {
    let mut c = s.chars();
    match c.next() {
        Some(f) => f.to_lowercase().collect::<String>() + c.as_str(),
        None => String::new(),
    }
}

impl Mixer {
    pub fn new(settings: Settings, settings_path: PathBuf, presets: PresetStore, platform: Platform, sonar_db: PathBuf) -> Mixer {
        let mut m = Mixer {
            settings,
            settings_path,
            presets,
            platform,
            sonar_db,
            all_endpoints: Vec::new(),
            map: ChannelMap {
                backend: devices::VAC_BACKEND_NAME.into(),
                problems: vec!["Not enumerated yet.".into()],
                ..Default::default()
            },
            outputs: Vec::new(),
            inputs: Vec::new(),
            monitor_device: None,
            mic_device: None,
            default_out: None,
            default_in: None,
            apps: Vec::new(),
            helper: HelperStatus { available: false, version: None, method: None, error: Some("Not checked yet.".into()) },
            version: 0,
            sections: HashMap::new(),
            published: None,
            subscribers: Vec::new(),
            next_sub: 1,
            started: Instant::now(),
            dirty: false,
            pushed_chains: Default::default(),
            seen_device_gen: 0,
            seen_session_gen: 0,
        };
        m.push_engine();
        m
    }

    pub fn routing_simulated(&self) -> bool {
        self.platform.routing.simulated()
    }

    // ---------- devices ----------

    pub fn refresh_devices(&mut self) {
        self.seen_device_gen = self.platform.endpoints.generation();
        let all = self.platform.endpoints.endpoints();
        let map = devices::map_vac(&all);
        self.outputs = devices::real_devices(&all, Flow::Render, &map);
        self.inputs = devices::real_devices(&all, Flow::Capture, &map);
        self.default_out = self.platform.endpoints.default_endpoint(Flow::Render);
        self.default_in = self.platform.endpoints.default_endpoint(Flow::Capture);
        self.all_endpoints = all;
        self.map = map;
        self.resolve_devices();
        self.platform.engine.poke();
    }

    /// Acts on Windows change notifications: re-reads the endpoints when they changed, and the app sessions when a session
    /// appeared or the endpoints changed while a client is subscribed (sessions are only read while someone listens).
    pub fn apply_platform_changes(&mut self) {
        if self.platform.endpoints.generation() != self.seen_device_gen {
            self.refresh_devices();
            if !self.subscribers.is_empty() {
                self.refresh_sessions();
            }
        }
        if !self.subscribers.is_empty() && self.platform.sessions.generation() != self.seen_session_gen {
            self.refresh_sessions();
        }
    }

    fn real_or_none(&self, id: &Option<String>) -> Option<String> {
        id.clone().filter(|i| !self.map.is_vac(i))
    }

    fn resolve_devices(&mut self) {
        let dout = self.real_or_none(&self.default_out);
        let din = self.real_or_none(&self.default_in);
        let m = &self.settings.master;
        self.monitor_device =
            devices::resolve(&self.outputs, m.output_device_id.as_deref(), m.output_device_name.as_deref(), dout.as_deref()).cloned();
        let mic = &self.settings.mic;
        self.mic_device =
            devices::resolve(&self.inputs, mic.input_device_id.as_deref(), mic.input_device_name.as_deref(), din.as_deref()).cloned();
        self.push_targets();
    }

    /// The endpoints the engine streams should run on: VAC Lines 1-4 capture, the selected mic, the monitoring output, and
    /// the Line 6 (stream) and Line 5 (mic) renders. Inactive endpoints are not wanted.
    fn push_targets(&self) {
        let active = |e: Option<&EndpointInfo>| e.filter(|e| e.active).map(|e| e.id.clone());
        let cap = |c: ChannelId| active(self.map.get(c).and_then(|x| x.capture.as_ref()));
        let ren = |c: ChannelId| active(self.map.get(c).and_then(|x| x.render.as_ref()));
        let t = EngineTargets {
            captures: [
                cap(ChannelId::Game),
                cap(ChannelId::Chat),
                cap(ChannelId::Media),
                cap(ChannelId::Aux),
                self.mic_device.as_ref().map(|d| d.id.clone()),
            ],
            monitor: self.monitor_device.as_ref().map(|d| d.id.clone()),
            stream: ren(ChannelId::Stream),
            mic_out: ren(ChannelId::Mic),
        };
        self.platform.engine.set_targets(&t);
    }

    pub fn set_output_device(&mut self, id: &str) -> ApiResult<()> {
        let d = self
            .outputs
            .iter()
            .find(|e| e.id == id)
            .cloned()
            .ok_or_else(|| ApiError::not_found(format!("Unknown or virtual output device '{id}'.")))?;
        self.settings.master.output_device_id = Some(d.id);
        self.settings.master.output_device_name = Some(d.friendly_name);
        self.resolve_devices();
        self.after_change();
        Ok(())
    }

    pub fn set_input_device(&mut self, id: &str) -> ApiResult<()> {
        let d = self
            .inputs
            .iter()
            .find(|e| e.id == id)
            .cloned()
            .ok_or_else(|| ApiError::not_found(format!("Unknown or virtual input device '{id}'.")))?;
        self.settings.mic.input_device_id = Some(d.id);
        self.settings.mic.input_device_name = Some(d.friendly_name);
        self.resolve_devices();
        self.after_change();
        Ok(())
    }

    // ---------- settings changes ----------

    /// After a settings change: hand the new values to the engine and schedule the save.
    pub fn after_change(&mut self) {
        self.push_engine();
        self.dirty = true;
    }

    fn push_engine(&mut self) {
        let s = &self.settings;
        let (l, r) = n::chatmix(s.chat_mix);
        let mut g = GainTable::default();
        for c in ChannelId::APP {
            let f = s.channel(c);
            let cm = if c == s.chat_mix_left {
                l
            } else if c == s.chat_mix_right {
                r
            } else {
                1.0
            };
            g.monitor[c.index()] = (f.monitor.gain() * cm) as f32;
            g.stream[c.index()] = f.stream.gain() as f32;
        }
        let main = s.mic.main.gain();
        g.monitor[4] = (main * s.mic.monitor.gain()) as f32;
        g.stream[4] = (main * s.mic.stream.gain()) as f32;
        g.master_monitor = s.master.monitor.gain() as f32;
        g.master_stream = s.master.stream.gain() as f32;
        g.mic_out = main as f32;
        self.platform.engine.set_gains(&g);
        for c in chain::CHANNELS {
            let i = c.index();
            let current = self.settings.chain(c);
            if self.pushed_chains[i].as_ref() == Some(current) {
                continue;
            }
            self.platform.engine.set_chain(c, current);
            self.pushed_chains[i] = Some(current.clone());
        }
    }

    pub fn replace_settings(&mut self, s: Settings) {
        self.settings = s;
        self.resolve_devices();
        self.after_change();
        self.platform.engine.poke();
    }

    /// A legacy mic processing change: edits the view and writes it back into the mic chain (the caller has checked that the
    /// stages it changes exist).
    pub fn update_mic_processing(&mut self, edit: impl FnOnce(&mut MicProcessing)) {
        let mut p = self.settings.mic_processing();
        edit(&mut p);
        p.normalize();
        self.settings.chain_mut(ChannelId::Mic).set_legacy_mic(&p);
        self.after_change();
    }

    /// Replaces a channel's chain (already validated) and hands it to the engine.
    pub fn set_chain(&mut self, c: ChannelId, mut new: Chain) {
        new.normalize(c);
        *self.settings.chain_mut(c) = new;
        self.after_change();
    }

    // ---------- sessions and routing ----------

    /// Re-reads the app sessions (slow on Windows).
    pub fn refresh_sessions(&mut self) {
        self.seen_session_gen = self.platform.sessions.generation();
        let sessions = self.platform.sessions.sessions();
        let names = |id: &str| -> String {
            self.all_endpoints
                .iter()
                .find(|e| e.id.eq_ignore_ascii_case(id))
                .map(|e| e.friendly_name.clone())
                .unwrap_or_else(|| id.to_string())
        };
        let apps = sessions
            .into_iter()
            .map(|a| {
                let pinned = self.platform.routing.get(a.pid);
                let channel = self.map.channel_for_render_id(pinned.as_deref());
                let playing_on = a
                    .device_ids
                    .iter()
                    .map(|id| match self.map.channel_for_render_id(Some(id)) {
                        Some(c) => (self.settings.display_name(c).to_string(), Some(c)),
                        None => (names(id), None),
                    })
                    .collect();
                App {
                    pid: a.pid,
                    process_name: a.process_name,
                    display_name: a.display_name,
                    active: a.active,
                    channel,
                    pinned_name: pinned.as_deref().map(names),
                    pinned_id: pinned,
                    playing_on,
                }
            })
            .collect();
        self.apps = apps;
    }

    /// Routes an app to a channel (None = the Windows default).
    pub fn assign_app(&mut self, pid: u32, channel: Option<ChannelId>) -> ApiResult<()> {
        let app = self
            .platform
            .sessions
            .sessions()
            .into_iter()
            .find(|a| a.pid == pid)
            .ok_or_else(|| ApiError::not_found(format!("No audio session for process {pid}.")))?;
        match channel {
            Some(c) => {
                let render = self
                    .map
                    .render_id(c)
                    .ok_or_else(|| ApiError::conflict(format!("No render endpoint mapped for {}.", c.name())))?
                    .to_string();
                self.platform.routing.set(pid, Some(&render)).map_err(|e| ApiError::new(503, "unavailable", e))?;
                if !self.routing_simulated() {
                    self.settings.set_assignment(&app.process_name, c);
                }
            }
            None => {
                self.platform.routing.set(pid, None).map_err(|e| ApiError::new(503, "unavailable", e))?;
                if !self.routing_simulated() {
                    self.settings.remove_assignment(&app.process_name);
                }
            }
        }
        self.after_change();
        Ok(())
    }

    pub fn reset_all_apps(&mut self) -> ApiResult<()> {
        self.platform.routing.clear_all().map_err(|e| ApiError::new(503, "unavailable", e))?;
        if !self.routing_simulated() {
            self.settings.app_assignments.clear();
        }
        self.after_change();
        Ok(())
    }

    // ---------- EQ and presets ----------

    /// A legacy EQ change: edits the view of the first eq stage and writes it back. 409 stage_missing without an eq stage, or
    /// when the change switches on a limiter the channel does not have.
    pub fn update_eq(&mut self, c: ChannelId, edit: impl FnOnce(&mut EqValues)) -> ApiResult<()> {
        let mut e = self.settings.eq(c);
        let had_limiter = e.values.limiter;
        edit(&mut e.values);
        e.values.normalize(c.category());
        self.write_legacy_eq(c, &e, had_limiter)
    }

    fn write_legacy_eq(&mut self, c: ChannelId, e: &settings::ChannelEq, had_limiter: bool) -> ApiResult<()> {
        let chain = self.settings.chain(c);
        if chain.first(EffectType::Eq).is_none() {
            return Err(stage_missing(c, "eq"));
        }
        if c != ChannelId::Mic && e.values.limiter && !had_limiter && chain.first(EffectType::Limiter).is_none() {
            return Err(stage_missing(c, "limiter"));
        }
        self.settings.chain_mut(c).set_legacy_eq(c, e);
        self.after_change();
        Ok(())
    }

    /// Legacy preset apply: the first eq stage takes the preset's values, link and switch; the first limiter stage (app
    /// channels) its limiter flag when there is one.
    pub fn apply_preset(&mut self, c: ChannelId, preset_id: &str) -> ApiResult<()> {
        let p = self.presets.find(preset_id).cloned().ok_or_else(|| ApiError::not_found(format!("Unknown preset '{preset_id}'.")))?;
        check_category(&p, c)?;
        if self.settings.chain(c).first(EffectType::Eq).is_none() {
            return Err(stage_missing(c, "eq"));
        }
        let mut values = p.values.clone();
        if self.settings.chain(c).first(EffectType::Limiter).is_none() {
            values.limiter = false; // no limiter stage: the flag is ignored
        }
        let e = settings::ChannelEq { preset_id: Some(p.id), values };
        self.write_legacy_eq(c, &e, true)
    }

    /// Validates a preset for an eq stage of a channel (404 unknown, 409 other category) and returns its values.
    pub fn preset_for_stage(&self, c: ChannelId, preset_id: &str) -> ApiResult<EqValues> {
        let p = self.presets.find(preset_id).ok_or_else(|| ApiError::not_found(format!("Unknown preset '{preset_id}'.")))?;
        check_category(p, c)?;
        Ok(p.values.clone())
    }

    pub fn create_preset(
        &mut self,
        name: &str,
        channel: Option<ChannelId>,
        values: Option<EqValues>,
        from: Option<ChannelId>,
    ) -> ApiResult<Preset> {
        let name = legato_core::names::check_preset_name(name).map_err(ApiError::bad_request)?;
        let mut channel = channel;
        if let Some(fc) = from {
            if let Some(h) = channel {
                if h.category() != fc.category() {
                    return Err(ApiError::bad_request("channel and fromChannel must both be the mic, or both app channels."));
                }
            }
            if channel.is_none() && fc == ChannelId::Mic {
                channel = Some(ChannelId::Mic);
            }
        }
        let category = channel.map(|c| c.category()).unwrap_or(Category::Channel);
        if self.presets.stored.len() >= eq::MAX_USER_PRESETS {
            return Err(ApiError::conflict(format!("At most {} presets can be stored.", eq::MAX_USER_PRESETS)));
        }
        let mut v = match (values, from) {
            (Some(v), _) => v,
            (None, Some(fc)) => {
                if self.settings.chain(fc).first(EffectType::Eq).is_none() {
                    return Err(stage_missing(fc, "eq"));
                }
                self.settings.eq(fc).values.clone()
            }
            (None, None) => EqValues::flat(category),
        };
        v.normalize(category);
        let preset = Preset { id: presets::new_id(), name, channel, source: Source::User, source_id: None, values: v };
        self.presets.upsert(preset.clone());
        if let Some(src) = from {
            if let Some(e) = self.settings.chain_mut(src).first_mut(EffectType::Eq).and_then(|s| s.eq.as_mut()) {
                e.preset_id = Some(preset.id.clone());
            }
        }
        self.save_presets()?;
        self.after_change();
        Ok(preset)
    }

    pub fn update_preset(
        &mut self,
        id: &str,
        name: Option<&str>,
        set_channel: bool,
        channel: Option<ChannelId>,
        values: Option<EqValues>,
    ) -> ApiResult<()> {
        let name = name.map(legato_core::names::check_preset_name).transpose().map_err(ApiError::bad_request)?;
        let p = self.presets.find(id).ok_or_else(|| ApiError::not_found(format!("Unknown preset '{id}'.")))?;
        if p.built_in() {
            return Err(ApiError::conflict("Built-in presets cannot be changed. Save a copy instead."));
        }
        let category = p.category();
        if set_channel && channel.map(|c| c.category()).unwrap_or(Category::Channel) != category {
            return Err(ApiError::bad_request("A preset's category cannot change."));
        }
        let p = self.presets.find_stored_mut(id).expect("stored preset");
        if let Some(n) = name {
            p.name = n;
        }
        if set_channel {
            p.channel = channel;
        }
        if let Some(mut v) = values {
            v.normalize(category);
            p.values = v;
        }
        self.save_presets()?;
        self.after_change();
        Ok(())
    }

    pub fn delete_preset(&mut self, id: &str) -> ApiResult<()> {
        let p = self.presets.find(id).ok_or_else(|| ApiError::not_found(format!("Unknown preset '{id}'.")))?;
        if p.built_in() {
            return Err(ApiError::conflict("Built-in presets cannot be deleted."));
        }
        self.presets.remove(id);
        for ch in self.settings.chains.iter_mut() {
            ch.unlink_preset(id);
        }
        self.save_presets()?;
        self.after_change();
        Ok(())
    }

    pub fn save_presets(&self) -> ApiResult<()> {
        self.presets.save().map_err(|e| ApiError::conflict(format!("Saving presets failed: {e}")))
    }

    pub fn eq_json(&self, c: ChannelId) -> Value {
        let e = self.settings.eq(c);
        let e = &e;
        let preset = e.preset_id.as_deref().and_then(|id| self.presets.find(id));
        json!({
            "channel": c.wire(),
            "presetId": preset.map(|p| p.id.clone()),
            "presetName": preset.map(|p| p.name.clone()),
            "modified": preset.is_some_and(|p| !p.values.value_equals(&e.values)),
            "eq": e.values.to_api(),
        })
    }

    // ---------- rename helper ----------

    /// Pings the helper; true when the status changed.
    pub fn check_helper(&mut self) -> bool {
        let next = match self.platform.helper.ping() {
            Ok(HelperInfo { version, method }) => HelperStatus { available: true, version, method, error: None },
            Err(HelperError::Unavailable(m)) => HelperStatus { available: false, version: None, method: None, error: Some(m) },
            Err(HelperError::Rejected { code, message }) => HelperStatus {
                available: false,
                version: None,
                method: None,
                error: Some(if code == "forbidden" {
                    format!(
                        "The helper refused this account ({code}): {message} Reinstall it from this Windows account, or see Event Viewer > Application, source \"audiomixer helper\"."
                    )
                } else {
                    format!("The helper answered with an error ({code}): {message}")
                }),
            },
        };
        let changed = next != self.helper;
        self.helper = next;
        changed
    }

    pub fn set_reapply(&mut self, on: bool) {
        self.settings.reapply_device_names = on;
        self.after_change();
    }

    // ---------- published state ----------

    fn virtual_device(&self, c: ChannelId, apps_record: bool) -> Value {
        let m = self.map.get(c);
        let render = m.and_then(|m| m.render.as_ref()).map(|e| e.friendly_name.clone());
        let capture = m.and_then(|m| m.capture.as_ref()).map(|e| e.friendly_name.clone());
        let mapped = match m {
            None => false,
            Some(m) if c.is_app() => m.is_complete(),
            Some(m) => m.render.as_ref().is_some_and(|e| e.active),
        };
        json!({
            "line": m.map(|m| m.line), "playbackEndpoint": render, "recordingEndpoint": capture,
            "appEndpoint": if apps_record { capture } else { render }, "mapped": mapped,
        })
    }

    fn device_json(e: &EndpointInfo, selected: Option<&str>, default: Option<&str>) -> Value {
        json!({
            "id": e.id, "name": e.friendly_name,
            "isWindowsDefault": default.is_some_and(|d| d.eq_ignore_ascii_case(&e.id)),
            "selected": selected.is_some_and(|s| s.eq_ignore_ascii_case(&e.id)),
        })
    }

    fn channels_json(&self) -> Vec<Value> {
        let s = &self.settings;
        let (cl, cr) = n::chatmix(s.chat_mix);
        let cm = |c: ChannelId| {
            if c == s.chat_mix_left {
                cl
            } else if c == s.chat_mix_right {
                cr
            } else {
                1.0
            }
        };
        let mm = s.master.monitor.gain();
        let ms = s.master.stream.gain();
        let eff = |mon: f64, st: f64| json!({ "monitoringDb": n::gain_to_db(mon * mm), "streamingDb": n::gain_to_db(st * ms) });
        let mut list: Vec<Value> = ChannelId::APP
            .into_iter()
            .map(|c| {
                let f = s.channel(c);
                json!({
                    "id": c.wire(), "name": s.display_name(c), "defaultName": c.name(), "kind": "playback", "routable": true,
                    "main": null, "monitoring": fader_json(&f.monitor), "streaming": fader_json(&f.stream),
                    "effective": eff(f.monitor.gain() * cm(c), f.stream.gain()), "virtualDevice": self.virtual_device(c, false),
                })
            })
            .collect();
        let m = &s.mic;
        let main = m.main.gain();
        list.push(json!({
            "id": "mic", "name": s.display_name(ChannelId::Mic), "defaultName": "Mic", "kind": "microphone", "routable": false,
            "main": fader_json(&m.main), "monitoring": fader_json(&m.monitor), "streaming": fader_json(&m.stream),
            "effective": eff(main * m.monitor.gain(), main * m.stream.gain()), "virtualDevice": self.virtual_device(ChannelId::Mic, true),
        }));
        list
    }

    fn master_json(&self) -> Value {
        let s = &self.settings;
        let out = self.monitor_device.as_ref().map(|d| Self::device_json(d, Some(&d.id), self.default_out.as_deref()));
        json!({
            "monitoring": { "id": "monitoring", "name": "Monitoring", "defaultName": "Monitoring", "renameable": false,
                            "fader": fader_json(&s.master.monitor), "outputDevice": out, "virtualDevice": null },
            "streaming": { "id": "streaming", "name": s.display_name(ChannelId::Stream), "defaultName": "Stream", "renameable": true,
                           "fader": fader_json(&s.master.stream), "outputDevice": null, "virtualDevice": self.virtual_device(ChannelId::Stream, true) },
        })
    }

    pub fn chatmix_json(&self) -> Value {
        let s = &self.settings;
        let (l, r) = n::chatmix(s.chat_mix);
        let level = |c: ChannelId| {
            n::round(
                (if c == s.chat_mix_left {
                    l
                } else if c == s.chat_mix_right {
                    r
                } else {
                    1.0
                }) * 100.0,
                1,
            )
        };
        json!({
            "balance": num(s.chat_mix), "left": s.chat_mix_left.wire(), "right": s.chat_mix_right.wire(),
            "leftLevel": level(s.chat_mix_left), "rightLevel": level(s.chat_mix_right),
            "gameLevel": level(ChannelId::Game), "chatLevel": level(ChannelId::Chat),
        })
    }

    fn devices_json(&self) -> Value {
        let out_id = self.monitor_device.as_ref().map(|d| d.id.clone());
        let in_id = self.mic_device.as_ref().map(|d| d.id.clone());
        json!({
            "outputs": self.outputs.iter().map(|d| Self::device_json(d, out_id.as_deref(), self.default_out.as_deref())).collect::<Vec<_>>(),
            "inputs": self.inputs.iter().map(|d| Self::device_json(d, in_id.as_deref(), self.default_in.as_deref())).collect::<Vec<_>>(),
            "selectedOutputId": out_id, "selectedInputId": in_id,
        })
    }

    pub fn app_json(a: &App) -> Value {
        let route = if a.channel.is_some() {
            "channel"
        } else if a.pinned_id.is_some() {
            "otherDevice"
        } else {
            "default"
        };
        json!({
            "pid": a.pid, "processName": a.process_name, "displayName": a.display_name, "active": a.active, "route": route,
            "channel": a.channel.filter(|c| c.is_app()).map(|c| c.wire()),
            "pinnedDevice": if route == "otherDevice" { a.pinned_name.clone() } else { None },
            "playingOn": a.playing_on.iter().map(|(name, c)| json!({
                "name": name, "channel": c.filter(|c| *c != ChannelId::Stream).map(|c| c.wire()),
            })).collect::<Vec<_>>(),
        })
    }

    fn stream_json(st: &SlotStatus) -> Value {
        let render = st.slot.is_render();
        json!({
            "id": camel(st.slot.name()), "direction": if render { "render" } else { "capture" }, "target": st.slot.target(),
            "state": st.state.wire(), "deviceId": st.device_id, "deviceName": st.device_name, "error": st.error,
            "sampleRate": if st.sample_rate > 0 { Some(st.sample_rate) } else { None },
            "underruns": st.underruns, "droppedFrames": st.dropped_frames,
            "driftPpm": if render && st.sample_rate > 0 { Some(n::correction_to_ppm(st.correction)) } else { None },
            "fillMs": if render && st.sample_rate > 0 { st.fill_ms.map(|f| n::round(f, 1)) } else { None },
            "driftSettled": if render && st.sample_rate > 0 { st.drift_settled } else { None },
            "targetMs": if render && st.sample_rate > 0 { st.target_ms.map(|t| n::round(t, 1)) } else { None },
            "deviceGlitches": st.device_glitches,
        })
    }

    fn glitch_json(g: &GlitchEvent) -> Value {
        json!({
            "at": iso_utc(g.at_unix_ms), "stream": camel(g.slot.name()), "kind": g.kind.wire(),
            "channel": g.channel.map(|c| c.wire()), "count": g.count,
        })
    }

    fn engine_json(&self, status: &[SlotStatus]) -> Value {
        let mut problems = self.map.problems.clone();
        for st in status {
            if let Some(e) = &st.error {
                problems.push(format!("{}: {e}", camel(st.slot.name())));
            }
        }
        let outputs_running = status.iter().filter(|s| s.slot.is_render() && s.state == StreamState::Running).count();
        let health = if outputs_running == 0 {
            "down"
        } else if !problems.is_empty() || status.iter().any(|s| s.device_id.is_some() && s.state != StreamState::Running) {
            "degraded"
        } else {
            "ok"
        };
        json!({
            "backend": self.map.backend, "status": health, "problems": problems,
            "streams": status.iter().map(Self::stream_json).collect::<Vec<_>>(),
            "recentGlitches": self.platform.engine.recent_glitches().iter().map(Self::glitch_json).collect::<Vec<_>>(),
        })
    }

    /// The capture stream of a channel's source.
    fn source_slot(c: ChannelId) -> Slot {
        match c {
            ChannelId::Game => Slot::CaptureGame,
            ChannelId::Chat => Slot::CaptureChat,
            ChannelId::Media => Slot::CaptureMedia,
            ChannelId::Aux => Slot::CaptureAux,
            _ => Slot::CaptureMic,
        }
    }

    /// (running, rate) of a channel's source.
    fn source_state(c: ChannelId, status: &[SlotStatus]) -> (bool, u32) {
        let s = status.iter().find(|s| s.slot == Self::source_slot(c));
        (s.is_some_and(|m| m.state == StreamState::Running), s.map(|m| m.sample_rate).unwrap_or(0))
    }

    /// Why a denoiser stage of this chain does not run now (display text), or None when it does.
    fn denoiser_status(&self, c: ChannelId, status: &[SlotStatus]) -> Option<String> {
        let chain = self.settings.chain(c);
        let (running, rate) = Self::source_state(c, status);
        if let Some(e) = self.platform.engine.noise_suppressor_error() {
            return Some(e);
        }
        let Some(stage) = chain.first(EffectType::Denoiser) else {
            return Some(format!("The {} chain has no noise suppression stage.", c.wire()));
        };
        if !chain.enabled {
            return Some(if c == ChannelId::Mic { "Mic processing is off.".into() } else { format!("The {} chain is off.", c.wire()) });
        }
        if !stage.enabled {
            return Some("Noise suppression is off.".into());
        }
        if !running {
            return Some(if c == ChannelId::Mic { "The mic is not running.".into() } else { format!("{} is not running.", c.name()) });
        }
        if !n::denoiser_supports_rate(rate) {
            return Some(format!(
                "The source runs at {rate} Hz; noise suppression supports {}..{} Hz.",
                n::RESAMPLER_MIN_RATE,
                n::RESAMPLER_MAX_RATE
            ));
        }
        None
    }

    /// Denoiser latency (ms, unrounded) at the source's rate (48 kHz when it is not running).
    fn denoiser_latency(c: ChannelId, status: &[SlotStatus]) -> f64 {
        let (running, rate) = Self::source_state(c, status);
        n::denoiser_latency_ms(if running { rate } else { n::DENOISER_RATE })
    }

    /// A chain in the API shape (`Chain`).
    pub fn chain_json(&self, c: ChannelId, status: &[SlotStatus]) -> Value {
        let chain = self.settings.chain(c);
        let (running, _) = Self::source_state(c, status);
        let presets = &self.presets;
        let exists = |id: &str| presets.find(id).is_some();
        let denoiser_runs = self.denoiser_status(c, status).is_none();
        let mut total = 0.0;
        let stages: Vec<Value> = chain
            .stages
            .iter()
            .map(|s| {
                let latency = if s.ty == EffectType::Denoiser { Self::denoiser_latency(c, status) } else { 0.0 };
                let runs = chain.enabled && s.enabled && running && (s.ty != EffectType::Denoiser || denoiser_runs);
                if runs {
                    total += latency;
                }
                json!({ "id": s.id, "type": s.ty.wire(), "enabled": s.enabled, "params": s.params_api(&exists), "latencyMs": n::round(latency, 2) })
            })
            .collect();
        json!({ "channelId": c.wire(), "enabled": chain.enabled, "stages": stages, "latencyMs": n::round(total, 2), "maxStages": chain::max_stages() })
    }

    fn mic_processing_json(&self, status: &[SlotStatus]) -> Value {
        let p = self.settings.mic_processing();
        let chain = self.settings.chain(ChannelId::Mic);
        let (running, rate) = Self::source_state(ChannelId::Mic, status);
        let available = self.platform.engine.noise_suppressor_error().is_none();
        let status_text = self.denoiser_status(ChannelId::Mic, status);
        let active = status_text.is_none();
        let resampled = running && rate != n::DENOISER_RATE && n::denoiser_supports_rate(rate);
        let ns_latency = n::round(Self::denoiser_latency(ChannelId::Mic, status), 2);
        let chain_latency = self.chain_json(ChannelId::Mic, status)["latencyMs"].clone();
        let c = &p.compressor;
        let e = p.compressor_effective();
        let (g, l) = (&p.gate, &p.limiter);
        json!({
            "enabled": p.enabled,
            "order": chain.legacy_order(),
            "latencyMs": chain_latency,
            "inputGain": { "enabled": p.input_gain.enabled, "gainDb": num(p.input_gain.gain_db) },
            "highPass": { "enabled": p.high_pass.enabled, "frequencyHz": num(p.high_pass.frequency_hz) },
            "noiseSuppression": { "enabled": p.noise_suppression.enabled, "strength": num(p.noise_suppression.strength), "engine": "rnnoise",
                                  "available": available, "active": active, "status": status_text, "latencyMs": ns_latency, "resampled": resampled },
            "gate": { "enabled": g.enabled, "thresholdDb": num(g.threshold_db), "hysteresisDb": num(g.hysteresis_db), "attackMs": num(g.attack_ms),
                      "holdMs": num(g.hold_ms), "releaseMs": num(g.release_ms), "rangeDb": num(g.range_db) },
            "compressor": { "enabled": c.enabled, "mode": c.mode.wire(), "amount": num(c.amount), "thresholdDb": num(c.threshold_db),
                            "ratio": num(c.ratio), "attackMs": num(c.attack_ms), "releaseMs": num(c.release_ms), "kneeDb": num(c.knee_db),
                            "makeupDb": num(c.makeup_db),
                            "effective": { "thresholdDb": e.threshold_db, "ratio": e.ratio, "attackMs": e.attack_ms, "releaseMs": e.release_ms,
                                           "kneeDb": e.knee_db, "makeupDb": e.makeup_db } },
            "limiter": { "enabled": l.enabled, "ceilingDb": num(l.ceiling_db), "releaseMs": num(l.release_ms) },
        })
    }
    fn target(c: ChannelId) -> &'static str {
        if c == ChannelId::Stream {
            "streaming"
        } else {
            c.wire()
        }
    }

    fn device_names_json(&self) -> Value {
        let h = &self.helper;
        let lines: Vec<Value> = self
            .map
            .channels
            .iter()
            .map(|c| {
                let playback = c.render.as_ref().and_then(|e| e.description.clone());
                let recording = c.capture.as_ref().and_then(|e| e.description.clone());
                let applied = self.settings.windows_device_name(c.line).map(str::to_string);
                let up_to_date = match &applied {
                    None => true,
                    Some(a) => [&playback, &recording].iter().all(|n| n.as_ref().is_none_or(|n| n == a)),
                };
                json!({ "line": c.line, "target": Self::target(c.channel), "playbackName": playback, "recordingName": recording,
                        "appliedName": applied, "upToDate": up_to_date })
            })
            .collect();
        json!({
            "helperAvailable": h.available, "helperVersion": h.version, "method": h.method,
            "helperError": if h.available { None } else { h.error.clone() },
            "reapplyOnStart": self.settings.reapply_device_names, "nameMaxLength": legato_core::names::DEVICE_NAME_MAX, "lines": lines,
        })
    }

    fn build(&self) -> Published {
        let status = self.platform.engine.status();
        let mut p = Published {
            channels: self.channels_json(),
            master: self.master_json(),
            chat_mix: self.chatmix_json(),
            devices: self.devices_json(),
            sessions: Value::Array(self.apps.iter().map(Self::app_json).collect()),
            engine: self.engine_json(&status),
            eq: ChannelId::EQ.into_iter().map(|c| self.eq_json(c)).collect(),
            presets: Value::Array(self.presets.all().map(Preset::to_api).collect()),
            mic_processing: self.mic_processing_json(&status),
            device_names: self.device_names_json(),
            chains: chain::CHANNELS.into_iter().map(|c| self.chain_json(c, &status)).collect(),
        };
        p.channels.iter_mut().for_each(tidy_numbers);
        p.eq.iter_mut().for_each(tidy_numbers);
        p.chains.iter_mut().for_each(tidy_numbers);
        for v in [
            &mut p.master,
            &mut p.chat_mix,
            &mut p.devices,
            &mut p.sessions,
            &mut p.engine,
            &mut p.presets,
            &mut p.mic_processing,
            &mut p.device_names,
        ] {
            tidy_numbers(v);
        }
        p
    }

    /// Re-reads the state, emits one delta per changed section (version + 1 each) and returns the new state.
    pub fn publish(&mut self) -> &Published {
        let p = self.build();
        let mut events: Vec<(&'static str, Value)> = Vec::new();
        let mut diff = |key: String, ty: &'static str, data: &Value, events: &mut Vec<(&'static str, Value)>| {
            let text = data.to_string();
            if self.sections.get(&key) == Some(&text) {
                return;
            }
            self.sections.insert(key, text);
            events.push((ty, data.clone()));
        };
        for (i, c) in p.channels.iter().enumerate() {
            diff(format!("channel:{i}"), "channel.updated", c, &mut events);
        }
        diff("master".into(), "master.updated", &p.master, &mut events);
        diff("chatmix".into(), "chatmix.updated", &p.chat_mix, &mut events);
        diff("devices".into(), "devices.changed", &p.devices, &mut events);
        diff("sessions".into(), "sessions.changed", &p.sessions, &mut events);
        diff("engine".into(), "engine.status", &p.engine, &mut events);
        for (i, e) in p.eq.iter().enumerate() {
            diff(format!("eq:{i}"), "eq.updated", e, &mut events);
        }
        diff("presets".into(), "presets.changed", &p.presets, &mut events);
        diff("micProcessing".into(), "mic.processing.updated", &p.mic_processing, &mut events);
        diff("deviceNames".into(), "devices.renamed", &p.device_names, &mut events);
        for (i, c) in p.chains.iter().enumerate() {
            let data = json!({ "channelId": chain::CHANNELS[i].wire(), "chain": c });
            diff(format!("chain:{i}"), "chain.updated", &data, &mut events);
        }
        if self.published.is_some() {
            for (ty, data) in events {
                self.version += 1;
                let frame = json!({ "type": ty, "version": self.version, "data": data }).to_string();
                self.broadcast(&frame, false);
            }
        }
        self.published = Some(p);
        self.published.as_ref().expect("published")
    }

    /// The current published state (publishing once if nothing was published yet).
    pub fn current(&mut self) -> &Published {
        if self.published.is_none() {
            self.publish();
        }
        self.published.as_ref().expect("published")
    }

    pub fn version(&self) -> u64 {
        self.version
    }

    pub fn state_json(&mut self) -> Value {
        let v = self.version;
        self.current().state(v)
    }

    pub fn health_json(&mut self) -> Value {
        let v = self.version;
        let up = self.started.elapsed().as_secs();
        let e = self.current().engine.clone();
        let streams = e["streams"].as_array().cloned().unwrap_or_default();
        json!({
            "status": e["status"], "version": v, "backend": e["backend"], "problems": e["problems"],
            "streamsRunning": streams.iter().filter(|s| s["state"] == "running").count(),
            "streamsFailed": streams.iter().filter(|s| s["state"] == "failed").count(),
            "uptimeSeconds": up,
        })
    }

    // ---------- subscribers ----------

    /// Registers a WebSocket client; its queue starts with the snapshot.
    pub fn subscribe(&mut self, wants_meters: bool) -> (u64, mpsc::Receiver<String>, std::sync::Arc<std::sync::atomic::AtomicBool>) {
        let v = self.version;
        let snapshot = json!({ "type": "snapshot", "version": v, "data": self.current().state(v) }).to_string();
        let (tx, rx) = mpsc::channel(QUEUE_CAPACITY);
        let _ = tx.try_send(snapshot);
        let id = self.next_sub;
        self.next_sub += 1;
        let overflow = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
        self.subscribers.push(Subscriber { id, wants_meters, tx, overflow: overflow.clone() });
        (id, rx, overflow)
    }

    pub fn unsubscribe(&mut self, id: u64) {
        self.subscribers.retain(|s| s.id != id);
    }

    pub fn has_meter_subscribers(&self) -> bool {
        self.subscribers.iter().any(|s| s.wants_meters)
    }

    fn broadcast(&mut self, frame: &str, is_meter: bool) {
        self.subscribers.retain(|s| {
            if is_meter {
                let unsent = s.tx.max_capacity() - s.tx.capacity();
                if s.wants_meters && unsent < METER_BACKLOG_LIMIT {
                    let _ = s.tx.try_send(frame.to_string());
                }
                return true;
            }
            match s.tx.try_send(frame.to_string()) {
                Ok(()) => true,
                Err(mpsc::error::TrySendError::Full(_)) => {
                    // A state event cannot be dropped: close the client so it reconnects and gets a fresh snapshot.
                    s.overflow.store(true, std::sync::atomic::Ordering::SeqCst);
                    false
                }
                Err(mpsc::error::TrySendError::Closed(_)) => false,
            }
        });
    }

    /// One meter tick (BEHAVIOUR.md 3): while any client wants meters, takes the levels and sends a frame, silence
    /// included (the UI decays its bars and checks liveness on it). Returns whether a frame went out.
    pub fn pump_meters(&mut self) -> bool {
        if !self.has_meter_subscribers() {
            return false;
        }
        let meters = self.take_meters();
        self.broadcast_meters(&meters);
        true
    }

    /// Sends one meter frame (version = the current state version) to clients that want meters and keep up.
    pub fn broadcast_meters(&mut self, meters: &Value) {
        if self.subscribers.is_empty() {
            return;
        }
        let frame = json!({ "type": "meters", "version": self.version, "data": meters }).to_string();
        self.broadcast(&frame, true);
    }

    /// Meters since the last call, in the API shape.
    pub fn take_meters(&self) -> Value {
        let m = self.platform.engine.take_meters();
        let mp = m.mic;
        let db = |v: f32| if v.is_finite() { n::round(f64::from(v).max(0.0), 1) } else { 0.0 };
        let mut v = json!({
            "game": n::meter_level(m.sources[0]), "chat": n::meter_level(m.sources[1]), "media": n::meter_level(m.sources[2]),
            "aux": n::meter_level(m.sources[3]), "mic": n::meter_level(m.sources[4]), "micOut": n::meter_level(m.mic_out),
            "monitoring": n::meter_level(m.monitor), "streaming": n::meter_level(m.stream),
            "sends": m.sends.map(|s| {
                let mut o = serde_json::Map::new();
                for (i, id) in ["game", "chat", "media", "aux", "mic"].into_iter().enumerate() {
                    o.insert(id.into(), json!({ "monitoring": n::meter_level(s[0][i]), "streaming": n::meter_level(s[1][i]) }));
                }
                Value::Object(o)
            }),
            "clip": m.clip.map(|c| json!({ "game": c[0], "chat": c[1], "media": c[2], "aux": c[3], "mic": c[4] })),
            "micProcessing": {
                "active": mp.active, "input": n::meter_level(mp.input), "output": n::meter_level(mp.output), "gateOpen": mp.gate_open,
                "gateReductionDb": db(mp.gate_reduction_db), "compressorReductionDb": db(mp.compressor_reduction_db),
                "limiterReductionDb": db(mp.limiter_reduction_db),
                "voiceProbability": mp.voice_probability.filter(|v| v.is_finite()).map(|v| n::round(f64::from(v).clamp(0.0, 1.0), 3)),
            },
            "stages": self.stage_meters_json(&m.chains),
        });
        tidy_numbers(&mut v);
        v
    }

    /// `meters.stages`: every stage of every chain, matched to the engine's stage meters by the stage tag.
    fn stage_meters_json(&self, chains: &[legato_platform::ChainMeters; 5]) -> Value {
        let db = |v: f32| if v.is_finite() { n::round(f64::from(v).max(0.0), 1) } else { 0.0 };
        let mut out = serde_json::Map::new();
        for c in chain::CHANNELS {
            let cm = &chains[c.index()];
            let mut stages = serde_json::Map::new();
            for s in &self.settings.chain(c).stages {
                let uid = legato_engine::dsp::chain::stage_uid(&s.id);
                let m = cm.stages[..cm.count.min(cm.stages.len())].iter().find(|x| x.uid == uid).copied().unwrap_or_default();
                let mut v = json!({ "in": n::meter_level(m.input), "out": n::meter_level(m.output), "active": m.active });
                if matches!(
                    s.ty,
                    EffectType::Gate | EffectType::Expander | EffectType::Compressor | EffectType::Limiter | EffectType::DeEsser
                ) {
                    v["gainReductionDb"] = json!(db(m.reduction_db));
                }
                if matches!(s.ty, EffectType::Gate | EffectType::Expander) {
                    v["gateOpen"] = json!(if m.uid == uid { m.gate_open } else { true });
                }
                if s.ty == EffectType::Denoiser {
                    v["voiceProbability"] =
                        json!(m.voice_probability.filter(|v| v.is_finite()).map(|v| n::round(f64::from(v).clamp(0.0, 1.0), 3)));
                }
                stages.insert(s.id.clone(), v);
            }
            out.insert(c.wire().into(), Value::Object(stages));
        }
        Value::Object(out)
    }

    /// Ends every event stream (clients see 1001 and reconnect later).
    pub fn close_subscribers(&mut self) {
        self.subscribers.clear();
    }

    // ---------- settings file ----------

    pub fn save_now(&mut self) {
        self.dirty = false;
        if let Err(e) = settings::save(&self.settings_path, &self.settings) {
            crate::log::warn(&format!("Saving settings failed: {e}"));
        }
    }

    pub fn find_app(&self, pid: u32) -> Option<&App> {
        self.apps.iter().find(|a| a.pid == pid)
    }
}

fn stage_missing(c: ChannelId, what: &str) -> ApiError {
    ApiError::new(409, "stage_missing", format!("The {} chain has no {what} stage; add one or use the chain API.", c.wire()))
}

fn check_category(p: &Preset, c: ChannelId) -> ApiResult<()> {
    if p.category() == c.category() {
        return Ok(());
    }
    Err(ApiError::conflict(if p.category() == Category::Mic {
        format!("'{}' is a mic preset; it can only be applied to the mic.", p.name)
    } else {
        format!("'{}' is a channel preset; the mic takes mic presets only.", p.name)
    }))
}

/// `YYYY-MM-DDTHH:MM:SS.mmmZ` for a Unix time in milliseconds (UTC; civil-from-days, H. Hinnant).
fn iso_utc(unix_ms: u64) -> String {
    let secs = unix_ms / 1000;
    let days = (secs / 86_400) as i64;
    let rem = secs % 86_400;
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let y = yoe + era * 400 + i64::from(m <= 2);
    format!("{y:04}-{m:02}-{d:02}T{:02}:{:02}:{:02}.{:03}Z", rem / 3600, (rem / 60) % 60, rem % 60, unix_ms % 1000)
}

#[cfg(test)]
mod platform_change_tests {
    use super::*;
    use legato_core::devices::EndpointInfo;
    use legato_platform::fixture::{FixtureEndpoints, FixtureEngine, FixtureSessions};
    use legato_platform::{DisabledHelper, EndpointSource, RawSession, SessionSource, SimulatedRouting};
    use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
    use std::sync::Arc;

    #[derive(Default)]
    struct Counters {
        device_gen: AtomicU64,
        session_gen: AtomicU64,
        endpoint_reads: AtomicUsize,
        session_reads: AtomicUsize,
    }

    struct Endpoints(Arc<Counters>);
    impl EndpointSource for Endpoints {
        fn endpoints(&self) -> Vec<EndpointInfo> {
            self.0.endpoint_reads.fetch_add(1, Ordering::SeqCst);
            FixtureEndpoints.endpoints()
        }
        fn default_endpoint(&self, flow: Flow) -> Option<String> {
            FixtureEndpoints.default_endpoint(flow)
        }
        fn generation(&self) -> u64 {
            self.0.device_gen.load(Ordering::SeqCst)
        }
    }

    struct Sessions(Arc<Counters>);
    impl SessionSource for Sessions {
        fn sessions(&self) -> Vec<RawSession> {
            self.0.session_reads.fetch_add(1, Ordering::SeqCst);
            FixtureSessions.sessions()
        }
        fn generation(&self) -> u64 {
            self.0.session_gen.load(Ordering::SeqCst)
        }
    }

    #[test]
    fn notifications_trigger_rereads_and_sessions_only_while_subscribed() {
        let c = Arc::new(Counters::default());
        let dir = std::env::temp_dir().join(format!("legato-platform-change-{}", std::process::id()));
        let path = dir.join("settings.json");
        let platform = Platform {
            endpoints: Box::new(Endpoints(c.clone())),
            sessions: Box::new(Sessions(c.clone())),
            engine: Box::new(FixtureEngine::default()),
            routing: Box::new(SimulatedRouting::default()),
            helper: Box::new(DisabledHelper::new("--no-rename-helper")),
        };
        let presets = legato_core::presets::PresetStore::load(legato_core::presets::path_for(&path));
        let mut m = Mixer::new(Settings::default(), path, presets, platform, dir.join("none.db"));
        m.refresh_devices();
        let reads = |c: &Counters| (c.endpoint_reads.load(Ordering::SeqCst), c.session_reads.load(Ordering::SeqCst));
        let base = reads(&c);
        m.apply_platform_changes();
        assert_eq!(reads(&c), base, "nothing changed, nothing re-read");
        c.device_gen.fetch_add(1, Ordering::SeqCst);
        c.session_gen.fetch_add(1, Ordering::SeqCst);
        m.apply_platform_changes();
        assert_eq!(reads(&c), (base.0 + 1, base.1), "endpoints re-read; sessions not without a subscriber");
        m.apply_platform_changes();
        assert_eq!(reads(&c), (base.0 + 1, base.1), "a change is acted on once");
    }

    #[test]
    fn meter_frames_go_out_every_tick_in_silence_and_stop_without_subscribers() {
        let dir = std::env::temp_dir().join(format!("legato-meter-pump-{}", std::process::id()));
        let path = dir.join("settings.json");
        let platform = Platform {
            endpoints: Box::new(FixtureEndpoints),
            sessions: Box::new(FixtureSessions),
            engine: Box::new(FixtureEngine { silent: true, ..Default::default() }),
            routing: Box::new(SimulatedRouting::default()),
            helper: Box::new(DisabledHelper::new("--no-rename-helper")),
        };
        let presets = legato_core::presets::PresetStore::load(legato_core::presets::path_for(&path));
        let mut m = Mixer::new(Settings::default(), path, presets, platform, dir.join("none.db"));
        assert!(!m.pump_meters(), "no subscriber, no frame");
        let (_, mut events_only, _) = m.subscribe(false);
        assert!(!m.pump_meters(), "a client without meters does not count");
        let (id, mut rx, _) = m.subscribe(true);
        let _ = rx.try_recv(); // the snapshot
        let _ = events_only.try_recv();
        for _ in 0..3 {
            assert!(m.pump_meters());
            let frame: Value = serde_json::from_str(&rx.try_recv().expect("a meter frame per tick")).unwrap();
            assert_eq!(frame["type"], "meters");
            for k in ["game", "chat", "media", "aux", "mic", "micOut", "monitoring", "streaming"] {
                assert_eq!(frame["data"][k], 0, "{k}");
            }
        }
        assert!(events_only.try_recv().is_err(), "?meters=false gets none");
        m.unsubscribe(id);
        assert!(!m.pump_meters(), "stops once the last meter subscriber leaves");
    }
}

#[cfg(test)]
mod iso_tests {
    #[test]
    fn iso_utc_formats_unix_milliseconds() {
        assert_eq!(super::iso_utc(0), "1970-01-01T00:00:00.000Z");
        assert_eq!(super::iso_utc(951_782_400_123), "2000-02-29T00:00:00.123Z");
        assert_eq!(super::iso_utc(1_791_984_494_007), "2026-10-14T13:28:14.007Z");
    }
}
