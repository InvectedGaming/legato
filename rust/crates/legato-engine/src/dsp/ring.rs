//! Interleaved stereo FIFO between one producer (a capture thread) and one consumer (a render thread). Lock-free and
//! wait-free: the producer owns the write counter, the consumer the read counter, and the samples live in relaxed atomics
//! published by a release store of the counter, so there is no `unsafe` and no lock.
//!
//! Unlike the .NET ring (a small lock), a full ring drops the *newest* frames (the producer cannot move the consumer's read
//! position without a lock). That only happens while nobody consumes; a running consumer keeps the fill near 20 ms
//! ([`super::drift::DriftReader`]) and drains stale audio when it starts.

use super::CHANNELS;
use std::sync::atomic::{AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, OnceLock};
use std::time::Instant;

/// Microseconds on the engine's monotonic clock (QPC-based `Instant` since the first call). Producers stamp their writes
/// with it and the drift reader compares those stamps with its own wake-up time.
pub fn clock_us() -> u64 {
    static EPOCH: OnceLock<Instant> = OnceLock::new();
    EPOCH.get_or_init(Instant::now).elapsed().as_micros() as u64
}

struct Shared {
    buf: Box<[AtomicU32]>,
    cap: usize,
    mask: usize,
    write: AtomicUsize,
    read: AtomicUsize,
    rate: AtomicU32,
    overflow: AtomicU64,
    /// Last write: high 32 bits the write counter after it (wrapping), low 32 bits its [`clock_us`] time (wrapping).
    stamp: AtomicU64,
}

/// Write side (one capture thread at a time).
pub struct Producer {
    s: Arc<Shared>,
}

/// Read side (one render thread at a time).
pub struct Consumer {
    s: Arc<Shared>,
}

/// A ring of at least `capacity_frames` stereo frames (rounded up to a power of two).
pub fn ring(capacity_frames: usize) -> (Producer, Consumer) {
    let cap = capacity_frames.max(1).next_power_of_two();
    let buf: Box<[AtomicU32]> = (0..cap * CHANNELS).map(|_| AtomicU32::new(0)).collect();
    let s = Arc::new(Shared {
        buf,
        cap,
        mask: cap - 1,
        write: AtomicUsize::new(0),
        read: AtomicUsize::new(0),
        rate: AtomicU32::new(48000),
        overflow: AtomicU64::new(0),
        stamp: AtomicU64::new(0),
    });
    (Producer { s: s.clone() }, Consumer { s })
}

impl Producer {
    pub fn capacity_frames(&self) -> usize {
        self.s.cap
    }

    /// Sample rate of the data being written (read by the consumer).
    pub fn set_rate(&self, rate: u32) {
        self.s.rate.store(rate, Ordering::Relaxed);
    }

    /// Appends whole frames; frames that do not fit are dropped (and counted). Returns the frames written.
    pub fn write(&self, interleaved: &[f32]) -> usize {
        self.write_at(interleaved, clock_us())
    }

    /// [`Producer::write`] with an explicit wake-up time in [`clock_us`] microseconds (the offline clock simulation).
    pub fn write_at(&self, interleaved: &[f32], now_us: u64) -> usize {
        let s = &*self.s;
        let frames = interleaved.len() / CHANNELS;
        if frames == 0 {
            return 0;
        }
        let w = s.write.load(Ordering::Relaxed);
        let r = s.read.load(Ordering::Acquire);
        let free = s.cap - w.wrapping_sub(r).min(s.cap);
        let n = frames.min(free);
        if n < frames {
            s.overflow.fetch_add((frames - n) as u64, Ordering::Relaxed);
        }
        for f in 0..n {
            let at = ((w.wrapping_add(f)) & s.mask) * CHANNELS;
            s.buf[at].store(interleaved[f * CHANNELS].to_bits(), Ordering::Relaxed);
            s.buf[at + 1].store(interleaved[f * CHANNELS + 1].to_bits(), Ordering::Relaxed);
        }
        let w = w.wrapping_add(n);
        s.write.store(w, Ordering::Release);
        s.stamp.store(((w as u32 as u64) << 32) | (now_us as u32 as u64), Ordering::Release);
        n
    }

    pub fn overflow_frames(&self) -> u64 {
        self.s.overflow.load(Ordering::Relaxed)
    }
}

impl Consumer {
    pub fn capacity_frames(&self) -> usize {
        self.s.cap
    }

    /// Sample rate of the data in the ring (set by the producer).
    pub fn rate(&self) -> u32 {
        self.s.rate.load(Ordering::Relaxed)
    }

    pub fn available(&self) -> usize {
        let w = self.s.write.load(Ordering::Acquire);
        let r = self.s.read.load(Ordering::Relaxed);
        w.wrapping_sub(r).min(self.s.cap)
    }

    /// The producer's last write: (write counter after it, its time in [`clock_us`] microseconds), both wrapping at 2^32.
    pub fn stamp(&self) -> (u32, u32) {
        let v = self.s.stamp.load(Ordering::Acquire);
        ((v >> 32) as u32, v as u32)
    }

    /// The read counter (wrapping at 2^32), comparable with the counter in [`Consumer::stamp`].
    pub fn read_counter(&self) -> u32 {
        self.s.read.load(Ordering::Relaxed) as u32
    }

    /// Reads up to `dest.len() / 2` frames; returns the frames read.
    pub fn read(&self, dest: &mut [f32]) -> usize {
        let s = &*self.s;
        let n = (dest.len() / CHANNELS).min(self.available());
        let r = s.read.load(Ordering::Relaxed);
        for f in 0..n {
            let at = ((r.wrapping_add(f)) & s.mask) * CHANNELS;
            dest[f * CHANNELS] = f32::from_bits(s.buf[at].load(Ordering::Relaxed));
            dest[f * CHANNELS + 1] = f32::from_bits(s.buf[at + 1].load(Ordering::Relaxed));
        }
        s.read.store(r.wrapping_add(n), Ordering::Release);
        n
    }

    /// Drops the oldest frames until at most `keep` remain; returns the frames dropped.
    pub fn trim_to(&self, keep: usize) -> usize {
        let avail = self.available();
        let drop = avail.saturating_sub(keep);
        if drop > 0 {
            let r = self.s.read.load(Ordering::Relaxed);
            self.s.read.store(r.wrapping_add(drop), Ordering::Release);
        }
        drop
    }

    /// Drops everything queued.
    pub fn clear(&self) {
        self.trim_to(0);
    }

    pub fn overflow_frames(&self) -> u64 {
        self.s.overflow.load(Ordering::Relaxed)
    }
}
