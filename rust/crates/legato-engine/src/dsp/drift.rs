//! Consumer side of a [`Consumer`] ring with adaptive resampling (a simple ASRC), BEHAVIOUR.md 4.1.
//!
//! VAC cables run on the system timer, the headphones on their own crystal, so capture and render drift apart. The reader
//! keeps the ring near a target fill by nudging its resampling ratio (PI controller, at most +-0.5 %), and also converts
//! nominal rates (a 44.1 kHz source into a 48 kHz output). Above the maximum fill it drops audio; when the ring runs dry it
//! pads silence and re-primes. The stats are atomics so /health and the engine status can read them.
//!
//! The controller (tuned against `tests/drift_sim.rs`):
//! - **Fill measurement.** The raw ring fill jumps by a whole capture packet (10 ms = 480 frames) depending on whether the
//!   packet landed just before or just after the render wake-up, and that phase walks slowly with the drift itself, so a
//!   filter cannot remove it (the old reader wandered by up to +-900 ppm because of it). The reader instead extrapolates
//!   the producer's position from its last write stamp: `fill = written_at_stamp - read + (now - stamp_time) * rate`,
//!   clamped to 1.5 packets, and the reader primes so that this extrapolated fill starts at the target. What remains is
//!   wake-up jitter (0.1-0.3 ms).
//! - **PI with gain scheduling.** The plant is an integrator (`d fill / dt = rate * (drift - correction)`), so the loop
//!   is a second-order system with natural frequency w and damping 0.7: `kp = 2 zeta w / rate`, `ki = w^2 / rate` per
//!   frame of fill error. It acquires with w = 1.5 rad/s for 1 s, then w falls as `1.5 / t` (a growing averaging window,
//!   like recursive least squares, so jitter averages out as fast as information arrives) down to 0.05 rad/s for
//!   tracking. A running median of 7 measurements removes late wake-ups first; the fill low-pass pole sits at 3 w. A fill
//!   error above half the target re-enters acquisition. The integral is frozen while the slew limit holds the correction
//!   (anti-windup).
//! - **Slew limit.** The correction moves at most 2000 ppm/s (3.5 cents per second), so retuning is inaudible.
//! - **Virtual-cable outputs** ([`DriftTuning::VIRTUAL_OUTPUT`], [`VIRTUAL_TARGET_MS`]): VAC's events come in bursts, so
//!   readers that render into a cable keep 30 ms and acquire at 0.5 rad/s (the live-trace replays in `tests/drift_sim.rs`).
//! - The monitor target is [`MONITOR_TARGET_MS`] (25 ms); `--buffer-ms` overrides every output ([`set_buffer_override_ms`]).
//! - The integral term is the drift estimate; it survives a re-prime after an idle source (the clocks did not change) and
//!   is cleared only by [`DriftReader::reset`] (a stream restart, possibly on another device).

use super::cells::AtomicF64;
use super::ring::{clock_us, Consumer};
use super::CHANNELS;
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering};
use std::sync::Arc;

const MAX_CORRECTION: f64 = 0.005;
/// The integral term (the drift estimate) is limited to +-0.3 %, far above real clock drift (0.01-0.1 %).
const INTEGRAL_LIMIT: f64 = 0.003;
/// Shortest fill-error low-pass time constant (seconds); otherwise it is `1 / (filter_ratio * w)`.
const TAU_FILL: f64 = 0.05;
/// Raw fill errors go through a running median of this many measurements first (wake-up outliers).
const MEDIAN: usize = 7;
/// Settled: this many seconds after (re)entering acquisition (the simulation's worst case to +-20 ppm is under 5 s) and
/// the filtered fill error below SETTLED_FILL of the target.
const SETTLED_AFTER: f64 = 5.0;
const SETTLED_FILL: f64 = 0.25;
/// The extrapolation from the producer's last write is clamped to this many packets.
const EXTRAPOLATE_PACKETS: f64 = 1.5;
/// Interpolation work buffer (frames). Large enough for 512 output frames at a 24x rate ratio (192 kHz into 8 kHz).
const WORK_FRAMES: usize = 12_800;

/// Controller constants (see the module docs); [`DriftTuning::DEFAULT`] is what the engine uses, the offline clock
/// simulation (`tests/drift_sim.rs`) searches around it.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct DriftTuning {
    /// Acquisition bandwidth (rad/s), held for `t_fast` seconds of audio after (re)priming; then the bandwidth falls as
    /// `w_fast * (t_fast / t)^narrow_power` (power 1: a growing averaging window, like recursive least squares) down to
    /// `w_slow`.
    pub w_fast: f64,
    pub t_fast: f64,
    pub narrow_power: f64,
    pub w_slow: f64,
    /// Damping ratio.
    pub zeta: f64,
    /// The fill low-pass pole sits this many times above the loop bandwidth.
    pub filter_ratio: f64,
    /// Largest change of the correction per second (0.002 = 2000 ppm/s).
    pub slew_per_s: f64,
    /// A filtered fill error above this share of the target re-enters acquisition.
    pub reacquire: f64,
}

impl DriftTuning {
    /// Outputs on a hardware clock (the monitoring device).
    pub const DEFAULT: DriftTuning = DriftTuning {
        w_fast: 1.5,
        t_fast: 1.0,
        narrow_power: 1.0,
        w_slow: 0.05,
        zeta: 0.7,
        filter_ratio: 3.0,
        slew_per_s: 0.002,
        reacquire: 0.5,
    };
    /// Outputs into a virtual cable (the streaming mix, the mic cable): VAC's render events wander by several ms (live
    /// traces in `tests/data`), so the loop acquires more gently.
    pub const VIRTUAL_OUTPUT: DriftTuning = DriftTuning { w_fast: 0.5, ..Self::DEFAULT };
}

impl Default for DriftTuning {
    fn default() -> Self {
        Self::DEFAULT
    }
}

pub const TARGET_MS: f64 = 20.0;
/// Target fill of readers that render into a virtual cable: VAC capture and render events both come in bursts (30 ms
/// peak to peak within 200 ms in the live traces), so 20 ms underruns.
pub const VIRTUAL_TARGET_MS: f64 = 30.0;
/// Target fill of the monitoring output. A 120 s live run at 20 ms had 4 underruns (3 in one stall) because VAC's clock
/// wanders by +-100 to 500 ppm; 25 ms adds 5 ms of latency to the monitor path.
pub const MONITOR_TARGET_MS: f64 = 25.0;
pub const MAX_MS: f64 = 80.0;
/// Smallest and largest `--buffer-ms` (the maximum fill is [`MAX_MS`], so the target must stay clear of it).
pub const BUFFER_MS_RANGE: (f64, f64) = (10.0, 60.0);

/// Process-wide `--buffer-ms` override (0 = none), read once when the graph builds its readers.
static BUFFER_OVERRIDE_MS: AtomicU64 = AtomicU64::new(0);

/// Sets the target fill of every output reader built afterwards (`None` restores the defaults).
pub fn set_buffer_override_ms(ms: Option<f64>) {
    BUFFER_OVERRIDE_MS.store(ms.unwrap_or(0.0).to_bits(), Ordering::Relaxed);
}

/// The target fill for an output whose default is `default_ms`, after the `--buffer-ms` override.
pub fn target_ms_or_override(default_ms: f64) -> f64 {
    match f64::from_bits(BUFFER_OVERRIDE_MS.load(Ordering::Relaxed)) {
        v if v >= BUFFER_MS_RANGE.0 => v,
        _ => default_ms,
    }
}

/// Health figures of one reader, readable from any thread.
pub struct ReaderStats {
    correction: AtomicF64,
    underruns: AtomicI64,
    dropped: AtomicI64,
    starved: AtomicBool,
    fill_ms: AtomicF64,
    settled: AtomicBool,
}

impl Default for ReaderStats {
    fn default() -> Self {
        ReaderStats {
            correction: AtomicF64::new(1.0),
            underruns: AtomicI64::new(0),
            dropped: AtomicI64::new(0),
            starved: AtomicBool::new(true),
            fill_ms: AtomicF64::new(0.0),
            settled: AtomicBool::new(false),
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

    /// Smoothed ring fill (milliseconds of source audio) the controller works on.
    pub fn fill_ms(&self) -> f64 {
        self.fill_ms.load()
    }

    /// The controller has locked: tracking bandwidth reached and the fill near the target.
    pub fn settled(&self) -> bool {
        self.settled.load(Ordering::Relaxed)
    }
}

pub struct DriftReader {
    ring: Consumer,
    work: Box<[f32]>,
    /// Frames in `work`; `work[0]` is the current interpolation base frame.
    work_frames: usize,
    /// Fractional read position relative to `work[0]`.
    frac: f64,
    /// Integral term of the PI controller: the drift estimate (correction - 1).
    integral: f64,
    /// Low-passed fill error (frames); `None` until the first measurement after (re)priming.
    fill_err: Option<f64>,
    /// Seconds of audio since the controller (re)entered acquisition.
    since_acquire: f64,
    /// Producer packet length (frames), learnt from consecutive write stamps.
    packet_frames: f64,
    last_stamp_w: u32,
    /// The last MEDIAN raw fill errors (frames), a ring indexed by `recent_at`.
    recent: [f64; MEDIAN],
    recent_at: usize,
    settled: bool,
    starved: bool,
    correction: f64,
    target_ms: f64,
    max_ms: f64,
    tuning: DriftTuning,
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
            fill_err: None,
            since_acquire: 0.0,
            packet_frames: 0.0,
            last_stamp_w: 0,
            recent: [0.0; MEDIAN],
            recent_at: 0,
            settled: false,
            starved: true,
            correction: 1.0,
            target_ms,
            max_ms,
            tuning: DriftTuning::DEFAULT,
            stats: Arc::new(ReaderStats::default()),
        }
    }

    /// Replaces the controller constants (the offline clock simulation).
    pub fn with_tuning(mut self, tuning: DriftTuning) -> Self {
        self.tuning = tuning;
        self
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
        self.fill_err = None;
        self.since_acquire = 0.0;
        self.packet_frames = 0.0;
        self.settled = false;
        self.correction = 1.0;
        self.starved = true;
        self.ring.clear();
        self.stats.correction.store(1.0);
        self.stats.starved.store(true, Ordering::Relaxed);
        self.stats.settled.store(false, Ordering::Relaxed);
        self.stats.fill_ms.store(0.0);
    }

    /// Whether the controller has locked (see [`ReaderStats::settled`]).
    pub fn is_settled(&self) -> bool {
        self.settled
    }

    /// Fills `dest` (interleaved stereo) completely at `out_rate`.
    pub fn read(&mut self, dest: &mut [f32], out_rate: u32) {
        self.read_at(dest, out_rate, clock_us());
    }

    /// [`DriftReader::read`] at an explicit wake-up time in [`clock_us`] microseconds (the offline clock simulation).
    pub fn read_at(&mut self, dest: &mut [f32], out_rate: u32, now_us: u64) {
        let mut frames = dest.len() / CHANNELS;
        let mut at = 0;
        while frames > 0 {
            let in_rate = self.in_rate(out_rate);
            let ratio = f64::from(in_rate) / f64::from(out_rate.max(1)) * (1.0 + MAX_CORRECTION);
            let fit = ((WORK_FRAMES as f64 - 3.0) / ratio).floor().max(1.0) as usize;
            let n = frames.min(fit).min(512);
            self.read_chunk(&mut dest[at * CHANNELS..(at + n) * CHANNELS], out_rate, now_us);
            at += n;
            frames -= n;
        }
        self.stats.correction.store(self.correction);
        self.stats.starved.store(self.starved, Ordering::Relaxed);
        self.stats.settled.store(self.settled, Ordering::Relaxed);
        let rate = f64::from(self.in_rate(out_rate));
        let target = rate * self.target_ms / 1000.0;
        self.stats.fill_ms.store((target + self.fill_err.unwrap_or(0.0)) / rate * 1000.0);
    }

    fn in_rate(&self, out_rate: u32) -> u32 {
        match self.ring.rate() {
            0 => out_rate.max(1),
            r => r,
        }
    }

    fn read_chunk(&mut self, dest: &mut [f32], out_rate: u32, now_us: u64) {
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

        // The producer's position, extrapolated from its last write (see the module docs): `ahead` frames were captured
        // since that write and are on their way.
        let rate = f64::from(in_rate);
        let (stamp_w, stamp_t) = self.ring.stamp();
        let packet = stamp_w.wrapping_sub(self.last_stamp_w);
        if packet != 0 {
            // Frames since the previous read: one packet or more, so an upper bound for the extrapolation.
            self.packet_frames = f64::from(packet).min(rate * 0.025);
            self.last_stamp_w = stamp_w;
        }
        let since_write = f64::from((now_us as u32).wrapping_sub(stamp_t) as i32).max(0.0) * 1e-6;
        let ahead = (since_write * rate).min(self.packet_frames * EXTRAPOLATE_PACKETS);
        // Starting fill: the target after this read, counting the frames on their way, but never less than one read.
        let start_fill = target_frames + read_frames.ceil() as usize;
        let keep = start_fill.saturating_sub(ahead as usize).max(read_frames.ceil() as usize + 1);

        if self.starved {
            // Wait for a cushion before (re)starting, so a dry source does not underrun every buffer.
            if available < start_fill {
                dest.fill(0.0);
                return;
            }
            self.starved = false;
            self.acquire();
            // Start exactly at the target latency; audio queued while idle is not counted as a drop.
            available -= self.ring.trim_to(keep);
        } else if available > max_frames {
            let dropped = self.ring.trim_to(keep);
            self.stats.dropped.fetch_add(dropped as i64, Ordering::Relaxed);
            available = self.ring.available();
            self.acquire();
        }

        // Fill left after this read, measured against the producer's extrapolated position.
        let queued = f64::from(stamp_w.wrapping_sub(self.ring.read_counter()) as i32);
        let fill = (queued + ahead).min(available as f64 + self.packet_frames * EXTRAPOLATE_PACKETS);
        // A late wake-up on either side is a one-off outlier, not a change of the fill: a running median removes it.
        self.recent[self.recent_at % MEDIAN] = fill - read_frames - target_frames as f64;
        self.recent_at += 1;
        let n = self.recent_at.min(MEDIAN);
        let mut sorted = self.recent;
        sorted[..n].sort_unstable_by(f64::total_cmp);
        let err = sorted[n / 2];
        let dt = frames as f64 / f64::from(out_rate);
        // Gain-scheduled PI (second order, damping zeta): wide while acquiring, then narrowing to the tracking bandwidth.
        let t = self.tuning;
        if self.fill_err.is_some_and(|f| f.abs() > t.reacquire * target_frames as f64) && self.since_acquire > t.t_fast {
            self.since_acquire = 0.0;
        }
        let w = if self.since_acquire <= t.t_fast {
            t.w_fast
        } else {
            (t.w_fast * (t.t_fast / self.since_acquire).powf(t.narrow_power)).max(t.w_slow)
        };
        // The fill low-pass follows the bandwidth: its pole stays filter_ratio times above the loop's.
        let tau = (1.0 / (t.filter_ratio * w)).max(TAU_FILL);
        let filtered = match self.fill_err {
            None => err,
            Some(f) => f + (err - f) * (dt / (tau + dt)),
        };
        self.fill_err = Some(filtered);
        self.since_acquire += dt;
        let kp = 2.0 * t.zeta * w / rate;
        let ki = w * w / rate;
        let integral = (self.integral + ki * filtered * dt).clamp(-INTEGRAL_LIMIT, INTEGRAL_LIMIT);
        let wanted = 1.0 + (kp * filtered + integral).clamp(-MAX_CORRECTION, MAX_CORRECTION);
        let slew = t.slew_per_s * dt;
        if (wanted - self.correction).abs() <= slew {
            self.integral = integral;
            self.correction = wanted;
        } else {
            // Slew-limited: hold the integral (anti-windup), or it overshoots once the correction catches up.
            self.correction += (wanted - self.correction).clamp(-slew, slew);
        }
        self.settled = self.since_acquire >= SETTLED_AFTER && filtered.abs() < SETTLED_FILL * target_frames as f64;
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

    /// (Re)enters acquisition after priming or a drop. The drift estimate (the integral) is kept: the clocks did not change.
    fn acquire(&mut self) {
        self.fill_err = None;
        self.since_acquire = 0.0;
        self.settled = false;
        self.recent_at = 0;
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
