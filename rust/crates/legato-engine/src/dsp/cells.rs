//! Lock-free cells shared between the audio threads and the control side.

use std::sync::atomic::{AtomicU32, AtomicU64, Ordering};

/// "Largest value since the last take": the audio thread pushes, the meter pump takes (and resets). Values are non-negative
/// `f32` bits; NaN and non-positive values are ignored.
#[derive(Default)]
pub struct PeakCell(AtomicU32);

impl PeakCell {
    pub const fn new() -> Self {
        PeakCell(AtomicU32::new(0))
    }

    #[inline]
    pub fn push(&self, value: f32) {
        if value.is_nan() || value <= 0.0 {
            return;
        }
        let bits = value.to_bits();
        // Positive finite floats order like their bit patterns, so fetch_max is a lock-free float max.
        self.0.fetch_max(bits, Ordering::Relaxed);
    }

    /// Pushes the largest absolute sample of `samples`.
    #[inline]
    pub fn push_peak(&self, samples: &[f32]) {
        let mut m = 0f32;
        for &s in samples {
            let a = s.abs();
            if a > m {
                m = a;
            }
        }
        self.push(m);
    }

    pub fn take(&self) -> f32 {
        f32::from_bits(self.0.swap(0, Ordering::Relaxed))
    }

    pub fn peek(&self) -> f32 {
        f32::from_bits(self.0.load(Ordering::Relaxed))
    }
}

/// An `f32` in an atomic.
#[derive(Default)]
pub struct AtomicF32(AtomicU32);

impl AtomicF32 {
    pub fn new(v: f32) -> Self {
        AtomicF32(AtomicU32::new(v.to_bits()))
    }

    #[inline]
    pub fn load(&self) -> f32 {
        f32::from_bits(self.0.load(Ordering::Relaxed))
    }

    #[inline]
    pub fn store(&self, v: f32) {
        self.0.store(v.to_bits(), Ordering::Relaxed);
    }
}

/// An `f64` in an atomic.
#[derive(Default)]
pub struct AtomicF64(AtomicU64);

impl AtomicF64 {
    pub fn new(v: f64) -> Self {
        AtomicF64(AtomicU64::new(v.to_bits()))
    }

    #[inline]
    pub fn load(&self) -> f64 {
        f64::from_bits(self.0.load(Ordering::Relaxed))
    }

    #[inline]
    pub fn store(&self, v: f64) {
        self.0.store(v.to_bits(), Ordering::Relaxed);
    }
}
