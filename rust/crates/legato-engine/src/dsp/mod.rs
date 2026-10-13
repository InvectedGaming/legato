//! Real-time DSP building blocks. Everything here processes interleaved stereo `f32` in place and, once constructed, never
//! allocates, locks or blocks.

pub mod cells;
pub mod chain;
pub mod convert;
pub mod denoise;
pub mod drift;
pub mod effects;
pub mod eq;
pub mod mailbox;
pub mod mic;
pub mod resampler;
pub mod ring;

/// The engine's internal format is interleaved stereo.
pub const CHANNELS: usize = 2;

/// Largest block (frames) any processor handles in one go; longer device buffers are processed in pieces of this size, so
/// every scratch buffer can be allocated up front. 20 ms at 192 kHz is 3840 frames.
pub const MAX_BLOCK: usize = 4096;

/// Puts the calling thread's SSE unit in flush-to-zero / denormals-are-zero mode, so recursive filters never slow down on
/// subnormal numbers. Called once at the start of every audio thread (the DSP also flushes its state explicitly, so tests
/// on ordinary threads behave the same).
pub fn flush_denormals() {
    #[cfg(target_arch = "x86_64")]
    {
        let mut csr: u32 = 0;
        // SAFETY: stmxcsr/ldmxcsr only read and write the calling thread's MXCSR register; FTZ (bit 15) and DAZ (bit 6)
        // change rounding of subnormals only and are supported by every x86_64 CPU.
        unsafe {
            core::arch::asm!("stmxcsr [{}]", in(reg) &mut csr, options(nostack));
            csr |= 0x8040;
            core::arch::asm!("ldmxcsr [{}]", in(reg) &csr, options(nostack, readonly));
        }
    }
}

/// `10^(db/20)`.
#[inline]
pub fn db_to_lin(db: f32) -> f32 {
    10f32.powf(db * 0.05)
}

/// `20 log10(max(x, 1e-6))`.
#[inline]
pub fn lin_to_db(lin: f32) -> f32 {
    20.0 * lin.max(MIN_LEVEL).log10()
}

/// Lowest level the detectors work with (-120 dBFS); keeps log10 finite.
pub const MIN_LEVEL: f32 = 1e-6;

/// Recursive state below this is flushed to 0 (BEHAVIOUR.md 7.2).
pub const DENORMAL_LIMIT: f32 = 1e-15;

#[inline]
pub fn flush(v: f32) -> f32 {
    if v.abs() < DENORMAL_LIMIT {
        0.0
    } else {
        v
    }
}

#[inline]
pub fn flush64(v: f64) -> f64 {
    if v.abs() < f64::from(DENORMAL_LIMIT) {
        0.0
    } else {
        v
    }
}

/// One-pole smoothing coefficient `exp(-1 / (ms * 0.001 * fs))`, 0 for `ms <= 0`.
pub fn coef(ms: f32, rate: u32) -> f32 {
    if ms <= 0.0 || rate == 0 {
        0.0
    } else {
        (-1.0 / (ms * 0.001 * rate as f32)).exp()
    }
}

/// Largest absolute sample of one stereo frame.
#[inline]
pub fn frame_peak(buf: &[f32], offset: usize) -> f32 {
    buf[offset].abs().max(buf[offset + 1].abs())
}
