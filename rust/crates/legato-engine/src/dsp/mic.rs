//! The mic processing building blocks (BEHAVIOUR.md 7.2), used as effect-chain stages (`dsp::chain`): input gain, noise gate,
//! compressor, limiter. Detectors are linked across the two channels; parameter changes only move targets (gains ramp,
//! envelopes keep their state). Port of the .NET `MicEffects`.

use super::{coef, db_to_lin, flush, frame_peak, lin_to_db, CHANNELS};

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
