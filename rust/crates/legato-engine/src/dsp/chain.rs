//! Effect chains on the audio thread (BEHAVIOUR.md 17.1).
//!
//! The control side ([`ChainControl`]) turns a `legato_core::chain::Chain` into two things: a [`ChainConfig`] (every stage's
//! switch and parameters as one `Copy` value, sent through the triple-buffer mailbox) and, when the structure changes (another
//! stage list, order or type), a newly built [`ChainDsp`] with all its buffers allocated on the control thread, handed over
//! through a lock-free pointer slot ([`SwapSlot`]). The audio side ([`ChainRunner`]) applies parameters to the stages in place,
//! and swaps structures by running the new chain next to the old one until it is warmed up, then crossfading over 15 ms; the old
//! chain goes back through the slot to be freed on the control thread. Nothing on the audio path allocates, locks or frees.

use super::cells::PeakCell;
use super::denoise::{self, NoiseSuppressor};
use super::effects::{DeEsser, Expander, PassFilter, Saturation};
use super::eq::{EqParams, EqProcessor};
use super::mailbox::{mailbox, Reader, Writer};
use super::mic::{Compressor, CompressorParams, InputGain, Limiter, NoiseGate};
use super::{lin_to_db, CHANNELS, MAX_BLOCK};
use legato_core::chain::{self as cchain, EffectType};
use legato_core::eq::FilterType;
use std::ptr;
use std::sync::atomic::{AtomicBool, AtomicPtr, AtomicU32, AtomicU64, AtomicU8, AtomicUsize, Ordering};
use std::sync::Arc;

/// Stages per chain (spec/effects.catalog.json `maxStages`).
pub const MAX_STAGES: usize = 16;
/// Stage and chain switches crossfade over this (BEHAVIOUR.md 7.1).
pub const FADE_MS: f32 = 10.0;
/// Structure changes crossfade from the old to the new chain over this.
pub const SWAP_FADE_MS: f32 = 15.0;
/// Extra warm-up of a new chain beyond its latency, so envelopes settle before it is heard.
pub const SWAP_WARMUP_MS: f32 = 5.0;

/// One stage's parameters as a `Copy` value (the audio thread receives it without allocating).
// The EQ variant is large on purpose: boxing it would allocate on every parameter change.
#[allow(clippy::large_enum_variant)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum StageParams {
    Gain { gain_db: f32 },
    HighPass { frequency_hz: f32, steep: bool },
    LowPass { frequency_hz: f32, steep: bool },
    Denoiser { strength: f32 },
    Gate { threshold_db: f32, hysteresis_db: f32, attack_ms: f32, hold_ms: f32, release_ms: f32, range_db: f32 },
    Expander { threshold_db: f32, ratio: f32, attack_ms: f32, release_ms: f32, range_db: f32 },
    Eq(EqParams),
    Compressor(CompressorParams),
    Limiter { ceiling_db: f32, release_ms: f32 },
    DeEsser { frequency_hz: f32, threshold_db: f32, range_db: f32 },
    Saturation { drive_db: f32, tone_db: f32, mix: f32 },
}

impl StageParams {
    pub fn from_stage(s: &cchain::Stage) -> StageParams {
        let n = |k: &str| s.num(k) as f32;
        match s.ty {
            EffectType::Gain => StageParams::Gain { gain_db: n("gainDb") },
            EffectType::HighPass => StageParams::HighPass { frequency_hz: n("frequencyHz"), steep: n("slope") >= 18.0 },
            EffectType::LowPass => StageParams::LowPass { frequency_hz: n("frequencyHz"), steep: n("slope") >= 18.0 },
            EffectType::Denoiser => StageParams::Denoiser { strength: n("strength") },
            EffectType::Gate => StageParams::Gate {
                threshold_db: n("thresholdDb"),
                hysteresis_db: n("hysteresisDb"),
                attack_ms: n("attackMs"),
                hold_ms: n("holdMs"),
                release_ms: n("releaseMs"),
                range_db: n("rangeDb"),
            },
            EffectType::Expander => StageParams::Expander {
                threshold_db: n("thresholdDb"),
                ratio: n("ratio"),
                attack_ms: n("attackMs"),
                release_ms: n("releaseMs"),
                range_db: n("rangeDb"),
            },
            EffectType::Eq => StageParams::Eq(EqParams::from_values(&s.eq.as_ref().expect("eq stage").values).without_limiter()),
            EffectType::Compressor => StageParams::Compressor(match s.compressor_mode() {
                legato_core::mic::CompressorMode::Simple => CompressorParams::from_amount(s.num("amount")),
                legato_core::mic::CompressorMode::Manual => CompressorParams {
                    threshold_db: n("thresholdDb"),
                    ratio: n("ratio"),
                    attack_ms: n("attackMs"),
                    release_ms: n("releaseMs"),
                    knee_db: n("kneeDb"),
                    makeup_db: n("makeupDb"),
                },
            }),
            EffectType::Limiter => StageParams::Limiter { ceiling_db: n("ceilingDb"), release_ms: n("releaseMs") },
            EffectType::DeEsser => {
                StageParams::DeEsser { frequency_hz: n("frequencyHz"), threshold_db: n("thresholdDb"), range_db: n("rangeDb") }
            }
            EffectType::Saturation => StageParams::Saturation { drive_db: n("driveDb"), tone_db: n("toneDb"), mix: n("mix") },
        }
    }

    pub fn kind(&self) -> EffectType {
        match self {
            StageParams::Gain { .. } => EffectType::Gain,
            StageParams::HighPass { .. } => EffectType::HighPass,
            StageParams::LowPass { .. } => EffectType::LowPass,
            StageParams::Denoiser { .. } => EffectType::Denoiser,
            StageParams::Gate { .. } => EffectType::Gate,
            StageParams::Expander { .. } => EffectType::Expander,
            StageParams::Eq(_) => EffectType::Eq,
            StageParams::Compressor(_) => EffectType::Compressor,
            StageParams::Limiter { .. } => EffectType::Limiter,
            StageParams::DeEsser { .. } => EffectType::DeEsser,
            StageParams::Saturation { .. } => EffectType::Saturation,
        }
    }
}

/// Index of a type (for the meter cells).
pub fn kind_code(t: EffectType) -> u8 {
    EffectType::ALL.iter().position(|&x| x == t).map_or(0, |i| i as u8 + 1)
}

/// The type of a [`kind_code`] (0 = none).
pub fn kind_of(code: u8) -> Option<EffectType> {
    code.checked_sub(1).and_then(|i| EffectType::ALL.get(usize::from(i)).copied())
}

/// A stable 64-bit tag of a stage id (FNV-1a), so meters can be matched to stages without strings on the audio thread.
pub fn stage_uid(id: &str) -> u64 {
    let mut h: u64 = 0xcbf2_9ce4_8422_2325;
    for b in id.bytes() {
        h ^= u64::from(b);
        h = h.wrapping_mul(0x0100_0000_01b3);
    }
    h | 1
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct StageConfig {
    pub uid: u64,
    pub enabled: bool,
    pub params: StageParams,
}

/// Every stage's switch and parameters, plus the chain switch. `gen` names the structure the stages belong to.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct ChainConfig {
    pub gen: u64,
    pub enabled: bool,
    pub count: usize,
    pub stages: [StageConfig; MAX_STAGES],
}

const EMPTY_STAGE: StageConfig = StageConfig { uid: 0, enabled: false, params: StageParams::Gain { gain_db: 0.0 } };

impl ChainConfig {
    /// An empty chain, switched off.
    pub const fn empty() -> Self {
        ChainConfig { gen: 0, enabled: false, count: 0, stages: [EMPTY_STAGE; MAX_STAGES] }
    }

    pub fn from_chain(chain: &cchain::Chain, gen: u64) -> Self {
        let mut c = ChainConfig::empty();
        c.gen = gen;
        c.enabled = chain.enabled;
        for (slot, s) in c.stages.iter_mut().zip(chain.stages.iter().take(MAX_STAGES)) {
            *slot = StageConfig { uid: stage_uid(&s.id), enabled: s.enabled, params: StageParams::from_stage(s) };
            c.count += 1;
        }
        c
    }

    fn structure(&self) -> impl Iterator<Item = (u64, EffectType)> + '_ {
        self.stages[..self.count].iter().map(|s| (s.uid, s.params.kind()))
    }
}

// ---------- the stages ----------

enum StageDsp {
    Gain(InputGain),
    Filter(PassFilter),
    Denoiser(Box<Denoise>),
    Gate(NoiseGate),
    Expander(Expander),
    Eq(Box<EqProcessor>, Option<EqParams>),
    Compressor(Compressor),
    Limiter(Limiter),
    DeEsser(DeEsser),
    Saturation(Saturation),
}

/// RNNoise in a chain: one instance on the mono downmix (the mic), or one per channel on the stereo app channels (left and
/// right denoised independently, so stereo is kept; twice the CPU of the mono case, about 1 to 2 % of one core per channel at
/// 48 kHz).
struct Denoise {
    left: NoiseSuppressor,
    right: Option<(NoiseSuppressor, Box<[f32]>)>,
}

impl Denoise {
    fn new(stereo: bool) -> Denoise {
        Denoise {
            left: NoiseSuppressor::new(),
            right: stereo.then(|| (NoiseSuppressor::new(), vec![0.0; MAX_BLOCK * CHANNELS].into_boxed_slice())),
        }
    }

    fn set_strength(&mut self, s: f32) {
        self.left.strength = s;
        if let Some((r, _)) = &mut self.right {
            r.strength = s;
        }
    }

    fn prepare(&mut self, rate: u32) {
        self.left.prepare(rate);
        if let Some((r, _)) = &mut self.right {
            r.prepare(rate);
        }
    }

    fn reset(&mut self) {
        self.left.reset();
        if let Some((r, _)) = &mut self.right {
            r.reset();
        }
    }

    fn process(&mut self, buf: &mut [f32]) {
        let Some((right, scratch)) = &mut self.right else {
            self.left.process(buf); // mono downmix, written to both channels
            return;
        };
        // Each suppressor downmixes its input, so it gets its channel on both sides: [L L] in place, [R R] in the scratch.
        for (frame, r) in buf.chunks_exact_mut(CHANNELS).zip(scratch.chunks_exact_mut(CHANNELS)) {
            r[0] = frame[1];
            r[1] = frame[1];
            frame[1] = frame[0];
        }
        let n = buf.len();
        self.left.process(buf);
        right.process(&mut scratch[..n]);
        for (frame, r) in buf.chunks_exact_mut(CHANNELS).zip(scratch.chunks_exact(CHANNELS)) {
            frame[1] = r[0];
        }
    }

    fn active(&self) -> bool {
        self.left.active()
    }

    fn voice_probability(&self) -> f32 {
        let l = self.left.voice_probability();
        self.right.as_ref().map_or(l, |(r, _)| l.max(r.voice_probability()))
    }
}

impl StageDsp {
    /// Builds a stage (allocates: control thread only). `stereo`: the source is a stereo app channel (the denoiser then runs
    /// per channel).
    fn new(p: &StageParams, stereo: bool) -> StageDsp {
        let mut s = match p {
            StageParams::Gain { .. } => StageDsp::Gain(InputGain::default()),
            StageParams::HighPass { frequency_hz, steep } => StageDsp::Filter(PassFilter::new(FilterType::HighPass, *frequency_hz, *steep)),
            StageParams::LowPass { frequency_hz, steep } => StageDsp::Filter(PassFilter::new(FilterType::LowPass, *frequency_hz, *steep)),
            StageParams::Denoiser { .. } => StageDsp::Denoiser(Box::new(Denoise::new(stereo))),
            StageParams::Gate { .. } => StageDsp::Gate(NoiseGate::default()),
            StageParams::Expander { .. } => StageDsp::Expander(Expander::default()),
            StageParams::Eq(_) => StageDsp::Eq(Box::default(), None),
            StageParams::Compressor(_) => StageDsp::Compressor(Compressor::default()),
            StageParams::Limiter { .. } => StageDsp::Limiter(Limiter::default()),
            StageParams::DeEsser { .. } => StageDsp::DeEsser(DeEsser::default()),
            StageParams::Saturation { .. } => StageDsp::Saturation(Saturation::default()),
        };
        s.set(p);
        s
    }

    /// New parameters of the same type (no allocation).
    fn set(&mut self, p: &StageParams) {
        match (self, p) {
            (StageDsp::Gain(g), StageParams::Gain { gain_db }) => g.gain_db = *gain_db,
            (StageDsp::Filter(f), StageParams::HighPass { frequency_hz, steep } | StageParams::LowPass { frequency_hz, steep }) => {
                f.frequency_hz = *frequency_hz;
                f.steep = *steep;
            }
            (StageDsp::Denoiser(d), StageParams::Denoiser { strength }) => d.set_strength(*strength),
            (StageDsp::Gate(g), StageParams::Gate { threshold_db, hysteresis_db, attack_ms, hold_ms, release_ms, range_db }) => {
                g.threshold_db = *threshold_db;
                g.hysteresis_db = *hysteresis_db;
                g.attack_ms = *attack_ms;
                g.hold_ms = *hold_ms;
                g.release_ms = *release_ms;
                g.range_db = *range_db;
            }
            (StageDsp::Expander(e), StageParams::Expander { threshold_db, ratio, attack_ms, release_ms, range_db }) => {
                e.threshold_db = *threshold_db;
                e.ratio = *ratio;
                e.attack_ms = *attack_ms;
                e.release_ms = *release_ms;
                e.range_db = *range_db;
            }
            // Same values: no needless crossfade; new values crossfade across one buffer.
            (StageDsp::Eq(e, last), StageParams::Eq(v)) if *last != Some(*v) => {
                e.set(Some(*v));
                *last = Some(*v);
            }
            (StageDsp::Compressor(c), StageParams::Compressor(v)) => c.params = *v,
            (StageDsp::Limiter(l), StageParams::Limiter { ceiling_db, release_ms }) => {
                l.ceiling_db = *ceiling_db;
                l.release_ms = *release_ms;
            }
            (StageDsp::DeEsser(d), StageParams::DeEsser { frequency_hz, threshold_db, range_db }) => {
                d.frequency_hz = *frequency_hz;
                d.threshold_db = *threshold_db;
                d.range_db = *range_db;
            }
            (StageDsp::Saturation(s), StageParams::Saturation { drive_db, tone_db, mix }) => {
                s.drive_db = *drive_db;
                s.tone_db = *tone_db;
                s.mix = *mix;
            }
            _ => {} // a type mismatch cannot happen: the structure (types) only changes with a rebuild
        }
    }

    fn prepare(&mut self, rate: u32) {
        match self {
            StageDsp::Gain(_) => {}
            StageDsp::Filter(f) => f.prepare(rate),
            StageDsp::Denoiser(d) => d.prepare(rate),
            StageDsp::Gate(g) => g.prepare(rate),
            StageDsp::Expander(e) => e.prepare(rate),
            StageDsp::Eq(e, _) => e.prepare(rate),
            StageDsp::Compressor(c) => c.prepare(rate),
            StageDsp::Limiter(l) => l.prepare(rate),
            StageDsp::DeEsser(d) => d.prepare(rate),
            StageDsp::Saturation(s) => s.prepare(rate),
        }
    }

    fn reset(&mut self) {
        match self {
            StageDsp::Gain(g) => g.reset(),
            StageDsp::Filter(f) => f.reset(),
            StageDsp::Denoiser(d) => d.reset(),
            StageDsp::Gate(g) => g.reset(),
            StageDsp::Expander(e) => e.reset(),
            StageDsp::Eq(e, _) => e.reset(),
            StageDsp::Compressor(c) => c.reset(),
            StageDsp::Limiter(l) => l.reset(),
            StageDsp::DeEsser(d) => d.reset(),
            StageDsp::Saturation(s) => s.reset(),
        }
    }

    fn process(&mut self, buf: &mut [f32]) {
        match self {
            StageDsp::Gain(g) => g.process(buf),
            StageDsp::Filter(f) => f.process(buf),
            StageDsp::Denoiser(d) => d.process(buf),
            StageDsp::Gate(g) => g.process(buf),
            StageDsp::Expander(e) => e.process(buf),
            StageDsp::Eq(e, _) => e.process(buf),
            StageDsp::Compressor(c) => c.process(buf),
            StageDsp::Limiter(l) => l.process(buf),
            StageDsp::DeEsser(d) => d.process(buf),
            StageDsp::Saturation(s) => s.process(buf),
        }
    }

    /// Delay in frames at `rate` (only the denoiser has any).
    fn latency_frames(&self, rate: u32) -> usize {
        match self {
            StageDsp::Denoiser(_) if denoise::supports_rate(rate) => {
                (denoise::latency_ms_at(rate) * f64::from(rate) / 1000.0).ceil() as usize
            }
            _ => 0,
        }
    }

    /// Largest gain reduction (dB) in the last block, for the dynamics stages.
    fn reduction_db(&self) -> Option<f32> {
        match self {
            StageDsp::Gate(g) => Some(-lin_to_db(g.min_gain_last_block())),
            StageDsp::Expander(e) => Some(e.max_reduction_db_last_block()),
            StageDsp::Compressor(c) => Some(c.max_reduction_db_last_block()),
            StageDsp::Limiter(l) => Some(l.max_reduction_db_last_block()),
            StageDsp::DeEsser(d) => Some(d.max_reduction_db_last_block()),
            _ => None,
        }
    }

    fn gate_open(&self) -> Option<bool> {
        match self {
            StageDsp::Gate(g) => Some(g.is_open()),
            StageDsp::Expander(e) => Some(e.is_open()),
            _ => None,
        }
    }

    fn voice_probability(&self) -> Option<f32> {
        match self {
            StageDsp::Denoiser(d) if d.active() => Some(d.voice_probability()),
            _ => None,
        }
    }
}

struct Slot {
    uid: u64,
    kind: EffectType,
    dsp: StageDsp,
    want: bool,
    mix: f32,
}

// ---------- meters ----------

/// One stage's meter cells (written by the audio thread, taken by the meter pump).
#[derive(Default)]
pub struct StageMeterCells {
    pub uid: AtomicU64,
    pub kind: AtomicU8,
    pub input: PeakCell,
    pub output: PeakCell,
    pub reduction: PeakCell,
    pub vad: PeakCell,
    pub vad_seen: AtomicBool,
    pub gate_open: AtomicBool,
    pub active: AtomicBool,
}

/// A chain's meter cells: the chain input and output, and one set per stage position.
pub struct ChainMeterCells {
    pub active: AtomicBool,
    pub input: PeakCell,
    pub output: PeakCell,
    pub count: AtomicUsize,
    pub rate: AtomicU32,
    pub stages: [StageMeterCells; MAX_STAGES],
}

impl Default for ChainMeterCells {
    fn default() -> Self {
        ChainMeterCells {
            active: AtomicBool::new(false),
            input: PeakCell::new(),
            output: PeakCell::new(),
            count: AtomicUsize::new(0),
            rate: AtomicU32::new(0),
            stages: Default::default(),
        }
    }
}

impl ChainMeterCells {
    /// Meters since the last take.
    pub fn take(&self) -> legato_platform::ChainMeters {
        let count = self.count.load(Ordering::Relaxed).min(MAX_STAGES);
        let mut m = legato_platform::ChainMeters {
            active: self.active.swap(false, Ordering::Relaxed),
            input: self.input.take(),
            output: self.output.take(),
            count,
            ..Default::default()
        };
        for (i, c) in self.stages.iter().enumerate().take(count) {
            let vad_seen = c.vad_seen.swap(false, Ordering::Relaxed);
            let vad = c.vad.take();
            m.stages[i] = legato_platform::StageMeter {
                uid: c.uid.load(Ordering::Relaxed),
                kind: kind_of(c.kind.load(Ordering::Relaxed)),
                active: c.active.swap(false, Ordering::Relaxed),
                input: c.input.take(),
                output: c.output.take(),
                reduction_db: c.reduction.take(),
                gate_open: c.gate_open.load(Ordering::Relaxed),
                voice_probability: vad_seen.then_some(vad),
            };
        }
        m
    }
}

// ---------- one chain structure ----------

/// A built chain: its stages (in order) with their DSP state and a scratch buffer for stage crossfades.
pub struct ChainDsp {
    gen: u64,
    slots: Vec<Slot>,
    scratch: Box<[f32]>,
    rate: u32,
}

impl ChainDsp {
    /// Builds a chain for a configuration (allocates: control thread only). Every stage starts in its configured state.
    pub fn build(cfg: &ChainConfig, rate_hint: u32, stereo: bool) -> Box<ChainDsp> {
        let slots = cfg.stages[..cfg.count]
            .iter()
            .map(|s| Slot {
                uid: s.uid,
                kind: s.params.kind(),
                dsp: StageDsp::new(&s.params, stereo),
                want: s.enabled,
                mix: if s.enabled { 1.0 } else { 0.0 },
            })
            .collect();
        let mut c = Box::new(ChainDsp { gen: cfg.gen, slots, scratch: vec![0.0; MAX_BLOCK * CHANNELS].into_boxed_slice(), rate: 0 });
        if rate_hint > 0 {
            c.prepare(rate_hint);
        }
        c
    }

    pub fn gen(&self) -> u64 {
        self.gen
    }

    pub fn len(&self) -> usize {
        self.slots.len()
    }

    pub fn is_empty(&self) -> bool {
        self.slots.is_empty()
    }

    fn prepare(&mut self, rate: u32) {
        self.rate = rate;
        for s in &mut self.slots {
            s.dsp.prepare(rate);
            s.dsp.reset();
        }
    }

    fn reset(&mut self) {
        for s in &mut self.slots {
            s.dsp.reset();
        }
    }

    /// Takes the parameters and switches of a configuration of the same structure.
    fn apply(&mut self, cfg: &ChainConfig) {
        for (slot, c) in self.slots.iter_mut().zip(&cfg.stages[..cfg.count]) {
            slot.dsp.set(&c.params);
            slot.want = c.enabled;
        }
    }

    /// Delay of the stages that are on, in frames.
    fn latency_frames(&self, rate: u32) -> usize {
        self.slots.iter().filter(|s| s.want).map(|s| s.dsp.latency_frames(rate)).sum()
    }

    fn fade_frames(&self) -> usize {
        fade_frames(FADE_MS, self.rate)
    }

    /// Runs every stage on `buf` (at most MAX_BLOCK frames), writing the stage meters when `meters` is given.
    fn process(&mut self, buf: &mut [f32], meters: Option<&ChainMeterCells>) {
        let fade = self.fade_frames();
        let n = buf.len();
        for (i, slot) in self.slots.iter_mut().enumerate() {
            let m = meters.map(|m| &m.stages[i]);
            if let Some(m) = m {
                m.uid.store(slot.uid, Ordering::Relaxed);
                m.kind.store(kind_code(slot.kind), Ordering::Relaxed);
                m.input.push_peak(buf);
            }
            let target = if slot.want { 1.0 } else { 0.0 };
            if slot.mix == target {
                if target == 1.0 {
                    slot.dsp.process(buf);
                }
            } else {
                if slot.mix == 0.0 {
                    slot.dsp.reset(); // switching on: fresh state
                }
                let wet = &mut self.scratch[..n];
                wet.copy_from_slice(buf);
                slot.dsp.process(wet);
                slot.mix = crossfade_into(buf, wet, slot.mix, target, fade);
            }
            if let Some(m) = m {
                m.output.push_peak(buf);
                let ran = slot.mix > 0.0 || target > 0.0;
                if ran {
                    m.active.store(true, Ordering::Relaxed);
                }
                if let Some(r) = slot.dsp.reduction_db().filter(|_| ran) {
                    m.reduction.push(r * slot.mix);
                }
                m.gate_open.store(if ran { slot.dsp.gate_open().unwrap_or(true) } else { true }, Ordering::Relaxed);
                if let Some(v) = slot.dsp.voice_probability().filter(|_| ran) {
                    m.vad.push(v.max(1e-6));
                    m.vad_seen.store(true, Ordering::Relaxed);
                }
            }
        }
    }
}

fn fade_frames(ms: f32, rate: u32) -> usize {
    ((ms * 0.001 * if rate > 0 { rate } else { 48000 } as f32) as usize).max(1)
}

/// buf = dry->wet blend with the mix moving from `mix` toward `target`; returns the new mix.
fn crossfade_into(dry_in_out: &mut [f32], wet: &[f32], mut mix: f32, target: f32, fade_frames: usize) -> f32 {
    let up = target > mix;
    let step = 1.0 / fade_frames as f32;
    for f in 0..dry_in_out.len() / CHANNELS {
        // Clamped at the target, which may be reached in the middle of the buffer.
        mix = if up { (mix + step).min(target) } else { (mix - step).max(target) };
        for c in 0..CHANNELS {
            let i = f * CHANNELS + c;
            dry_in_out[i] += (wet[i] - dry_in_out[i]) * mix;
        }
    }
    mix
}

// ---------- the hand-over slot ----------

/// Lock-free hand-over of built chains: `pending` (control to audio) and `retired` (audio back to control, to be freed).
#[derive(Default)]
pub struct SwapSlot {
    pending: AtomicPtr<ChainDsp>,
    retired: AtomicPtr<ChainDsp>,
}

impl SwapSlot {
    /// Offers a new chain; returns the one it displaces (never taken by the audio thread), to be dropped by the caller.
    pub fn offer(&self, c: Box<ChainDsp>) -> Option<Box<ChainDsp>> {
        let old = self.pending.swap(Box::into_raw(c), Ordering::AcqRel);
        // SAFETY: a non-null pointer in `pending` came from Box::into_raw above and was swapped out exactly once, so we own it.
        (!old.is_null()).then(|| unsafe { Box::from_raw(old) })
    }

    /// Audio thread: the newest offered chain, if any.
    fn take_pending(&self) -> Option<Box<ChainDsp>> {
        let p = self.pending.swap(ptr::null_mut(), Ordering::AcqRel);
        // SAFETY: as in `offer`: the pointer came from Box::into_raw and the swap gives it to exactly one taker.
        (!p.is_null()).then(|| unsafe { Box::from_raw(p) })
    }

    /// Audio thread: hands a chain back for freeing. Fails (returning it) while the previous one has not been collected.
    fn retire(&self, c: Box<ChainDsp>) -> Result<(), Box<ChainDsp>> {
        let raw = Box::into_raw(c);
        match self.retired.compare_exchange(ptr::null_mut(), raw, Ordering::AcqRel, Ordering::Acquire) {
            Ok(_) => Ok(()),
            // SAFETY: the exchange failed, so `raw` was not published; we still own it.
            Err(_) => Err(unsafe { Box::from_raw(raw) }),
        }
    }

    /// Control thread: a chain the audio thread has finished with.
    pub fn take_retired(&self) -> Option<Box<ChainDsp>> {
        let p = self.retired.swap(ptr::null_mut(), Ordering::AcqRel);
        // SAFETY: as in `take_pending`.
        (!p.is_null()).then(|| unsafe { Box::from_raw(p) })
    }
}

impl Drop for SwapSlot {
    fn drop(&mut self) {
        drop(self.take_pending());
        drop(self.take_retired());
    }
}

// ---------- control side ----------

/// The control side of one channel's chain: decides between a parameter update and a rebuild, builds off the audio thread,
/// and frees what the audio thread hands back.
pub struct ChainControl {
    config: Writer<ChainConfig>,
    swap: Arc<SwapSlot>,
    meters: Arc<ChainMeterCells>,
    last: ChainConfig,
    gen: u64,
    stereo: bool,
}

impl ChainControl {
    /// Sends a chain. Returns true when its structure changed (a new chain was built and handed over).
    pub fn set(&mut self, chain: &cchain::Chain) -> bool {
        self.collect();
        let mut cfg = ChainConfig::from_chain(chain, self.gen);
        let rebuilt = !cfg.structure().eq(self.last.structure()) || self.gen == 0;
        if rebuilt {
            self.gen += 1;
            cfg.gen = self.gen;
            let built = ChainDsp::build(&cfg, self.meters.rate.load(Ordering::Relaxed), self.stereo);
            drop(self.swap.offer(built)); // a displaced, never-taken chain is freed here
        }
        if rebuilt || cfg != self.last {
            self.config.publish(cfg);
            self.last = cfg;
        }
        rebuilt
    }

    /// Frees a chain the audio thread retired (call now and then; `set` does it too).
    pub fn collect(&self) {
        drop(self.swap.take_retired());
    }

    pub fn meters(&self) -> &Arc<ChainMeterCells> {
        &self.meters
    }
}

// ---------- audio side ----------

/// The audio side of one channel's chain.
pub struct ChainRunner {
    active: Box<ChainDsp>,
    incoming: Option<Box<ChainDsp>>,
    /// A finished chain the control side has not collected yet (kept until the slot is free).
    graveyard: Option<Box<ChainDsp>>,
    warm_left: usize,
    fade_pos: usize,
    fade_len: usize,
    config: Reader<ChainConfig>,
    cfg: ChainConfig,
    swap: Arc<SwapSlot>,
    meters: Arc<ChainMeterCells>,
    global_mix: f32,
    started: bool,
    bypass: Box<[f32]>,
    alt: Box<[f32]>,
    rate: u32,
    swaps: u64,
}

/// A connected control/audio pair for one channel, with an empty chain switched off. `stereo`: a stereo app channel (a
/// denoiser stage then denoises left and right independently; the mic is denoised as a mono downmix).
pub fn chain_pair(stereo: bool) -> (ChainControl, ChainRunner) {
    let (w, r) = mailbox(ChainConfig::empty());
    let swap = Arc::new(SwapSlot::default());
    let meters = Arc::new(ChainMeterCells::default());
    let control = ChainControl { config: w, swap: swap.clone(), meters: meters.clone(), last: ChainConfig::empty(), gen: 0, stereo };
    let runner = ChainRunner {
        active: ChainDsp::build(&ChainConfig::empty(), 0, stereo),
        incoming: None,
        graveyard: None,
        warm_left: 0,
        fade_pos: 0,
        fade_len: 1,
        config: r,
        cfg: ChainConfig::empty(),
        swap,
        meters,
        global_mix: 0.0,
        started: false,
        bypass: vec![0.0; MAX_BLOCK * CHANNELS].into_boxed_slice(),
        alt: vec![0.0; MAX_BLOCK * CHANNELS].into_boxed_slice(),
        rate: 0,
        swaps: 0,
    };
    (control, runner)
}

impl ChainRunner {
    pub fn meters(&self) -> &Arc<ChainMeterCells> {
        &self.meters
    }

    /// Structure changes completed so far (tests).
    pub fn swaps(&self) -> u64 {
        self.swaps
    }

    /// True while an old and a new chain run side by side.
    pub fn transitioning(&self) -> bool {
        self.incoming.is_some()
    }

    /// Processes interleaved stereo in place (any length; longer buffers go in pieces of MAX_BLOCK frames). Never allocates.
    pub fn process(&mut self, buf: &mut [f32], rate: u32) {
        for block in buf.chunks_mut(MAX_BLOCK * CHANNELS) {
            self.block(block, rate);
        }
    }

    fn block(&mut self, buf: &mut [f32], rate: u32) {
        if buf.is_empty() {
            return;
        }
        if let Some(cfg) = self.config.fetch_fresh() {
            self.cfg = cfg;
        }
        if let Some(g) = self.graveyard.take() {
            if let Err(g) = self.swap.retire(g) {
                self.graveyard = Some(g);
            }
        }
        if rate != self.rate {
            self.rate = rate;
            self.meters.rate.store(rate, Ordering::Relaxed);
            self.active.prepare(rate);
            if let Some(c) = &mut self.incoming {
                c.prepare(rate);
            }
        }
        if self.incoming.is_none() && self.graveyard.is_none() {
            if let Some(mut next) = self.swap.take_pending() {
                // The newest parameters first, then a fresh start at this rate (ramps begin at their targets).
                if next.gen == self.cfg.gen {
                    next.apply(&self.cfg);
                }
                next.prepare(rate);
                let silent = !self.started || (self.global_mix == 0.0 && !self.cfg.enabled);
                if !self.started {
                    // The first chain starts in its configured state, without a fade-in.
                    self.global_mix = if self.cfg.enabled { 1.0 } else { 0.0 };
                }
                if silent {
                    // Nothing of the old chain is audible: take the new one at once.
                    let old = std::mem::replace(&mut self.active, next);
                    self.retire(old);
                    self.swaps += 1;
                } else {
                    self.warm_left = next.latency_frames(rate) + fade_frames(SWAP_WARMUP_MS, rate);
                    self.fade_pos = 0;
                    self.fade_len = fade_frames(SWAP_FADE_MS, rate);
                    self.incoming = Some(next);
                }
            }
        }
        if self.active.gen == self.cfg.gen {
            self.active.apply(&self.cfg);
        }
        if let Some(c) = &mut self.incoming {
            if c.gen == self.cfg.gen {
                c.apply(&self.cfg);
            }
        }
        self.started = true;
        let meters = self.meters.clone();
        let m = &*meters;
        m.count.store(self.active.len(), Ordering::Relaxed);
        m.input.push_peak(buf);
        let global_target = if self.cfg.enabled { 1.0 } else { 0.0 };
        if self.global_mix == 0.0 && global_target == 0.0 {
            // Fully bypassed: untouched audio, no CPU spent on the stages.
            m.output.push_peak(buf);
            return;
        }
        if self.global_mix == 0.0 {
            self.active.reset(); // back from bypass: fresh state
            if let Some(c) = &mut self.incoming {
                c.reset();
            }
        }
        m.active.store(true, Ordering::Relaxed);
        let n = buf.len();
        let fading = self.global_mix != global_target;
        if fading {
            self.bypass[..n].copy_from_slice(buf);
        }
        if self.incoming.is_some() {
            self.alt[..n].copy_from_slice(buf);
        }
        self.active.process(buf, Some(m));
        if let Some(next) = &mut self.incoming {
            let alt = &mut self.alt[..n];
            next.process(alt, None);
            for f in 0..n / CHANNELS {
                if self.warm_left > 0 {
                    self.warm_left -= 1;
                    continue;
                }
                self.fade_pos = (self.fade_pos + 1).min(self.fade_len);
                let t = self.fade_pos as f32 / self.fade_len as f32;
                for c in 0..CHANNELS {
                    let i = f * CHANNELS + c;
                    buf[i] += (alt[i] - buf[i]) * t;
                }
            }
            if self.warm_left == 0 && self.fade_pos >= self.fade_len {
                let next = self.incoming.take().expect("incoming");
                let old = std::mem::replace(&mut self.active, next);
                self.retire(old);
                self.swaps += 1;
            }
        }
        if fading {
            self.global_mix = crossfade_global(&self.bypass[..n], buf, self.global_mix, global_target, fade_frames(FADE_MS, rate));
        }
        // Last line of defence: never let NaN/Inf out.
        if buf.iter().any(|s| !s.is_finite()) {
            buf.fill(0.0);
            self.active.reset();
            if let Some(c) = &mut self.incoming {
                c.reset();
            }
        }
        m.output.push_peak(buf);
    }

    fn retire(&mut self, old: Box<ChainDsp>) {
        if let Err(old) = self.swap.retire(old) {
            self.graveyard = Some(old);
        }
    }
}

/// processed = blend of bypass (unprocessed) and processed with the global mix ramping toward target.
fn crossfade_global(bypass: &[f32], processed: &mut [f32], mut mix: f32, target: f32, fade_frames: usize) -> f32 {
    let up = target > mix;
    let step = 1.0 / fade_frames as f32;
    for f in 0..processed.len() / CHANNELS {
        mix = if up { (mix + step).min(target) } else { (mix - step).max(target) };
        for c in 0..CHANNELS {
            let i = f * CHANNELS + c;
            processed[i] = bypass[i] + (processed[i] - bypass[i]) * mix;
        }
    }
    mix
}

/// Control and audio side in one value, for offline use (tests, renders): `configure` hands over at once and the next
/// `process` picks it up.
pub struct Chain {
    pub control: ChainControl,
    pub runner: ChainRunner,
}

impl Default for Chain {
    fn default() -> Self {
        Self::new()
    }
}

impl Chain {
    /// A mic-style chain (the denoiser works on the mono downmix).
    pub fn new() -> Self {
        let (control, runner) = chain_pair(false);
        Chain { control, runner }
    }

    /// An app-channel chain (the denoiser keeps stereo).
    pub fn stereo() -> Self {
        let (control, runner) = chain_pair(true);
        Chain { control, runner }
    }

    /// Sends a chain (returns whether its structure changed).
    pub fn configure(&mut self, chain: &cchain::Chain) -> bool {
        self.control.set(chain)
    }

    pub fn process(&mut self, buf: &mut [f32], rate: u32) {
        self.runner.process(buf, rate);
    }

    pub fn take_meters(&self) -> legato_platform::ChainMeters {
        self.runner.meters.take()
    }

    pub fn sample_rate(&self) -> u32 {
        self.runner.rate
    }
}
