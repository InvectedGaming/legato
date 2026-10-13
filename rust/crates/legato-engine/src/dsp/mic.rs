//! The mic chain (BEHAVIOUR.md 7): input gain -> high-pass -> noise suppression -> gate -> EQ -> compressor -> limiter.
//!
//! Detectors are linked across the two channels. Parameter changes only move targets (gains ramp, envelopes keep their
//! state); switching a stage or the whole chain on or off crossfades processed and unprocessed audio over 10 ms. The chain
//! never allocates in [`MicChain::process`] and replaces any non-finite output with silence (resetting every stage), so a
//! NaN never reaches the cable. Port of the .NET `MicChain` and `MicEffects`.

use super::cells::PeakCell;
use super::denoise::NoiseSuppressor;
use super::eq::{EqParams, EqProcessor};
use super::{coef, db_to_lin, flush, flush64, frame_peak, lin_to_db, CHANNELS, MAX_BLOCK};
use legato_core::eq::EqValues;
use legato_core::mic::{CompressorMode, MicProcessing};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::Arc;

pub const FADE_MS: f32 = 10.0;

/// Input gain (trim) with a per-buffer linear ramp.
pub struct InputGain {
    current: f32,
    pub gain_db: f32,
}

impl Default for InputGain {
    fn default() -> Self {
        InputGain { current: 1.0, gain_db: 0.0 }
    }
}

impl InputGain {
    pub fn reset(&mut self) {
        self.current = db_to_lin(self.gain_db);
    }

    pub fn process(&mut self, buf: &mut [f32]) {
        let target = db_to_lin(self.gain_db);
        let frames = buf.len() / CHANNELS;
        if frames == 0 {
            return;
        }
        let mut g = self.current;
        let step = (target - g) / frames as f32;
        for f in 0..frames {
            g += step;
            buf[f * 2] *= g;
            buf[f * 2 + 1] *= g;
        }
        self.current = target;
    }
}

/// 2nd-order Butterworth high-pass (12 dB/octave, RBJ, TDF-II); a new cutoff swaps coefficients at a buffer boundary.
pub struct HighPass {
    z1: [f64; CHANNELS],
    z2: [f64; CHANNELS],
    rate: u32,
    designed_hz: f32,
    designed_rate: u32,
    c: [f64; 5],
    pub frequency_hz: f32,
}

impl Default for HighPass {
    fn default() -> Self {
        HighPass {
            z1: [0.0; 2],
            z2: [0.0; 2],
            rate: 48000,
            designed_hz: -1.0,
            designed_rate: 0,
            c: [1.0, 0.0, 0.0, 0.0, 0.0],
            frequency_hz: 80.0,
        }
    }
}

impl HighPass {
    pub fn prepare(&mut self, rate: u32) {
        self.rate = if rate > 0 { rate } else { 48000 };
        self.design();
    }

    pub fn reset(&mut self) {
        self.z1 = [0.0; 2];
        self.z2 = [0.0; 2];
    }

    fn design(&mut self) {
        let rate = f64::from(self.rate);
        let fc = f64::from(self.frequency_hz.clamp(1.0, self.rate as f32 * 0.45));
        let w0 = 2.0 * std::f64::consts::PI * fc / rate;
        let cs = w0.cos();
        let alpha = w0.sin() / (2.0 * 0.5f64.sqrt()); // Q = 1/sqrt(2): Butterworth
        let a0 = 1.0 + alpha;
        self.c = [(1.0 + cs) / 2.0 / a0, -(1.0 + cs) / a0, (1.0 + cs) / 2.0 / a0, -2.0 * cs / a0, (1.0 - alpha) / a0];
        self.designed_hz = self.frequency_hz;
        self.designed_rate = self.rate;
    }

    pub fn process(&mut self, buf: &mut [f32]) {
        if self.designed_hz != self.frequency_hz || self.designed_rate != self.rate {
            self.design();
        }
        let [b0, b1, b2, a1, a2] = self.c;
        let frames = buf.len() / CHANNELS;
        for c in 0..CHANNELS {
            let (mut z1, mut z2) = (self.z1[c], self.z2[c]);
            for f in 0..frames {
                let i = f * CHANNELS + c;
                let x = f64::from(buf[i]);
                let y = b0 * x + z1;
                z1 = b1 * x - a1 * y + z2;
                z2 = b2 * x - a2 * y;
                buf[i] = y as f32;
            }
            self.z1[c] = flush64(z1);
            self.z2[c] = flush64(z2);
        }
    }
}

/// Noise gate with hysteresis and hold (BEHAVIOUR.md 7.2).
pub struct NoiseGate {
    rate: u32,
    env: f32,
    gain: f32,
    hold_left: i64,
    open: bool,
    min_gain_last_block: f32,
    pub threshold_db: f32,
    pub hysteresis_db: f32,
    pub attack_ms: f32,
    pub hold_ms: f32,
    pub release_ms: f32,
    pub range_db: f32,
}

/// Envelope decay of the gate's level detector.
pub const GATE_DETECTOR_RELEASE_MS: f32 = 20.0;

impl Default for NoiseGate {
    fn default() -> Self {
        NoiseGate {
            rate: 48000,
            env: 0.0,
            gain: 1.0,
            hold_left: 0,
            open: false,
            min_gain_last_block: 1.0,
            threshold_db: -50.0,
            hysteresis_db: 6.0,
            attack_ms: 1.0,
            hold_ms: 100.0,
            release_ms: 150.0,
            range_db: -60.0,
        }
    }
}

impl NoiseGate {
    pub fn prepare(&mut self, rate: u32) {
        self.rate = if rate > 0 { rate } else { 48000 };
    }

    pub fn reset(&mut self) {
        self.env = 0.0;
        self.gain = 1.0;
        self.hold_left = 0;
        self.open = false;
        self.min_gain_last_block = 1.0;
    }

    pub fn is_open(&self) -> bool {
        self.open
    }

    pub fn current_gain(&self) -> f32 {
        self.gain
    }

    pub fn min_gain_last_block(&self) -> f32 {
        self.min_gain_last_block
    }

    pub fn process(&mut self, buf: &mut [f32]) {
        let open_lin = db_to_lin(self.threshold_db);
        let close_lin = db_to_lin(self.threshold_db - self.hysteresis_db.max(0.0));
        let floor = if self.range_db <= -90.0 { 0.0 } else { db_to_lin(self.range_db.min(0.0)) };
        let det_rel = coef(GATE_DETECTOR_RELEASE_MS, self.rate);
        let att = coef(self.attack_ms, self.rate);
        let rel = coef(self.release_ms, self.rate);
        let hold = (self.hold_ms.max(0.0) * 0.001 * self.rate as f32) as i64;
        let frames = buf.len() / CHANNELS;
        let mut min_gain = 1f32;
        let (mut env, mut g, mut open, mut hold_left) = (self.env, self.gain, self.open, self.hold_left);
        for f in 0..frames {
            let o = f * CHANNELS;
            let peak = frame_peak(buf, o);
            env = if peak > env { peak } else { peak + (env - peak) * det_rel };
            if env >= open_lin {
                open = true;
                hold_left = hold;
            } else if open && env < close_lin {
                if hold_left > 0 {
                    hold_left -= 1;
                } else {
                    open = false;
                }
            } else if open {
                hold_left = hold; // between the thresholds: stay open, keep the hold armed
            }
            let target = if open { 1.0 } else { floor };
            g = target + (g - target) * if target > g { att } else { rel };
            if g < min_gain {
                min_gain = g;
            }
            buf[o] *= g;
            buf[o + 1] *= g;
        }
        self.env = flush(env);
        self.gain = flush(g);
        self.open = open;
        self.hold_left = hold_left;
        self.min_gain_last_block = min_gain;
    }
}

/// Compressor parameters in effect (manual values, or the ones derived from the amount).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct CompressorParams {
    pub threshold_db: f32,
    pub ratio: f32,
    pub attack_ms: f32,
    pub release_ms: f32,
    pub knee_db: f32,
    pub makeup_db: f32,
}

impl CompressorParams {
    /// The one-knob simple mode (spec/compressor-amount.json).
    pub fn from_amount(amount: f64) -> Self {
        let e = legato_core::num::compressor_simple(amount);
        CompressorParams {
            threshold_db: e.threshold_db as f32,
            ratio: e.ratio as f32,
            attack_ms: e.attack_ms as f32,
            release_ms: e.release_ms as f32,
            knee_db: e.knee_db as f32,
            makeup_db: e.makeup_db as f32,
        }
    }

    /// Output level (dB) for a steady input level (soft knee, before makeup).
    pub fn static_curve(&self, in_db: f32) -> f32 {
        let t = self.threshold_db;
        let r = self.ratio.max(1.0);
        let w = self.knee_db.max(0.0);
        let d = in_db - t;
        if 2.0 * d < -w {
            return in_db;
        }
        if w > 0.0 && 2.0 * d.abs() <= w {
            let k = d + w / 2.0;
            return in_db + (1.0 / r - 1.0) * k * k / (2.0 * w);
        }
        t + d / r
    }
}

/// Feed-forward compressor: linked peak detection, soft-knee gain computer in dB, attack/release smoothing of the gain in the
/// log domain, then makeup gain ramped across a buffer.
pub struct Compressor {
    rate: u32,
    gr_db: f32,
    makeup: f32,
    max_reduction_last_block: f32,
    pub params: CompressorParams,
}

impl Default for Compressor {
    fn default() -> Self {
        Compressor { rate: 48000, gr_db: 0.0, makeup: 1.0, max_reduction_last_block: 0.0, params: CompressorParams::from_amount(50.0) }
    }
}

impl Compressor {
    pub fn prepare(&mut self, rate: u32) {
        self.rate = if rate > 0 { rate } else { 48000 };
    }

    pub fn reset(&mut self) {
        self.gr_db = 0.0;
        self.makeup = db_to_lin(self.params.makeup_db);
        self.max_reduction_last_block = 0.0;
    }

    /// Largest gain reduction (positive dB) during the last `process`.
    pub fn max_reduction_db_last_block(&self) -> f32 {
        self.max_reduction_last_block
    }

    pub fn process(&mut self, buf: &mut [f32]) {
        let p = self.params;
        let att = coef(p.attack_ms, self.rate);
        let rel = coef(p.release_ms, self.rate);
        let frames = buf.len() / CHANNELS;
        if frames == 0 {
            return;
        }
        let makeup_target = db_to_lin(p.makeup_db);
        let mut mk = self.makeup;
        let mk_step = (makeup_target - mk) / frames as f32;
        let mut gr = self.gr_db;
        let mut max_red = 0f32;
        for f in 0..frames {
            let o = f * CHANNELS;
            let in_db = lin_to_db(frame_peak(buf, o));
            let gc = p.static_curve(in_db) - in_db; // <= 0
            gr = if gc < gr { gc + (gr - gc) * att } else { gc + (gr - gc) * rel };
            if -gr > max_red {
                max_red = -gr;
            }
            mk += mk_step;
            let g = db_to_lin(gr) * mk;
            buf[o] *= g;
            buf[o + 1] *= g;
        }
        self.gr_db = flush(gr);
        self.makeup = makeup_target;
        self.max_reduction_last_block = max_red;
    }
}

/// Output limiter: instant attack (no look-ahead, no latency), smooth release, and a final clamp to the ceiling.
pub struct Limiter {
    rate: u32,
    gain: f32,
    max_reduction_last_block: f32,
    pub ceiling_db: f32,
    pub release_ms: f32,
}

impl Default for Limiter {
    fn default() -> Self {
        Limiter { rate: 48000, gain: 1.0, max_reduction_last_block: 0.0, ceiling_db: -1.0, release_ms: 50.0 }
    }
}

impl Limiter {
    pub fn prepare(&mut self, rate: u32) {
        self.rate = if rate > 0 { rate } else { 48000 };
    }

    pub fn reset(&mut self) {
        self.gain = 1.0;
        self.max_reduction_last_block = 0.0;
    }

    pub fn max_reduction_db_last_block(&self) -> f32 {
        self.max_reduction_last_block
    }

    pub fn process(&mut self, buf: &mut [f32]) {
        let ceiling = db_to_lin(self.ceiling_db.min(0.0));
        let rel = coef(self.release_ms, self.rate);
        let frames = buf.len() / CHANNELS;
        let mut g = self.gain;
        let mut min_g = 1f32;
        for f in 0..frames {
            let o = f * CHANNELS;
            let peak = frame_peak(buf, o);
            let need = if peak > ceiling { ceiling / peak } else { 1.0 };
            g = 1.0 + (g - 1.0) * rel; // release toward unity
            if need < g {
                g = need; // instant attack
            }
            if g < min_g {
                min_g = g;
            }
            for c in 0..CHANNELS {
                buf[o + c] = (buf[o + c] * g).clamp(-ceiling, ceiling);
            }
        }
        self.gain = flush(g - 1.0) + 1.0;
        self.max_reduction_last_block = if min_g < 1.0 { -lin_to_db(min_g) } else { 0.0 };
    }
}

/// The chain's parameters as one `Copy` snapshot for the audio thread (the `effective` compressor values of BEHAVIOUR.md 7.3).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct MicChainConfig {
    pub enabled: bool,
    pub input_gain_enabled: bool,
    pub input_gain_db: f32,
    pub high_pass_enabled: bool,
    pub high_pass_hz: f32,
    pub noise_suppression_enabled: bool,
    pub noise_suppression_strength: f32,
    pub gate_enabled: bool,
    pub gate_threshold_db: f32,
    pub gate_hysteresis_db: f32,
    pub gate_attack_ms: f32,
    pub gate_hold_ms: f32,
    pub gate_release_ms: f32,
    pub gate_range_db: f32,
    pub compressor_enabled: bool,
    pub compressor: CompressorParams,
    pub limiter_enabled: bool,
    pub limiter_ceiling_db: f32,
    pub limiter_release_ms: f32,
    /// Mic EQ (its `enabled` is the stage switch; its limiter is ignored). None = EQ stage off.
    pub eq: Option<EqParams>,
}

impl MicChainConfig {
    pub fn from_settings(s: &MicProcessing, eq: Option<&EqValues>) -> Self {
        let c = &s.compressor;
        let comp = if c.mode == CompressorMode::Simple {
            CompressorParams::from_amount(c.amount)
        } else {
            CompressorParams {
                threshold_db: c.threshold_db as f32,
                ratio: c.ratio as f32,
                attack_ms: c.attack_ms as f32,
                release_ms: c.release_ms as f32,
                knee_db: c.knee_db as f32,
                makeup_db: c.makeup_db as f32,
            }
        };
        let g = &s.gate;
        MicChainConfig {
            enabled: s.enabled,
            input_gain_enabled: s.input_gain.enabled,
            input_gain_db: s.input_gain.gain_db as f32,
            high_pass_enabled: s.high_pass.enabled,
            high_pass_hz: s.high_pass.frequency_hz as f32,
            noise_suppression_enabled: s.noise_suppression.enabled,
            noise_suppression_strength: s.noise_suppression.strength as f32,
            gate_enabled: g.enabled,
            gate_threshold_db: g.threshold_db as f32,
            gate_hysteresis_db: g.hysteresis_db as f32,
            gate_attack_ms: g.attack_ms as f32,
            gate_hold_ms: g.hold_ms as f32,
            gate_release_ms: g.release_ms as f32,
            gate_range_db: g.range_db as f32,
            compressor_enabled: c.enabled,
            compressor: comp,
            limiter_enabled: s.limiter.enabled,
            limiter_ceiling_db: s.limiter.ceiling_db as f32,
            limiter_release_ms: s.limiter.release_ms as f32,
            eq: eq.map(|v| EqParams::from_values(v).without_limiter()),
        }
    }

    /// The default settings (chain off).
    pub fn off() -> Self {
        Self::from_settings(&MicProcessing::default(), None)
    }

    pub fn eq_enabled(&self) -> bool {
        self.eq.is_some_and(|e| e.enabled)
    }
}

/// Mic-processing meters, written by the mic capture thread and taken by the meter pump.
pub struct MicMeterCells {
    pub input: PeakCell,
    pub output: PeakCell,
    pub gate_reduction: PeakCell,
    pub compressor_reduction: PeakCell,
    pub limiter_reduction: PeakCell,
    pub vad: PeakCell,
    pub gate_open: AtomicBool,
    pub active: AtomicBool,
    pub vad_seen: AtomicBool,
    pub rate: AtomicU32,
}

impl Default for MicMeterCells {
    fn default() -> Self {
        MicMeterCells {
            input: PeakCell::new(),
            output: PeakCell::new(),
            gate_reduction: PeakCell::new(),
            compressor_reduction: PeakCell::new(),
            limiter_reduction: PeakCell::new(),
            vad: PeakCell::new(),
            gate_open: AtomicBool::new(true),
            active: AtomicBool::new(false),
            vad_seen: AtomicBool::new(false),
            rate: AtomicU32::new(0),
        }
    }
}

impl MicMeterCells {
    /// Meters since the last take.
    pub fn take(&self) -> legato_platform::MicMeters {
        let active = self.active.swap(false, Ordering::Relaxed);
        let vad_seen = self.vad_seen.swap(false, Ordering::Relaxed);
        let vad = self.vad.take();
        legato_platform::MicMeters {
            active,
            input: self.input.take(),
            output: self.output.take(),
            gate_open: self.gate_open.load(Ordering::Relaxed),
            gate_reduction_db: self.gate_reduction.take(),
            compressor_reduction_db: self.compressor_reduction.take(),
            limiter_reduction_db: self.limiter_reduction.take(),
            voice_probability: vad_seen.then_some(vad),
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Stage {
    InputGain,
    HighPass,
    Denoise,
    Gate,
    Eq,
    Compressor,
    Limiter,
}

const STAGES: [Stage; 7] = [Stage::InputGain, Stage::HighPass, Stage::Denoise, Stage::Gate, Stage::Eq, Stage::Compressor, Stage::Limiter];

#[derive(Clone, Copy, Default)]
struct Slot {
    want: bool,
    mix: f32,
}

pub struct MicChain {
    input_gain: InputGain,
    high_pass: HighPass,
    denoise: NoiseSuppressor,
    gate: NoiseGate,
    eq: EqProcessor,
    comp: Compressor,
    limiter: Limiter,
    slots: [Slot; 7],
    config: MicChainConfig,
    applied: bool,
    ever_applied: bool,
    eq_source: Option<EqParams>,
    bypass: Box<[f32]>,
    scratch: Box<[f32]>,
    global_mix: f32,
    rate: u32,
    meters: Arc<MicMeterCells>,
}

impl Default for MicChain {
    fn default() -> Self {
        Self::new()
    }
}

impl MicChain {
    pub fn new() -> Self {
        Self::with_meters(Arc::new(MicMeterCells::default()))
    }

    pub fn with_meters(meters: Arc<MicMeterCells>) -> Self {
        MicChain {
            input_gain: InputGain::default(),
            high_pass: HighPass::default(),
            denoise: NoiseSuppressor::new(),
            gate: NoiseGate::default(),
            eq: EqProcessor::new(),
            comp: Compressor::default(),
            limiter: Limiter::default(),
            slots: [Slot::default(); 7],
            config: MicChainConfig::off(),
            applied: false,
            ever_applied: false,
            eq_source: None,
            bypass: vec![0.0; MAX_BLOCK * CHANNELS].into_boxed_slice(),
            scratch: vec![0.0; MAX_BLOCK * CHANNELS].into_boxed_slice(),
            global_mix: 0.0,
            rate: 0,
            meters,
        }
    }

    pub fn meters(&self) -> Arc<MicMeterCells> {
        self.meters.clone()
    }

    /// Sample rate of the last processed buffer (0 = none yet).
    pub fn sample_rate(&self) -> u32 {
        self.rate
    }

    /// A new parameter snapshot, applied at the next `process`.
    pub fn configure(&mut self, config: MicChainConfig) {
        self.config = config;
        self.applied = false;
    }

    /// Meters since the last call (tests and the offline graph; the engine reads the shared cells).
    pub fn take_meters(&self) -> legato_platform::MicMeters {
        self.meters.take()
    }

    /// Processes interleaved stereo in place (any length; longer buffers go in pieces of MAX_BLOCK frames).
    pub fn process(&mut self, buf: &mut [f32], rate: u32) {
        for block in buf.chunks_mut(MAX_BLOCK * CHANNELS) {
            self.process_block(block, rate);
        }
    }

    fn process_block(&mut self, buf: &mut [f32], rate: u32) {
        if buf.is_empty() {
            return;
        }
        if !self.applied {
            self.apply(!self.ever_applied);
        }
        if rate != self.rate {
            self.prepare(rate); // after apply, so reset starts ramps at the configured values
        }
        let global_target = if self.config.enabled { 1.0 } else { 0.0 };
        if self.global_mix == 0.0 && global_target == 0.0 {
            // Fully bypassed: untouched audio, no CPU spent on the stages.
            let m = &*self.meters;
            m.input.push_peak(buf);
            m.output.push_peak(buf);
            m.gate_open.store(true, Ordering::Relaxed);
            return;
        }
        if self.global_mix == 0.0 {
            self.reset_stages(); // back from bypass: fresh state
        }
        self.meters.active.store(true, Ordering::Relaxed);
        let fading = self.global_mix != global_target;
        let n = buf.len();
        if fading {
            self.bypass[..n].copy_from_slice(buf);
        }
        for stage in STAGES {
            self.run_slot(stage, buf);
            let mix = self.slots[stage as usize].mix;
            let m = &*self.meters;
            match stage {
                Stage::InputGain => m.input.push_peak(buf),
                Stage::Denoise if mix > 0.0 && self.denoise.active() => {
                    m.vad.push(self.denoise.voice_probability().max(1e-6));
                    m.vad_seen.store(true, Ordering::Relaxed);
                }
                Stage::Gate => {
                    if mix > 0.0 {
                        m.gate_reduction.push(-lin_to_db(self.gate.min_gain_last_block()) * mix);
                        m.gate_open.store(self.gate.is_open(), Ordering::Relaxed);
                    } else {
                        m.gate_open.store(true, Ordering::Relaxed);
                    }
                }
                Stage::Compressor if mix > 0.0 => m.compressor_reduction.push(self.comp.max_reduction_db_last_block() * mix),
                Stage::Limiter if mix > 0.0 => m.limiter_reduction.push(self.limiter.max_reduction_db_last_block() * mix),
                _ => {}
            }
        }
        if fading {
            self.global_mix = crossfade(&self.bypass[..n], buf, self.global_mix, global_target, self.fade_frames());
        }
        // Last line of defence: never let NaN/Inf out.
        if buf.iter().any(|s| !s.is_finite()) {
            buf.fill(0.0);
            self.reset_stages();
        }
        self.meters.output.push_peak(buf);
    }

    fn prepare(&mut self, rate: u32) {
        self.rate = rate;
        self.meters.rate.store(rate, Ordering::Relaxed);
        self.high_pass.prepare(rate);
        self.denoise.prepare(rate);
        self.gate.prepare(rate);
        self.eq.prepare(rate);
        self.comp.prepare(rate);
        self.limiter.prepare(rate);
        self.reset_stages();
    }

    fn reset_stages(&mut self) {
        for s in STAGES {
            self.reset_stage(s);
        }
    }

    fn reset_stage(&mut self, s: Stage) {
        match s {
            Stage::InputGain => self.input_gain.reset(),
            Stage::HighPass => self.high_pass.reset(),
            Stage::Denoise => self.denoise.reset(),
            Stage::Gate => self.gate.reset(),
            Stage::Eq => self.eq.reset(),
            Stage::Compressor => self.comp.reset(),
            Stage::Limiter => self.limiter.reset(),
        }
    }

    fn process_stage(&mut self, s: Stage, buf: &mut [f32]) {
        match s {
            Stage::InputGain => self.input_gain.process(buf),
            Stage::HighPass => self.high_pass.process(buf),
            Stage::Denoise => self.denoise.process(buf),
            Stage::Gate => self.gate.process(buf),
            Stage::Eq => self.eq.process(buf),
            Stage::Compressor => self.comp.process(buf),
            Stage::Limiter => self.limiter.process(buf),
        }
    }

    fn apply(&mut self, first: bool) {
        let c = self.config;
        self.input_gain.gain_db = c.input_gain_db;
        self.high_pass.frequency_hz = c.high_pass_hz;
        self.denoise.strength = c.noise_suppression_strength;
        self.gate.threshold_db = c.gate_threshold_db;
        self.gate.hysteresis_db = c.gate_hysteresis_db;
        self.gate.attack_ms = c.gate_attack_ms;
        self.gate.hold_ms = c.gate_hold_ms;
        self.gate.release_ms = c.gate_release_ms;
        self.gate.range_db = c.gate_range_db;
        self.comp.params = c.compressor;
        self.limiter.ceiling_db = c.limiter_ceiling_db;
        self.limiter.release_ms = c.limiter_release_ms;
        // New EQ values make the EQ crossfade to the new curve over one buffer (same values = no change).
        let eq = c.eq.map(EqParams::without_limiter);
        if eq != self.eq_source || first {
            self.eq_source = eq;
            self.eq.set(eq);
        }
        let wants = [
            c.input_gain_enabled,
            c.high_pass_enabled,
            c.noise_suppression_enabled,
            c.gate_enabled,
            c.eq_enabled(),
            c.compressor_enabled,
            c.limiter_enabled,
        ];
        for (slot, want) in self.slots.iter_mut().zip(wants) {
            slot.want = want;
            if first {
                // First config: every stage starts in its wanted state, no fade-in from nothing.
                slot.mix = if want { 1.0 } else { 0.0 };
            }
        }
        if first {
            self.global_mix = if c.enabled { 1.0 } else { 0.0 };
        }
        self.applied = true;
        self.ever_applied = true;
    }

    fn fade_frames(&self) -> usize {
        ((FADE_MS * 0.001 * if self.rate > 0 { self.rate } else { 48000 } as f32) as usize).max(1)
    }

    fn run_slot(&mut self, s: Stage, buf: &mut [f32]) {
        let slot = self.slots[s as usize];
        let target = if slot.want { 1.0 } else { 0.0 };
        if slot.mix == target {
            if target == 1.0 {
                self.process_stage(s, buf);
            }
            return;
        }
        if slot.mix == 0.0 {
            self.reset_stage(s); // switching on: fresh state
        }
        let n = buf.len();
        let mut wet = std::mem::take(&mut self.scratch);
        wet[..n].copy_from_slice(buf);
        self.process_stage(s, &mut wet[..n]);
        // buf holds the dry signal; blend toward the processed one (or back).
        let fade = self.fade_frames();
        self.slots[s as usize].mix = crossfade_into(buf, &wet[..n], slot.mix, target, fade);
        self.scratch = wet;
    }
}

/// buf = dry->wet blend with the mix moving from `mix` toward `target`; returns the new mix.
fn crossfade_into(dry_in_out: &mut [f32], wet: &[f32], mut mix: f32, target: f32, fade_frames: usize) -> f32 {
    let step = 1.0 / fade_frames as f32 * if target > mix { 1.0 } else { -1.0 };
    for f in 0..dry_in_out.len() / CHANNELS {
        mix = if target > mix { target.min(mix + step) } else { target.max(mix + step) };
        for c in 0..CHANNELS {
            let i = f * CHANNELS + c;
            dry_in_out[i] += (wet[i] - dry_in_out[i]) * mix;
        }
    }
    mix
}

/// processed = blend of bypass (unprocessed) and processed with the global mix ramping toward target.
fn crossfade(bypass: &[f32], processed: &mut [f32], mut mix: f32, target: f32, fade_frames: usize) -> f32 {
    let step = 1.0 / fade_frames as f32 * if target > mix { 1.0 } else { -1.0 };
    for f in 0..processed.len() / CHANNELS {
        mix = if target > mix { target.min(mix + step) } else { target.max(mix + step) };
        for c in 0..CHANNELS {
            let i = f * CHANNELS + c;
            processed[i] = bypass[i] + (processed[i] - bypass[i]) * mix;
        }
    }
    mix
}
