//! Signal helpers shared by the DSP tests.
#![allow(dead_code)]

pub const RATE: u32 = 48000;

/// Deterministic uniform noise in [-1, 1) (xorshift64*).
pub struct Rng(u64);

impl Rng {
    pub fn new(seed: u64) -> Self {
        Rng(seed.wrapping_mul(0x9E37_79B9_7F4A_7C15) | 1)
    }

    pub fn next_f64(&mut self) -> f64 {
        self.0 ^= self.0 >> 12;
        self.0 ^= self.0 << 25;
        self.0 ^= self.0 >> 27;
        let v = self.0.wrapping_mul(0x2545_F491_4F6C_DD1D);
        (v >> 11) as f64 / (1u64 << 53) as f64
    }

    pub fn bipolar(&mut self) -> f64 {
        self.next_f64() * 2.0 - 1.0
    }
}

/// Interleaved stereo noise of the given amplitude.
pub fn noise(frames: usize, amplitude: f32, seed: u64) -> Vec<f32> {
    let mut r = Rng::new(seed);
    (0..frames * 2).map(|_| (r.bipolar() * f64::from(amplitude)) as f32).collect()
}

/// Interleaved stereo sine (same on both channels) at RATE.
pub fn sine(freq: f64, amplitude: f64, frames: usize, start_frame: usize) -> Vec<f32> {
    sine_at(freq, amplitude, frames, start_frame, RATE)
}

pub fn sine_at(freq: f64, amplitude: f64, frames: usize, start_frame: usize, rate: u32) -> Vec<f32> {
    let mut a = vec![0f32; frames * 2];
    for i in 0..frames {
        let v = (amplitude * (2.0 * std::f64::consts::PI * freq * (i + start_frame) as f64 / f64::from(rate)).sin()) as f32;
        a[2 * i] = v;
        a[2 * i + 1] = v;
    }
    a
}

/// Mono tone.
pub fn tone(freq: f64, amplitude: f64, rate: u32, samples: usize) -> Vec<f32> {
    (0..samples).map(|i| (amplitude * (2.0 * std::f64::consts::PI * freq * i as f64 / f64::from(rate)).sin()) as f32).collect()
}

pub fn db(lin: f64) -> f64 {
    20.0 * lin.log10()
}

pub fn lin(db: f64) -> f64 {
    10f64.powf(db / 20.0)
}

pub fn peak(s: &[f32]) -> f32 {
    s.iter().fold(0f32, |m, x| m.max(x.abs()))
}

pub fn rms(s: &[f32]) -> f64 {
    let e: f64 = s.iter().map(|&x| f64::from(x) * f64::from(x)).sum();
    (e / s.len().max(1) as f64).sqrt()
}

/// Goertzel power at f.
pub fn power(x: &[f32], rate: u32, f: f64) -> f64 {
    let w = 2.0 * std::f64::consts::PI * f / f64::from(rate);
    let coeff = 2.0 * w.cos();
    let (mut s1, mut s2) = (0f64, 0f64);
    for &v in x {
        let s0 = f64::from(v) + coeff * s1 - s2;
        s2 = s1;
        s1 = s0;
    }
    s1 * s1 + s2 * s2 - coeff * s1 * s2
}

/// Frequency of the strongest component, refined by parabolic interpolation over a Goertzel scan.
pub fn dominant_frequency(x: &[f32], rate: u32, lo: f64, hi: f64, step: f64) -> f64 {
    let (mut best, mut best_f) = (0f64, lo);
    let mut f = lo;
    while f <= hi {
        let p = power(x, rate, f);
        if p > best {
            best = p;
            best_f = f;
        }
        f += step;
    }
    let a = power(x, rate, best_f - step);
    let c = power(x, rate, best_f + step);
    let denom = a - 2.0 * best + c;
    if denom == 0.0 {
        best_f
    } else {
        best_f + step * 0.5 * (a - c) / denom
    }
}

/// An app channel's default chain (eq, limiter) with these EQ values (BEHAVIOUR.md 17.4).
pub fn app_chain(c: legato_core::model::ChannelId, eq: &legato_core::eq::EqValues) -> legato_core::chain::Chain {
    let e = legato_core::settings::ChannelEq { preset_id: None, values: eq.clone() };
    legato_core::chain::Chain::from_legacy(c, &e, &legato_core::mic::MicProcessing::default())
}

/// The default mic chain with these legacy mic processing settings and mic EQ values.
pub fn mic_chain(p: &legato_core::mic::MicProcessing, eq: &legato_core::eq::EqValues) -> legato_core::chain::Chain {
    let e = legato_core::settings::ChannelEq { preset_id: None, values: eq.clone() };
    legato_core::chain::Chain::from_legacy(legato_core::model::ChannelId::Mic, &e, p)
}
