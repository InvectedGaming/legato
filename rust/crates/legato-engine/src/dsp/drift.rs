//! Consumer side of a [`Consumer`] ring with adaptive resampling (a simple ASRC), BEHAVIOUR.md 4.
//!
//! VAC cables run on the system timer, the headphones on their own crystal, so capture and render drift apart. The reader
//! keeps the ring near a target fill by nudging its resampling ratio (PI controller, at most +-0.5 %), and also converts
//! nominal rates (a 44.1 kHz source into a 48 kHz output). Above the maximum fill it drops audio; when the ring runs dry it
//! pads silence and re-primes. Port of the .NET `DriftReader`; the stats are atomics so /health can read them.

use super::cells::AtomicF64;
use super::ring::Consumer;
use super::CHANNELS;
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::Arc;

const MAX_CORRECTION: f64 = 0.005;
/// Critically damped PI on an integrating plant (fill = integral of the rate mismatch), loop time constant about 5 s. Kp
/// stays small so short-term fill jitter moves the pitch by about 100 ppm; the integral tracks the real drift.
const KP: f64 = 0.0026;
const KI: f64 = 0.000_000_88;
/// Ki * limit = 0.3 %, far above real clock drift (0.01-0.05 %).
const INTEGRAL_LIMIT: f64 = 3400.0;
/// Interpolation work buffer (frames). Large enough for 512 output frames at a 24x rate ratio (192 kHz into 8 kHz).
const WORK_FRAMES: usize = 12_800;

pub const TARGET_MS: f64 = 20.0;
pub const MAX_MS: f64 = 80.0;

/// Health figures of one reader, readable from any thread.
pub struct ReaderStats {
    correction: AtomicF64,
    underruns: AtomicI64,
    dropped: AtomicI64,
    starved: AtomicBool,
}

impl Default for ReaderStats {
    fn default() -> Self {
        ReaderStats {
            correction: AtomicF64::new(1.0),
            underruns: AtomicI64::new(0),
            dropped: AtomicI64::new(0),
            starved: AtomicBool::new(true),
        }
    }
}

impl ReaderStats {
    /// Rate correction on top of the nominal ratio (1.0 = none).
    pub fn correction(&self) -> f64 {
        self.correction.load()
    }

    /// Times the ring ran dry while playing (an idle source is not counted).
    pub fn underruns(&self) -> i64 {
        self.underruns.load(Ordering::Relaxed)
    }

    /// Frames discarded because the fill exceeded the maximum.
    pub fn dropped(&self) -> i64 {
        self.dropped.load(Ordering::Relaxed)
    }

    pub fn starved(&self) -> bool {
        self.starved.load(Ordering::Relaxed)
    }
}

pub struct DriftReader {
    ring: Consumer,
    work: Box<[f32]>,
    /// Frames in `work`; `work[0]` is the current interpolation base frame.
    work_frames: usize,
    /// Fractional read position relative to `work[0]`.
    frac: f64,
    integral: f64,
    smoothed_fill: f64,
    starved: bool,
    correction: f64,
    target_ms: f64,
    max_ms: f64,
    stats: Arc<ReaderStats>,
}

impl DriftReader {
    pub fn new(ring: Consumer) -> Self {
        Self::with_limits(ring, TARGET_MS, MAX_MS)
    }

    pub fn with_limits(ring: Consumer, target_ms: f64, max_ms: f64) -> Self {
        DriftReader {
            ring,
            work: vec![0.0; WORK_FRAMES * CHANNELS].into_boxed_slice(),
            work_frames: 0,
            frac: 0.0,
            integral: 0.0,
            smoothed_fill: -1.0,
            starved: true,
            correction: 1.0,
            target_ms,
            max_ms,
            stats: Arc::new(ReaderStats::default()),
        }
    }

    pub fn stats(&self) -> Arc<ReaderStats> {
        self.stats.clone()
    }

    pub fn ring(&self) -> &Consumer {
        &self.ring
    }

    pub fn correction(&self) -> f64 {
        self.correction
    }

    pub fn underruns(&self) -> i64 {
        self.stats.underruns()
    }

    pub fn dropped_frames(&self) -> i64 {
        self.stats.dropped()
    }

    pub fn is_starved(&self) -> bool {
        self.starved
    }

    /// Back to the idle state (an output stream (re)starts). Stale queued audio is dropped, so playback starts fresh.
    pub fn reset(&mut self) {
        self.work_frames = 0;
        self.frac = 0.0;
        self.integral = 0.0;
        self.smoothed_fill = -1.0;
        self.correction = 1.0;
        self.starved = true;
        self.ring.clear();
        self.stats.correction.store(1.0);
        self.stats.starved.store(true, Ordering::Relaxed);
    }

    /// Fills `dest` (interleaved stereo) completely at `out_rate`.
    pub fn read(&mut self, dest: &mut [f32], out_rate: u32) {
        let mut frames = dest.len() / CHANNELS;
        let mut at = 0;
        while frames > 0 {
            let in_rate = self.in_rate(out_rate);
            let ratio = f64::from(in_rate) / f64::from(out_rate.max(1)) * (1.0 + MAX_CORRECTION);
            let fit = ((WORK_FRAMES as f64 - 3.0) / ratio).floor().max(1.0) as usize;
            let n = frames.min(fit).min(512);
            self.read_chunk(&mut dest[at * CHANNELS..(at + n) * CHANNELS], out_rate);
            at += n;
            frames -= n;
        }
        self.stats.correction.store(self.correction);
        self.stats.starved.store(self.starved, Ordering::Relaxed);
    }

    fn in_rate(&self, out_rate: u32) -> u32 {
        match self.ring.rate() {
            0 => out_rate.max(1),
            r => r,
        }
    }

    fn read_chunk(&mut self, dest: &mut [f32], out_rate: u32) {
        let frames = dest.len() / CHANNELS;
        if frames == 0 {
            return;
        }
        let out_rate = out_rate.max(1);
        let in_rate = self.in_rate(out_rate);
        let mut available = self.ring.available();
        let target_frames = ((f64::from(in_rate) * self.target_ms / 1000.0) as usize).max(1);
        let max_frames = (f64::from(in_rate) * self.max_ms / 1000.0) as usize;
        let nominal = f64::from(in_rate) / f64::from(out_rate);
        let read_frames = frames as f64 * nominal;
        let start_fill = target_frames + read_frames.ceil() as usize;

        if self.starved {
            // Wait for a cushion before (re)starting, so a dry source does not underrun every buffer.
            if available < start_fill {
                dest.fill(0.0);
                return;
            }
            self.starved = false;
            self.smoothed_fill = -1.0;
            self.integral = 0.0;
            // Start exactly at the target latency; audio queued while idle is not counted as a drop.
            if available > start_fill {
                available -= self.ring.trim_to(start_fill);
            }
        } else if available > max_frames {
            let dropped = self.ring.trim_to(start_fill);
            self.stats.dropped.fetch_add(dropped as i64, Ordering::Relaxed);
            available = self.ring.available();
            self.integral = 0.0;
            self.smoothed_fill = -1.0;
        }

        // PI controller on the smoothed fill left after this read. Above target: read slightly faster.
        let after = available as f64 - read_frames;
        self.smoothed_fill = if self.smoothed_fill < 0.0 { after } else { self.smoothed_fill * 0.98 + after * 0.02 };
        let err = (self.smoothed_fill - target_frames as f64) / target_frames as f64;
        self.integral = (self.integral + err).clamp(-INTEGRAL_LIMIT, INTEGRAL_LIMIT);
        self.correction = 1.0 + (KP * err + KI * self.integral).clamp(-MAX_CORRECTION, MAX_CORRECTION);
        let ratio = nominal * self.correction;

        // `work` must hold every frame an interpolation point touches.
        let last_pos = self.frac + (frames - 1) as f64 * ratio;
        let need = (last_pos.floor() as usize + 2).min(WORK_FRAMES);
        if self.work_frames < need {
            let got = self.ring.read(&mut self.work[self.work_frames * CHANNELS..need * CHANNELS]);
            self.work_frames += got;
        }

        if self.work_frames < need {
            self.stats.underruns.fetch_add(1, Ordering::Relaxed);
            let mut usable = 0;
            for i in 0..frames {
                let p = self.frac + i as f64 * ratio;
                let idx = p as usize;
                if idx + 1 >= self.work_frames {
                    break;
                }
                self.interp(dest, i, idx, p - idx as f64);
                usable += 1;
            }
            dest[usable * CHANNELS..].fill(0.0);
            self.work_frames = 0;
            self.frac = 0.0;
            self.starved = true;
            return;
        }

        for i in 0..frames {
            let p = self.frac + i as f64 * ratio;
            let idx = p as usize;
            self.interp(dest, i, idx, p - idx as f64);
        }

        let end = self.frac + frames as f64 * ratio;
        let consumed = end.floor() as usize;
        self.frac = end - consumed as f64;
        let keep = self.work_frames.saturating_sub(consumed);
        if keep > 0 && consumed > 0 {
            self.work.copy_within(consumed * CHANNELS..self.work_frames * CHANNELS, 0);
        }
        self.work_frames = keep;
    }

    #[inline]
    fn interp(&self, dest: &mut [f32], i: usize, idx: usize, t: f64) {
        let a = idx * CHANNELS;
        let b = a + CHANNELS;
        let tf = t as f32;
        let w = &self.work;
        dest[i * CHANNELS] = w[a] + (w[b] - w[a]) * tf;
        dest[i * CHANNELS + 1] = w[a + 1] + (w[b + 1] - w[a + 1]) * tf;
    }
}
