//! The chain effects that the fixed mic chain did not have (BEHAVIOUR.md 17.2): Butterworth high-/low-pass (12 or 24 dB/oct),
//! downward expander, split-band de-esser and tanh saturation. Interleaved stereo, detectors linked across channels, no
//! allocation after construction.

use super::{coef, db_to_lin, flush, flush64, frame_peak, lin_to_db, CHANNELS};
use legato_core::eq::{design, Coefs, FilterType};

/// Q of the two sections of a 4th-order Butterworth filter: 1 / (2 cos(pi/8)) and 1 / (2 cos(3 pi/8)).
pub const BUTTERWORTH4_Q: [f64; 2] = [0.541_196_100_146_197, 1.306_562_964_876_376_6];

/// Butterworth high- or low-pass from RBJ sections: one (12 dB/oct, Q = 1/sqrt(2)) or two (24 dB/oct). TDF-II in binary64; a
/// new cutoff or slope swaps coefficients at a buffer boundary and keeps the state.
pub struct PassFilter {
    ty: FilterType,
    rate: u32,
    c: [Coefs; 2],
    count: usize,
    z1: [[f64; CHANNELS]; 2],
    z2: [[f64; CHANNELS]; 2],
    designed: (f32, bool, u32),
    pub frequency_hz: f32,
    /// 24 dB/octave (two sections) instead of 12.
    pub steep: bool,
}

impl PassFilter {
    /// `ty` is `FilterType::HighPass` or `FilterType::LowPass`.
    pub fn new(ty: FilterType, frequency_hz: f32, steep: bool) -> Self {
        PassFilter {
            ty,
            rate: 48000,
            c: [Coefs::IDENTITY; 2],
            count: 0,
            z1: [[0.0; CHANNELS]; 2],
            z2: [[0.0; CHANNELS]; 2],
            designed: (-1.0, false, 0),
            frequency_hz,
            steep,
        }
    }

    pub fn prepare(&mut self, rate: u32) {
        self.rate = if rate > 0 { rate } else { 48000 };
    }

    pub fn reset(&mut self) {
        self.z1 = [[0.0; CHANNELS]; 2];
        self.z2 = [[0.0; CHANNELS]; 2];
    }

    fn design(&mut self) {
        let fs = f64::from(self.rate);
        let f = f64::from(self.frequency_hz).clamp(1.0, fs * 0.45);
        if self.steep {
            self.c = BUTTERWORTH4_Q.map(|q| design(self.ty, fs, f, 0.0, q));
            self.count = 2;
        } else {
            self.c[0] = design(self.ty, fs, f, 0.0, std::f64::consts::FRAC_1_SQRT_2);
            self.count = 1;
        }
        self.designed = (self.frequency_hz, self.steep, self.rate);
    }

    pub fn process(&mut self, buf: &mut [f32]) {
        if self.designed != (self.frequency_hz, self.steep, self.rate) {
            self.design();
        }
        let frames = buf.len() / CHANNELS;
        for s in 0..self.count {
            let Coefs { b0, b1, b2, a1, a2 } = self.c[s];
            for ch in 0..CHANNELS {
                let (mut z1, mut z2) = (self.z1[s][ch], self.z2[s][ch]);
                for f in 0..frames {
                    let i = f * CHANNELS + ch;
                    let x = f64::from(buf[i]);
                    let y = b0 * x + z1;
                    z1 = b1 * x - a1 * y + z2;
                    z2 = b2 * x - a2 * y;
                    buf[i] = y as f32;
                }
                self.z1[s][ch] = flush64(z1);
                self.z2[s][ch] = flush64(z2);
            }
        }
    }
}

/// Downward expander (BEHAVIOUR.md 17.2): below the threshold the level falls `ratio` times faster, down to `range_db`.
pub struct Expander {
    rate: u32,
    env: f32,
    gdb: f32,
    open: bool,
    min_gdb_last_block: f32,
    pub threshold_db: f32,
    pub ratio: f32,
    pub attack_ms: f32,
    pub release_ms: f32,
    pub range_db: f32,
}

impl Default for Expander {
    fn default() -> Self {
        Expander {
            rate: 48000,
            env: 0.0,
            gdb: 0.0,
            open: true,
            min_gdb_last_block: 0.0,
            threshold_db: -45.0,
            ratio: 2.0,
            attack_ms: 2.0,
            release_ms: 100.0,
            range_db: -30.0,
        }
    }
}

impl Expander {
    pub fn prepare(&mut self, rate: u32) {
        self.rate = if rate > 0 { rate } else { 48000 };
    }

    pub fn reset(&mut self) {
        self.env = 0.0;
        self.gdb = 0.0;
        self.open = true;
        self.min_gdb_last_block = 0.0;
    }

    /// Steady-state gain (dB, <= 0) for a level (dB).
    pub fn static_gain_db(&self, level_db: f32) -> f32 {
        if level_db >= self.threshold_db {
            return 0.0;
        }
        ((level_db - self.threshold_db) * (self.ratio.max(1.0) - 1.0)).max(self.range_db.min(0.0))
    }

    pub fn is_open(&self) -> bool {
        self.open
    }

    /// Largest gain reduction (positive dB) during the last `process`.
    pub fn max_reduction_db_last_block(&self) -> f32 {
        -self.min_gdb_last_block
    }

    pub fn process(&mut self, buf: &mut [f32]) {
        let det = coef(super::mic::GATE_DETECTOR_RELEASE_MS, self.rate);
        let att = coef(self.attack_ms, self.rate);
        let rel = coef(self.release_ms, self.rate);
        let frames = buf.len() / CHANNELS;
        let (mut env, mut gdb, mut min_gdb, mut open) = (self.env, self.gdb, 0f32, self.open);
        for f in 0..frames {
            let o = f * CHANNELS;
            let peak = frame_peak(buf, o);
            env = if peak > env { peak } else { peak + (env - peak) * det };
            let level = lin_to_db(env);
            open = level >= self.threshold_db;
            let t = self.static_gain_db(level);
            gdb = t + (gdb - t) * if t > gdb { att } else { rel };
            if gdb < min_gdb {
                min_gdb = gdb;
            }
            let g = db_to_lin(gdb);
            buf[o] *= g;
            buf[o + 1] *= g;
        }
        self.env = flush(env);
        self.gdb = flush(gdb);
        self.open = open;
        self.min_gdb_last_block = min_gdb;
    }
}

/// Split-band de-esser (BEHAVIOUR.md 17.2): a 4th-order Linkwitz-Riley crossover at `frequency_hz` splits the signal into a
/// low and a high band that are in phase and sum to an all-pass; the high band is turned down 4:1 above the threshold, by at
/// most `range_db`. With no reduction the output is the input through that all-pass (flat magnitude).
pub struct DeEsser {
    rate: u32,
    /// Butterworth low-pass and high-pass sections (each run twice: LR4 = Butterworth squared).
    lp: Coefs,
    hp: Coefs,
    /// Per channel, per section (LP1, LP2, HP1, HP2): TDF-II state.
    z1: [[f64; 4]; CHANNELS],
    z2: [[f64; 4]; CHANNELS],
    designed: (f32, u32),
    env: f32,
    max_reduction_last_block: f32,
    pub frequency_hz: f32,
    pub threshold_db: f32,
    pub range_db: f32,
}

pub const DEESSER_ATTACK_MS: f32 = 1.0;
pub const DEESSER_RELEASE_MS: f32 = 50.0;
/// Reduction per dB over the threshold (4:1).
pub const DEESSER_SLOPE: f32 = 0.75;

impl Default for DeEsser {
    fn default() -> Self {
        DeEsser {
            rate: 48000,
            lp: Coefs::IDENTITY,
            hp: Coefs::IDENTITY,
            z1: [[0.0; 4]; CHANNELS],
            z2: [[0.0; 4]; CHANNELS],
            designed: (-1.0, 0),
            env: 0.0,
            max_reduction_last_block: 0.0,
            frequency_hz: 6000.0,
            threshold_db: -30.0,
            range_db: 6.0,
        }
    }
}

#[inline]
fn tdf2(c: &Coefs, z1: &mut f64, z2: &mut f64, x: f64) -> f64 {
    let y = c.b0 * x + *z1;
    *z1 = c.b1 * x - c.a1 * y + *z2;
    *z2 = c.b2 * x - c.a2 * y;
    y
}

impl DeEsser {
    pub fn prepare(&mut self, rate: u32) {
        self.rate = if rate > 0 { rate } else { 48000 };
    }

    pub fn reset(&mut self) {
        self.z1 = [[0.0; 4]; CHANNELS];
        self.z2 = [[0.0; 4]; CHANNELS];
        self.env = 0.0;
        self.max_reduction_last_block = 0.0;
    }

    /// Reduction (dB, >= 0) of the high band for a steady high-band level (dB).
    pub fn static_reduction_db(&self, high_db: f32) -> f32 {
        (DEESSER_SLOPE * (high_db - self.threshold_db)).clamp(0.0, self.range_db.max(0.0))
    }

    pub fn max_reduction_db_last_block(&self) -> f32 {
        self.max_reduction_last_block
    }

    pub fn process(&mut self, buf: &mut [f32]) {
        if self.designed != (self.frequency_hz, self.rate) {
            let fs = f64::from(self.rate);
            let f = f64::from(self.frequency_hz).clamp(1.0, fs * 0.45);
            self.lp = design(FilterType::LowPass, fs, f, 0.0, std::f64::consts::FRAC_1_SQRT_2);
            self.hp = design(FilterType::HighPass, fs, f, 0.0, std::f64::consts::FRAC_1_SQRT_2);
            self.designed = (self.frequency_hz, self.rate);
        }
        let att = coef(DEESSER_ATTACK_MS, self.rate);
        let rel = coef(DEESSER_RELEASE_MS, self.rate);
        let frames = buf.len() / CHANNELS;
        let mut env = self.env;
        let mut max_red = 0f32;
        for f in 0..frames {
            let o = f * CHANNELS;
            let mut low = [0f64; CHANNELS];
            let mut high = [0f64; CHANNELS];
            let mut p = 0f32;
            for ch in 0..CHANNELS {
                let x = f64::from(buf[o + ch]);
                let (z1, z2) = (&mut self.z1[ch], &mut self.z2[ch]);
                let l = tdf2(&self.lp, &mut z1[0], &mut z2[0], x);
                low[ch] = tdf2(&self.lp, &mut z1[1], &mut z2[1], l);
                let h = tdf2(&self.hp, &mut z1[2], &mut z2[2], x);
                high[ch] = tdf2(&self.hp, &mut z1[3], &mut z2[3], h);
                p = p.max((high[ch] as f32).abs());
            }
            env = p + (env - p) * if p > env { att } else { rel };
            let r = self.static_reduction_db(lin_to_db(env));
            if r > max_red {
                max_red = r;
            }
            let g = f64::from(db_to_lin(-r));
            for ch in 0..CHANNELS {
                buf[o + ch] = (low[ch] + high[ch] * g) as f32;
            }
        }
        for ch in 0..CHANNELS {
            self.z1[ch] = self.z1[ch].map(flush64);
            self.z2[ch] = self.z2[ch].map(flush64);
        }
        self.env = flush(env);
        self.max_reduction_last_block = max_red;
    }
}
/// tanh saturation with a first-order tone tilt and a dry/wet mix (BEHAVIOUR.md 17.2). Drive, tone and mix ramp across a
/// buffer when they change.
pub struct Saturation {
    rate: u32,
    a: f32,
    h: [f32; CHANNELS],
    prev: [f32; CHANNELS],
    cur: (f32, f32, f32),
    pub drive_db: f32,
    pub tone_db: f32,
    /// 0..100 %.
    pub mix: f32,
}

pub const SATURATION_TONE_HZ: f32 = 3000.0;

impl Default for Saturation {
    fn default() -> Self {
        let mut s =
            Saturation { rate: 48000, a: 0.0, h: [0.0; 2], prev: [0.0; 2], cur: (1.0, 1.0, 1.0), drive_db: 6.0, tone_db: 0.0, mix: 100.0 };
        s.prepare(48000);
        s.reset();
        s
    }
}

impl Saturation {
    pub fn prepare(&mut self, rate: u32) {
        self.rate = if rate > 0 { rate } else { 48000 };
        self.a = (-2.0 * std::f32::consts::PI * SATURATION_TONE_HZ / self.rate as f32).exp();
    }

    fn targets(&self) -> (f32, f32, f32) {
        (db_to_lin(self.drive_db.max(0.0)), db_to_lin(self.tone_db) - 1.0, (self.mix / 100.0).clamp(0.0, 1.0))
    }

    pub fn reset(&mut self) {
        self.h = [0.0; 2];
        self.prev = [0.0; 2];
        self.cur = self.targets();
    }

    /// The curve without tone and mix: `tanh(d x) / tanh(d)`.
    pub fn shape(drive: f32, x: f32) -> f32 {
        (drive * x).tanh() / drive.tanh()
    }

    pub fn process(&mut self, buf: &mut [f32]) {
        let frames = buf.len() / CHANNELS;
        if frames == 0 {
            return;
        }
        let target = self.targets();
        let n = frames as f32;
        let step = ((target.0 - self.cur.0) / n, (target.1 - self.cur.1) / n, (target.2 - self.cur.2) / n);
        let (mut d, mut tilt, mut mix) = self.cur;
        for f in 0..frames {
            d += step.0;
            tilt += step.1;
            mix += step.2;
            for ch in 0..CHANNELS {
                let i = f * CHANNELS + ch;
                let x = if buf[i].is_finite() { buf[i] } else { 0.0 };
                let w = Self::shape(d, x);
                self.h[ch] = self.a * (self.h[ch] + w - self.prev[ch]);
                self.prev[ch] = w;
                let wt = w + tilt * self.h[ch];
                buf[i] = x + (wt - x) * mix;
            }
        }
        self.h = self.h.map(flush);
        self.cur = target;
    }
}
