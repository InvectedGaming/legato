//! Per-channel EQ (BEHAVIOUR.md 5): preamp, 10 parametric bands, bass and treble shelves, voice clarity, then the safety
//! limiter. Sections are RBJ biquads designed by `legato_core::eq::design`, run in transposed direct form II in binary64.
//!
//! A new parameter set is designed into a spare filter bank (no allocation), takes over the state of matching sections and
//! is crossfaded in linearly across one buffer, so presets and switches are click-free. Port of the .NET `EqProcessor`.

use super::CHANNELS;
use legato_core::eq::{self as ceq, EqValues, FilterType};

/// 10 bands + bass + treble + voice clarity (the preamp is a plain gain, not a section).
pub const SECTION_COUNT: usize = ceq::BAND_COUNT + 3;
const DENORMAL_FLOOR: f64 = 1e-25;
const RELEASE_SECONDS: f64 = 0.08;
const LIMITER_CEILING: f64 = 1.0;

/// One configured section before design.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Section {
    pub ty: FilterType,
    pub frequency: f64,
    pub gain_db: f64,
    pub q: f64,
}

/// EQ values as a plain `Copy` value the audio thread can receive without allocating.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct EqParams {
    pub enabled: bool,
    pub preamp: f64,
    pub limiter: bool,
    /// In processing order; `None` = band disabled.
    pub sections: [Option<Section>; SECTION_COUNT],
}

impl EqParams {
    pub fn from_values(v: &EqValues) -> Self {
        let mut sections = [None; SECTION_COUNT];
        for (i, slot) in sections.iter_mut().enumerate().take(ceq::BAND_COUNT) {
            if let Some(b) = v.bands.get(i).filter(|b| b.enabled) {
                *slot = Some(Section { ty: b.ty, frequency: b.frequency, gain_db: b.gain, q: b.q });
            }
        }
        sections[ceq::BAND_COUNT] =
            Some(Section { ty: FilterType::LowShelf, frequency: ceq::BASS_FREQUENCY, gain_db: v.bass_boost, q: ceq::SHELF_Q });
        sections[ceq::BAND_COUNT + 1] =
            Some(Section { ty: FilterType::HighShelf, frequency: ceq::TREBLE_FREQUENCY, gain_db: v.treble_boost, q: ceq::SHELF_Q });
        sections[ceq::BAND_COUNT + 2] = Some(Section {
            ty: FilterType::Peaking,
            frequency: ceq::VOICE_CLARITY_FREQUENCY,
            gain_db: v.voice_clarity,
            q: ceq::VOICE_CLARITY_Q,
        });
        EqParams { enabled: v.enabled, preamp: v.preamp, limiter: v.limiter, sections }
    }

    /// The same values with the limiter off (the mic EQ never has one).
    pub fn without_limiter(mut self) -> Self {
        self.limiter = false;
        self
    }
}

/// One set of sections with per-channel TDF-II state.
#[derive(Clone)]
struct Bank {
    b0: [f64; SECTION_COUNT],
    b1: [f64; SECTION_COUNT],
    b2: [f64; SECTION_COUNT],
    a1: [f64; SECTION_COUNT],
    a2: [f64; SECTION_COUNT],
    /// Source section of each active slot.
    slot_of: [usize; SECTION_COUNT],
    z1: [f64; SECTION_COUNT * CHANNELS],
    z2: [f64; SECTION_COUNT * CHANNELS],
    count: usize,
    gain: f64,
}

impl Bank {
    fn new() -> Self {
        Bank {
            b0: [0.0; SECTION_COUNT],
            b1: [0.0; SECTION_COUNT],
            b2: [0.0; SECTION_COUNT],
            a1: [0.0; SECTION_COUNT],
            a2: [0.0; SECTION_COUNT],
            slot_of: [0; SECTION_COUNT],
            z1: [0.0; SECTION_COUNT * CHANNELS],
            z2: [0.0; SECTION_COUNT * CHANNELS],
            count: 0,
            gain: 1.0,
        }
    }

    fn is_identity(&self) -> bool {
        self.count == 0 && self.gain == 1.0
    }

    /// Designs from the parameters (None or disabled = identity). Keeps the state arrays.
    fn design(&mut self, p: Option<&EqParams>, rate: u32) {
        self.count = 0;
        self.gain = 1.0;
        let Some(p) = p.filter(|p| p.enabled) else { return };
        self.gain = if p.preamp == 0.0 { 1.0 } else { 10f64.powf(p.preamp / 20.0) };
        for (s, sec) in p.sections.iter().enumerate() {
            let Some(sec) = sec else { continue };
            let c = ceq::design(sec.ty, f64::from(rate), sec.frequency, sec.gain_db, sec.q);
            if c.is_identity() {
                continue;
            }
            let k = self.count;
            self.b0[k] = c.b0;
            self.b1[k] = c.b1;
            self.b2[k] = c.b2;
            self.a1[k] = c.a1;
            self.a2[k] = c.a2;
            self.slot_of[k] = s;
            self.count += 1;
        }
    }

    /// Warm start: the state of the same source section in `other` (zero where it had none).
    fn copy_state_from(&mut self, other: &Bank) {
        self.clear_state();
        for k in 0..self.count {
            if let Some(j) = (0..other.count).find(|&j| other.slot_of[j] == self.slot_of[k]) {
                for c in 0..CHANNELS {
                    self.z1[k * CHANNELS + c] = other.z1[j * CHANNELS + c];
                    self.z2[k * CHANNELS + c] = other.z2[j * CHANNELS + c];
                }
            }
        }
    }

    fn clear_state(&mut self) {
        self.z1 = [0.0; SECTION_COUNT * CHANNELS];
        self.z2 = [0.0; SECTION_COUNT * CHANNELS];
    }

    #[inline]
    fn tick(&mut self, ch: usize, x: f64) -> f64 {
        let mut y = x * self.gain;
        let mut k = ch;
        for s in 0..self.count {
            let o = self.b0[s] * y + self.z1[k];
            self.z1[k] = self.b1[s] * y - self.a1[s] * o + self.z2[k];
            self.z2[k] = self.b2[s] * y - self.a2[s] * o;
            y = o;
            k += CHANNELS;
        }
        y
    }

    /// Flushes denormals and recovers from non-finite state (a NaN must not stick).
    fn sanitize(&mut self) {
        let n = self.count * CHANNELS;
        for k in 0..n {
            if !self.z1[k].is_finite() || !self.z2[k].is_finite() {
                self.clear_state();
                return;
            }
            if self.z1[k].abs() < DENORMAL_FLOOR {
                self.z1[k] = 0.0;
            }
            if self.z2[k].abs() < DENORMAL_FLOOR {
                self.z2[k] = 0.0;
            }
        }
    }
}

pub struct EqProcessor {
    /// The values to use (set by the owner, e.g. from a mailbox) and their generation.
    pending: Option<EqParams>,
    pending_gen: u64,
    applied_gen: u64,
    rate: u32,
    needs_design: bool,
    cur: Box<Bank>,
    next: Box<Bank>,
    limiter_on: bool,
    env: f64,
    release: f64,
    /// The last [`process`](Self::process) went over full scale before the limiter (the limiter acted, or, with the limiter
    /// off, the output exceeds 0 dBFS and the output clip will cut it).
    over: bool,
    /// Effect switch: false leaves the buffer untouched.
    pub enabled: bool,
}

impl Default for EqProcessor {
    fn default() -> Self {
        Self::new()
    }
}

impl EqProcessor {
    pub fn new() -> Self {
        EqProcessor {
            pending: None,
            pending_gen: 0,
            applied_gen: 0,
            rate: 48000,
            needs_design: true,
            cur: Box::new(Bank::new()),
            next: Box::new(Bank::new()),
            limiter_on: false,
            env: 1.0,
            release: release_coefficient(48000),
            over: false,
            enabled: true,
        }
    }

    /// New values (None = identity). Picked up, crossfaded, at the next [`process`](Self::process).
    pub fn set(&mut self, values: Option<EqParams>) {
        self.pending = values;
        self.pending_gen = self.pending_gen.wrapping_add(1);
    }

    pub fn values(&self) -> Option<&EqParams> {
        self.pending.as_ref()
    }

    /// Format change (no-op unless the rate changed).
    pub fn prepare(&mut self, rate: u32) {
        if rate == 0 || (rate == self.rate && !self.needs_design) {
            return;
        }
        self.rate = rate;
        self.release = release_coefficient(rate);
        self.needs_design = true;
    }

    pub fn reset(&mut self) {
        self.cur.clear_state();
        self.next.clear_state();
        self.env = 1.0;
    }

    /// Whether the last [`process`](Self::process) went over 0 dBFS before the limiter (see `over`).
    pub fn went_over(&self) -> bool {
        self.over
    }

    pub fn process(&mut self, buf: &mut [f32]) {
        self.over = false;
        if !self.enabled || buf.len() < CHANNELS {
            return;
        }
        let frames = buf.len() / CHANNELS;
        if self.needs_design {
            self.cur.design(self.pending.as_ref(), self.rate);
            self.cur.clear_state();
            self.applied_gen = self.pending_gen;
            self.limiter_on = limiter_on(self.pending.as_ref());
            self.needs_design = false;
        } else if self.pending_gen != self.applied_gen {
            self.next.design(self.pending.as_ref(), self.rate);
            self.next.copy_state_from(&self.cur);
            let inv = 1.0 / frames as f64;
            for f in 0..frames {
                let t = (f + 1) as f64 * inv;
                for c in 0..CHANNELS {
                    let i = f * CHANNELS + c;
                    let x = f64::from(buf[i]);
                    let yo = self.cur.tick(c, x);
                    let yn = self.next.tick(c, x);
                    buf[i] = (yo + (yn - yo) * t) as f32;
                }
            }
            std::mem::swap(&mut self.cur, &mut self.next);
            self.applied_gen = self.pending_gen;
            self.limiter_on = limiter_on(self.pending.as_ref());
            self.cur.sanitize();
            self.limit(buf, frames);
            return;
        }
        if !self.cur.is_identity() {
            for f in 0..frames {
                for c in 0..CHANNELS {
                    let i = f * CHANNELS + c;
                    buf[i] = self.cur.tick(c, f64::from(buf[i])) as f32;
                }
            }
            self.cur.sanitize();
        }
        self.limit(buf, frames);
    }

    /// Peak limiter, instant attack, 80 ms exponential release: |out| never exceeds 0 dBFS.
    fn limit(&mut self, buf: &mut [f32], frames: usize) {
        if !self.limiter_on {
            self.over = buf.iter().any(|s| s.abs() > LIMITER_CEILING as f32);
        }
        if !self.limiter_on && self.env >= 1.0 {
            return;
        }
        for f in 0..frames {
            let i = f * CHANNELS;
            let mut target = 1.0;
            if self.limiter_on {
                let peak = f64::from(buf[i].abs()).max(f64::from(buf[i + 1].abs()));
                if peak > LIMITER_CEILING {
                    target = LIMITER_CEILING / peak;
                    self.over = true;
                }
            }
            if target < self.env {
                self.env = target;
            } else {
                self.env += (target - self.env) * self.release;
                if self.env > 0.999_999 {
                    self.env = 1.0;
                }
            }
            if self.env >= 1.0 && !self.limiter_on {
                continue;
            }
            for c in 0..CHANNELS {
                let mut y = f64::from(buf[i + c]) * self.env;
                if self.limiter_on {
                    if y > LIMITER_CEILING {
                        y = LIMITER_CEILING;
                    } else if y < -LIMITER_CEILING {
                        y = -LIMITER_CEILING;
                    } else if y.is_nan() {
                        y = 0.0;
                    }
                }
                buf[i + c] = y as f32;
            }
        }
    }
}

fn limiter_on(p: Option<&EqParams>) -> bool {
    p.is_some_and(|p| p.enabled && p.limiter)
}

fn release_coefficient(rate: u32) -> f64 {
    1.0 - (-1.0 / (RELEASE_SECONDS * f64::from(rate))).exp()
}

/// Magnitude response (dB) of the configured chain: preamp plus every active section, at 48 kHz unless told otherwise.
/// For tests and diagnostics (allocates).
pub fn response(p: &EqParams, frequencies: &[f64], sample_rate: f64) -> Vec<f64> {
    let secs: Vec<ceq::Coefs> = p
        .sections
        .iter()
        .flatten()
        .map(|s| ceq::design(s.ty, sample_rate, s.frequency, s.gain_db, s.q))
        .filter(|c| !c.is_identity())
        .collect();
    frequencies.iter().map(|&f| p.preamp + secs.iter().map(|c| ceq::magnitude_db(c, f, sample_rate)).sum::<f64>()).collect()
}
