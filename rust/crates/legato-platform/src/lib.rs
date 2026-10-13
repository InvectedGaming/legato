//! Legato platform layer: everything that talks to Windows sits behind these traits, so the server and the conformance suite
//! run against the fixture (`--fixture-devices`) without a device, and the Windows implementations slot in (endpoints,
//! sessions, IAudioPolicyConfig routing and the rename helper pipe are in the `legato-win` crate).
//!
//! Besides `legato-win` and `legato-engine` (WASAPI streams), this is the only crate allowed to use `unsafe` (the Win32 named
//! mutex in [`single_instance`]).

#![deny(unsafe_op_in_unsafe_fn)]

pub mod fixture;
pub mod single_instance;

use legato_core::chain::{Chain, EffectType};
use legato_core::devices::{EndpointInfo, Flow};
use legato_core::model::ChannelId;
use std::collections::HashMap;
use std::sync::Mutex;

/// Shared-mode engine format of an endpoint (what Windows mixes at).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct EndpointFormat {
    pub sample_rate: u32,
    pub channels: u16,
    /// Container bits per sample.
    pub bits_per_sample: u16,
    /// IEEE float samples (else integer PCM).
    pub float: bool,
}

/// Audio endpoints (both flows, active or not) and the Windows defaults.
pub trait EndpointSource: Send + Sync {
    fn endpoints(&self) -> Vec<EndpointInfo>;
    /// Windows default endpoint id for the console role.
    fn default_endpoint(&self, flow: Flow) -> Option<String>;
    /// Counter that moves whenever Windows reports an endpoint change (added, removed, state, default, name). The server
    /// re-reads [`endpoints`](Self::endpoints) when it differs from the last value it saw. Static sources stay at 0.
    fn generation(&self) -> u64 {
        0
    }
    /// The endpoint's shared-mode format, when known.
    fn format(&self, _endpoint_id: &str) -> Option<EndpointFormat> {
        None
    }
}

/// An app with audio sessions.
#[derive(Clone, Debug)]
pub struct RawSession {
    pub pid: u32,
    pub process_name: String,
    pub display_name: String,
    pub active: bool,
    /// Render endpoints the app has sessions on now.
    pub device_ids: Vec<String>,
}

pub trait SessionSource: Send + Sync {
    fn sessions(&self) -> Vec<RawSession>;
    /// Counter that moves when Windows reports a new audio session. Static sources stay at 0.
    fn generation(&self) -> u64 {
        0
    }
}

/// Engine streams, in API order.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Slot {
    CaptureGame,
    CaptureChat,
    CaptureMedia,
    CaptureAux,
    CaptureMic,
    OutputMonitor,
    OutputStream,
    OutputMic,
}

impl Slot {
    pub const ALL: [Slot; 8] = [
        Self::CaptureGame,
        Self::CaptureChat,
        Self::CaptureMedia,
        Self::CaptureAux,
        Self::CaptureMic,
        Self::OutputMonitor,
        Self::OutputStream,
        Self::OutputMic,
    ];

    /// Declared name ("CaptureGame").
    pub fn name(self) -> &'static str {
        match self {
            Self::CaptureGame => "CaptureGame",
            Self::CaptureChat => "CaptureChat",
            Self::CaptureMedia => "CaptureMedia",
            Self::CaptureAux => "CaptureAux",
            Self::CaptureMic => "CaptureMic",
            Self::OutputMonitor => "OutputMonitor",
            Self::OutputStream => "OutputStream",
            Self::OutputMic => "OutputMic",
        }
    }

    pub fn is_render(self) -> bool {
        matches!(self, Self::OutputMonitor | Self::OutputStream | Self::OutputMic)
    }

    /// What the stream carries: a channel id, monitoring, streaming or micOut.
    pub fn target(self) -> &'static str {
        match self {
            Self::CaptureGame => "game",
            Self::CaptureChat => "chat",
            Self::CaptureMedia => "media",
            Self::CaptureAux => "aux",
            Self::CaptureMic => "mic",
            Self::OutputMonitor => "monitoring",
            Self::OutputStream => "streaming",
            Self::OutputMic => "micOut",
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum StreamState {
    Stopped,
    Starting,
    Running,
    Failed,
}

impl StreamState {
    pub fn wire(self) -> &'static str {
        match self {
            Self::Stopped => "stopped",
            Self::Starting => "starting",
            Self::Running => "running",
            Self::Failed => "failed",
        }
    }
}

#[derive(Clone, Debug)]
pub struct SlotStatus {
    pub slot: Slot,
    pub device_id: Option<String>,
    pub device_name: Option<String>,
    pub state: StreamState,
    pub error: Option<String>,
    /// 0 when not open.
    pub sample_rate: u32,
    pub underruns: i64,
    pub dropped_frames: i64,
    /// Drift-correcting reader rate (1.0 = none).
    pub correction: f64,
    /// Render streams: the lowest smoothed ring fill (ms) among the sources that are playing, `None` when none is.
    pub fill_ms: Option<f64>,
    /// Render streams: every playing source's drift controller has locked, `None` when none is playing.
    pub drift_settled: Option<bool>,
    /// Render streams: the largest current (adaptive) target fill among the sources that are playing, `None` when none is.
    pub target_ms: Option<f64>,
    /// Glitches Windows reported at the device: capture packets marked as a data discontinuity (audio lost before the
    /// mixer saw it), or render wake-ups that found the device buffer empty. `None` when the engine does not count them.
    pub device_glitches: Option<i64>,
}

/// What went wrong in a glitch (BEHAVIOUR.md 4.2).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum GlitchKind {
    /// A source's ring ran dry while playing on an output (the output concealed a gap).
    Underrun,
    /// A source's ring overfilled and the reader skipped ahead (crossfaded).
    Drop,
    /// Windows marked a capture packet as a discontinuity: audio was lost upstream of the mixer.
    CaptureDiscontinuity,
    /// A render wake-up found the device buffer empty: the device itself played a gap.
    DeviceStarved,
}

impl GlitchKind {
    pub fn wire(self) -> &'static str {
        match self {
            GlitchKind::Underrun => "underrun",
            GlitchKind::Drop => "drop",
            GlitchKind::CaptureDiscontinuity => "captureDiscontinuity",
            GlitchKind::DeviceStarved => "deviceStarved",
        }
    }
}

/// One entry of the recent-glitch log: `count` glitches of `kind` on `slot` (and source `channel` for underruns and drops)
/// seen in one poll period, at `at_unix_ms`.
#[derive(Clone, Debug, PartialEq)]
pub struct GlitchEvent {
    pub at_unix_ms: u64,
    pub slot: Slot,
    pub kind: GlitchKind,
    pub channel: Option<ChannelId>,
    pub count: i64,
}

/// Mic chain meters of one period (linear levels, reductions in dB).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct MicMeters {
    pub active: bool,
    pub input: f32,
    pub output: f32,
    pub gate_open: bool,
    pub gate_reduction_db: f32,
    pub compressor_reduction_db: f32,
    pub limiter_reduction_db: f32,
    pub voice_probability: Option<f32>,
}

impl MicMeters {
    pub const IDLE: MicMeters = MicMeters {
        active: false,
        input: 0.0,
        output: 0.0,
        gate_open: true,
        gate_reduction_db: 0.0,
        compressor_reduction_db: 0.0,
        limiter_reduction_db: 0.0,
        voice_probability: None,
    };
}

/// Meters of one chain stage in one period (linear levels, reduction in dB).
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct StageMeter {
    /// The stage's tag (`legato_engine::dsp::chain::stage_uid` of its id); 0 = no data.
    pub uid: u64,
    pub kind: Option<EffectType>,
    pub active: bool,
    pub input: f32,
    pub output: f32,
    pub reduction_db: f32,
    pub gate_open: bool,
    pub voice_probability: Option<f32>,
}

/// Meters of one chain in one period: the chain input and output and each stage, by position.
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct ChainMeters {
    pub active: bool,
    pub input: f32,
    pub output: f32,
    /// Stages with data (positions 0..count).
    pub count: usize,
    pub stages: [StageMeter; 16],
}

impl ChainMeters {
    /// The legacy mic processing meters (API.md "Effect chains: meters"): input after the first gain stage (else the chain
    /// input), output at the end, the first gate, compressor and limiter, the denoiser's voice probability.
    pub fn legacy_mic(&self) -> MicMeters {
        let stages = &self.stages[..self.count.min(16)];
        let first = |t: EffectType| stages.iter().find(|s| s.kind == Some(t));
        let reduction = |t: EffectType| first(t).map_or(0.0, |s| s.reduction_db);
        MicMeters {
            active: self.active,
            input: first(EffectType::Gain).map_or(self.input, |s| s.output),
            output: self.output,
            gate_open: first(EffectType::Gate).is_none_or(|s| s.gate_open),
            gate_reduction_db: reduction(EffectType::Gate),
            compressor_reduction_db: reduction(EffectType::Compressor),
            limiter_reduction_db: reduction(EffectType::Limiter),
            voice_probability: first(EffectType::Denoiser).and_then(|s| s.voice_probability),
        }
    }
}

/// Peak levels since the last take: sources are pre-fader (Game..Mic), outputs post-fader.
#[derive(Clone, Copy, Debug)]
pub struct MeterSnapshot {
    pub sources: [f32; 5],
    /// Post-fader send levels of Game..Mic into the monitoring mix (`[0]`) and the streaming mix (`[1]`): after the EQ (or
    /// the mic chain), its limiter and the channel fader (ChatMix included), before the master fader. `None` when the
    /// engine does not measure them.
    pub sends: Option<[[f32; 5]; 2]>,
    /// Game..Mic reached full scale before the fader in the period: the input peak hit 0 dBFS, or the EQ output went over it
    /// (and the safety limiter acted). `None` when the engine does not measure it.
    pub clip: Option<[bool; 5]>,
    pub monitor: f32,
    pub stream: f32,
    pub mic_out: f32,
    /// The legacy mic processing meters (derived from the mic chain).
    pub mic: MicMeters,
    /// Chain meters of Game..Mic.
    pub chains: [ChainMeters; 5],
}

/// Linear gains for the audio thread (binary32 in the engine; computed by the server from the settings).
#[derive(Clone, Debug, Default, PartialEq)]
pub struct GainTable {
    /// Per source (Game..Mic) into the monitoring mix, ChatMix included.
    pub monitor: [f32; 5],
    /// Per source into the streaming mix.
    pub stream: [f32; 5],
    pub master_monitor: f32,
    pub master_stream: f32,
    /// Mic main fader (what the Mic cable gets).
    pub mic_out: f32,
}

/// Which endpoint each engine stream should be open on (`None` = stream not wanted). Computed by the server from the VAC
/// line map and the device selection (BEHAVIOUR.md 11).
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct EngineTargets {
    /// Game, Chat, Media, Aux (VAC Lines 1-4 capture) and Mic (the selected real mic).
    pub captures: [Option<String>; 5],
    /// The real monitoring output (headphones).
    pub monitor: Option<String>,
    /// VAC Line 6 render (the streaming mix).
    pub stream: Option<String>,
    /// VAC Line 5 render (the processed mic).
    pub mic_out: Option<String>,
}

impl EngineTargets {
    /// The endpoint wanted for a slot.
    pub fn for_slot(&self, slot: Slot) -> Option<&str> {
        match slot {
            Slot::CaptureGame => self.captures[0].as_deref(),
            Slot::CaptureChat => self.captures[1].as_deref(),
            Slot::CaptureMedia => self.captures[2].as_deref(),
            Slot::CaptureAux => self.captures[3].as_deref(),
            Slot::CaptureMic => self.captures[4].as_deref(),
            Slot::OutputMonitor => self.monitor.as_deref(),
            Slot::OutputStream => self.stream.as_deref(),
            Slot::OutputMic => self.mic_out.as_deref(),
        }
    }
}

/// Length of the recent-glitch log.
pub const GLITCH_LOG_LEN: usize = 32;

/// The audio engine as the server sees it. Stage 2a has the fixture and the null engine; stage 2b adds WASAPI.
pub trait AudioEngine: Send + Sync {
    fn start(&self) {}
    fn status(&self) -> Vec<SlotStatus>;
    fn take_meters(&self) -> MeterSnapshot;
    /// Why the noise suppressor cannot run at all, else `None`.
    fn noise_suppressor_error(&self) -> Option<String> {
        None
    }
    fn set_gains(&self, _gains: &GainTable) {}
    /// A channel's effect chain (game..mic). The engine rebuilds only when the structure changed.
    fn set_chain(&self, _channel: ChannelId, _chain: &Chain) {}
    /// The most recent glitches, oldest first (at most [`GLITCH_LOG_LEN`]).
    fn recent_glitches(&self) -> Vec<GlitchEvent> {
        Vec::new()
    }
    /// Re-read the targets (devices changed or a new selection).
    fn poke(&self) {}
    /// The endpoints the streams should run on; the engine (re)opens streams to match.
    fn set_targets(&self, _targets: &EngineTargets) {}
}

/// Opens nothing; every stream stopped (`--no-audio`).
pub struct NullEngine;

impl AudioEngine for NullEngine {
    fn status(&self) -> Vec<SlotStatus> {
        Slot::ALL
            .iter()
            .map(|&slot| SlotStatus {
                slot,
                device_id: None,
                device_name: None,
                state: StreamState::Stopped,
                error: None,
                sample_rate: 0,
                underruns: 0,
                dropped_frames: 0,
                correction: 1.0,
                fill_ms: None,
                drift_settled: None,
                target_ms: None,
                device_glitches: Some(0),
            })
            .collect()
    }

    fn take_meters(&self) -> MeterSnapshot {
        MeterSnapshot {
            sources: [0.0; 5],
            sends: Some([[0.0; 5]; 2]),
            clip: Some([false; 5]),
            monitor: 0.0,
            stream: 0.0,
            mic_out: 0.0,
            mic: MicMeters::IDLE,
            chains: Default::default(),
        }
    }
}

/// Per-app default render endpoint (Windows IAudioPolicyConfig, persistent per executable), or its in-memory stand-in.
pub trait RoutingStore: Send + Sync {
    /// True when routes live in memory only and Windows is never touched.
    fn simulated(&self) -> bool;
    /// Pins the app's console and multimedia output to the endpoint (None = back to the Windows default).
    fn set(&self, pid: u32, endpoint_id: Option<&str>) -> Result<(), String>;
    fn get(&self, pid: u32) -> Option<String>;
    fn clear_all(&self) -> Result<(), String>;
}

/// In-memory routes for `--fake-routing` (and `--no-audio`): never reads or writes the Windows preferences.
#[derive(Default)]
pub struct SimulatedRouting {
    routes: Mutex<HashMap<u32, String>>,
}

impl RoutingStore for SimulatedRouting {
    fn simulated(&self) -> bool {
        true
    }

    fn set(&self, pid: u32, endpoint_id: Option<&str>) -> Result<(), String> {
        let mut r = self.routes.lock().unwrap_or_else(|e| e.into_inner());
        match endpoint_id {
            Some(id) if !id.is_empty() => {
                r.insert(pid, id.to_string());
            }
            _ => {
                r.remove(&pid);
            }
        }
        Ok(())
    }

    fn get(&self, pid: u32) -> Option<String> {
        self.routes.lock().unwrap_or_else(|e| e.into_inner()).get(&pid).cloned()
    }

    fn clear_all(&self) -> Result<(), String> {
        self.routes.lock().unwrap_or_else(|e| e.into_inner()).clear();
        Ok(())
    }
}

/// What the rename helper reports when it answers a ping.
#[derive(Clone, Debug, PartialEq)]
pub struct HelperInfo {
    pub version: Option<String>,
    pub method: Option<String>,
}

/// One endpoint the helper renamed.
#[derive(Clone, Debug)]
pub struct HelperChange {
    pub endpoint_id: String,
    pub previous_name: String,
    pub name: String,
}

#[derive(Clone, Debug)]
pub enum HelperError {
    /// Not installed, not running or disabled for this instance (503 helper_unavailable).
    Unavailable(String),
    /// The helper answered with an error code (rate_limited, invalid_name, failed, not_renamed, ...).
    Rejected { code: String, message: String },
}

/// The optional rename helper service (on Windows: the named-pipe client in `legato-win`).
pub trait RenameHelper: Send + Sync {
    fn ping(&self) -> Result<HelperInfo, HelperError>;
    fn rename(&self, endpoint_id: &str, name: &str) -> Result<Vec<HelperChange>, HelperError>;
    fn restore(&self, endpoint_id: &str) -> Result<Vec<HelperChange>, HelperError>;
}

/// Never contacts the helper (dev and test instances), so no Windows endpoint can be renamed.
pub struct DisabledHelper {
    reason: String,
}

impl DisabledHelper {
    /// `flag` is the option that disabled it, e.g. "--no-audio".
    pub fn new(flag: &str) -> Self {
        DisabledHelper { reason: format!("disabled for dev instance ({flag}); pass --allow-rename-helper to use the real helper") }
    }

    /// A helper that is unavailable for another reason.
    pub fn unavailable(reason: impl Into<String>) -> Self {
        DisabledHelper { reason: reason.into() }
    }
}

impl RenameHelper for DisabledHelper {
    fn ping(&self) -> Result<HelperInfo, HelperError> {
        Err(HelperError::Unavailable(self.reason.clone()))
    }

    fn rename(&self, _endpoint_id: &str, _name: &str) -> Result<Vec<HelperChange>, HelperError> {
        Err(HelperError::Unavailable(self.reason.clone()))
    }

    fn restore(&self, _endpoint_id: &str) -> Result<Vec<HelperChange>, HelperError> {
        Err(HelperError::Unavailable(self.reason.clone()))
    }
}

/// No endpoints and no sessions: the stand-in when Windows enumeration is unavailable.
pub struct NoDevices;

impl EndpointSource for NoDevices {
    fn endpoints(&self) -> Vec<EndpointInfo> {
        Vec::new()
    }

    fn default_endpoint(&self, _flow: Flow) -> Option<String> {
        None
    }
}

impl SessionSource for NoDevices {
    fn sessions(&self) -> Vec<RawSession> {
        Vec::new()
    }
}

/// Everything the server needs from the platform.
pub struct Platform {
    pub endpoints: Box<dyn EndpointSource>,
    pub sessions: Box<dyn SessionSource>,
    pub engine: Box<dyn AudioEngine>,
    pub routing: Box<dyn RoutingStore>,
    pub helper: Box<dyn RenameHelper>,
}
