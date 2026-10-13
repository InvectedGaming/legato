//! The mixing graph without devices: five sources, eleven rings, three outputs. The WASAPI threads call
//! [`SourceProc::on_captured`] and [`OutputProc::fill`]; the offline render test calls them directly.
//!
//! ```text
//!   Monitor (headphones) = sum(Game..Aux monitor gain, ChatMix included) + mic sidetone, times master monitor, clipped
//!   Stream  (VAC Line 6) = sum(Game..Aux stream gain) + mic stream, times master stream, clipped
//!   Mic out (VAC Line 5) = processed mic times the mic main fader, clipped
//! ```
//!
//! Gains come in as atomics (13 floats; a torn read across them only shifts one ramp by a buffer), EQ and mic chain
//! parameters through mailboxes, and each processor is owned by exactly one audio thread at a time (the stream holds its
//! `Mutex` guard for its whole life, so the lock is taken once at stream start and never on the audio path).

use crate::dsp::cells::{AtomicF32, PeakCell};
use crate::dsp::convert::{mix_ramp, ramp_and_clip};
use crate::dsp::drift::{target_ms_or_override, DriftReader, DriftTuning, ReaderStats, MAX_MS, MONITOR_TARGET_MS, VIRTUAL_TARGET_MS};
use crate::dsp::eq::{EqParams, EqProcessor};
use crate::dsp::mailbox::{mailbox, Reader, Writer};
use crate::dsp::mic::{MicChain, MicChainConfig, MicMeterCells};
use crate::dsp::ring::{clock_us, ring, Consumer, Producer};
use crate::dsp::{CHANNELS, MAX_BLOCK};
use legato_core::eq::EqValues;
use legato_core::mic::MicProcessing;
use legato_core::model::ChannelId;
use legato_platform::{GainTable, MeterSnapshot, MicMeters};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};

pub const SOURCE_COUNT: usize = 5;
pub const MIC: usize = 4;
/// Ring capacity: 32768 frames (680 ms at 48 kHz, 170 ms at 192 kHz), well above the 80 ms the reader allows.
pub const RING_FRAMES: usize = 32768;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Bus {
    Monitor,
    Stream,
    MicOut,
}

impl Bus {
    pub const ALL: [Bus; 3] = [Bus::Monitor, Bus::Stream, Bus::MicOut];

    fn index(self) -> usize {
        self as usize
    }
}

/// The gain table as atomics.
#[derive(Default)]
pub struct GainCells {
    monitor: [AtomicF32; SOURCE_COUNT],
    stream: [AtomicF32; SOURCE_COUNT],
    master_monitor: AtomicF32,
    master_stream: AtomicF32,
    mic_out: AtomicF32,
}

impl GainCells {
    pub fn set(&self, g: &GainTable) {
        for i in 0..SOURCE_COUNT {
            self.monitor[i].store(sane(g.monitor[i]));
            self.stream[i].store(sane(g.stream[i]));
        }
        self.master_monitor.store(sane(g.master_monitor));
        self.master_stream.store(sane(g.master_stream));
        self.mic_out.store(sane(g.mic_out));
    }

    fn source(&self, i: usize, bus: Bus) -> f32 {
        match bus {
            Bus::Monitor => self.monitor[i].load(),
            Bus::Stream => self.stream[i].load(),
            Bus::MicOut => 1.0,
        }
    }

    fn master(&self, bus: Bus) -> f32 {
        match bus {
            Bus::Monitor => self.master_monitor.load(),
            Bus::Stream => self.master_stream.load(),
            Bus::MicOut => self.mic_out.load(),
        }
    }
}

/// Gains are faders: finite and within 0..1 (anything else is treated as silence or unity).
fn sane(g: f32) -> f32 {
    if g.is_finite() {
        g.clamp(0.0, 1.0)
    } else {
        0.0
    }
}

/// Control-side end of a channel's EQ mailbox, with the last value sent.
type EqSender = (Writer<Option<EqParams>>, Option<EqParams>);

/// What the control side and the audio threads share.
pub struct Shared {
    pub gains: GainCells,
    /// Pre-fader peaks of Game..Mic (the raw input, before EQ or mic processing).
    pub source_meters: [PeakCell; SOURCE_COUNT],
    /// Post-fader peaks of the three outputs.
    pub output_meters: [PeakCell; 3],
    /// Post-fader send peaks of Game..Mic into the monitoring (`[0]`) and streaming (`[1]`) mixes: after EQ / mic chain
    /// and the channel fader, before the master fader.
    pub send_meters: [[PeakCell; SOURCE_COUNT]; 2],
    /// Game..Mic went over full scale before the fader since the last take (input peak at 0 dBFS or the EQ over it).
    pub clip: [AtomicBool; SOURCE_COUNT],
    pub mic: Arc<MicMeterCells>,
    /// Reader health per output (Monitor and Stream: Game..Mic; MicOut: the mic).
    pub reader_stats: [Vec<Arc<ReaderStats>>; 3],
}

/// One capture source: meters, EQ or mic chain, and one ring per consumer.
pub struct SourceProc {
    index: usize,
    producers: Vec<Producer>,
    eq: Option<(EqProcessor, Reader<Option<EqParams>>)>,
    chain: Option<(MicChain, Reader<MicChainConfig>)>,
    buf: Box<[f32]>,
    shared: Arc<Shared>,
}

impl SourceProc {
    /// Handles one captured buffer (interleaved stereo at `rate`). Never allocates.
    pub fn on_captured(&mut self, stereo: &[f32], rate: u32) {
        self.on_captured_at(stereo, rate, clock_us());
    }

    /// [`SourceProc::on_captured`] at an explicit time in [`clock_us`] microseconds (offline renders run on a virtual
    /// clock, so the drift readers do not see the test's own processing time as capture timing).
    pub fn on_captured_at(&mut self, stereo: &[f32], rate: u32, now_us: u64) {
        for block in stereo.chunks(MAX_BLOCK * CHANNELS) {
            self.block(block, rate, now_us);
        }
    }

    fn block(&mut self, input: &[f32], rate: u32, now_us: u64) {
        let n = input.len() - input.len() % CHANNELS;
        if n == 0 {
            return;
        }
        let input = &input[..n];
        self.shared.source_meters[self.index].push_peak(input); // raw level, before EQ / mic processing
        let mut clipped = input.iter().any(|s| s.abs() >= 1.0);
        let buf = &mut self.buf[..n];
        buf.copy_from_slice(input);
        if let Some((eq, rx)) = &mut self.eq {
            let (values, fresh) = rx.fetch();
            if fresh {
                eq.set(values);
            }
            eq.prepare(rate);
            eq.process(buf);
            clipped |= eq.went_over();
        }
        if clipped {
            self.shared.clip[self.index].store(true, Ordering::Relaxed);
        }
        if let Some((chain, rx)) = &mut self.chain {
            let (cfg, fresh) = rx.fetch();
            if fresh {
                chain.configure(cfg);
            }
            chain.process(buf, rate);
        }
        for p in &self.producers {
            p.set_rate(rate);
            p.write_at(buf, now_us);
        }
    }

    /// The source index (0 = Game .. 4 = Mic).
    pub fn index(&self) -> usize {
        self.index
    }
}

/// One render output: a drift-correcting reader per source plus the gain ramp state.
pub struct OutputProc {
    bus: Bus,
    readers: Vec<DriftReader>,
    prev_gain: [f32; SOURCE_COUNT],
    prev_master: f32,
    tmp: Box<[f32]>,
    shared: Arc<Shared>,
}

impl OutputProc {
    /// Drops queued audio and re-primes every reader (an output stream starts).
    pub fn reset(&mut self) {
        for r in &mut self.readers {
            r.reset();
        }
    }

    /// Fills `buf` (interleaved stereo at `rate`) completely. Never allocates.
    pub fn fill(&mut self, buf: &mut [f32], rate: u32) {
        self.fill_at(buf, rate, clock_us());
    }

    /// [`OutputProc::fill`] at an explicit time in [`clock_us`] microseconds (see [`SourceProc::on_captured_at`]).
    pub fn fill_at(&mut self, buf: &mut [f32], rate: u32, now_us: u64) {
        for block in buf.chunks_mut(MAX_BLOCK * CHANNELS) {
            self.block(block, rate, now_us);
        }
    }

    fn block(&mut self, buf: &mut [f32], rate: u32, now_us: u64) {
        let g = &self.shared.gains;
        if self.bus == Bus::MicOut {
            self.readers[0].read_at(buf, rate, now_us);
            let master = g.master(Bus::MicOut);
            ramp_and_clip(buf, self.prev_master, master);
            self.prev_master = master;
        } else {
            buf.fill(0.0);
            let tmp = &mut self.tmp[..buf.len()];
            for (i, reader) in self.readers.iter_mut().enumerate() {
                // Always read, even at zero gain, so the ring stays drained and in sync.
                reader.read_at(tmp, rate, now_us);
                let target = g.source(i, self.bus);
                if let Some(cells) = self.shared.send_meters.get(self.bus.index()) {
                    cells[i].push(peak_of(tmp) * self.prev_gain[i].max(target));
                }
                mix_ramp(tmp, buf, self.prev_gain[i], target);
                self.prev_gain[i] = target;
            }
            let master = g.master(self.bus);
            ramp_and_clip(buf, self.prev_master, master);
            self.prev_master = master;
        }
        self.shared.output_meters[self.bus.index()].push_peak(buf);
    }

    pub fn bus(&self) -> Bus {
        self.bus
    }
}

/// Largest absolute sample.
fn peak_of(samples: &[f32]) -> f32 {
    samples.iter().fold(0f32, |m, s| m.max(s.abs()))
}

/// The monitoring output plays on a hardware clock; the streaming mix and the mic cable render into virtual cables, whose
/// bursty timing needs a deeper cushion and a gentler loop (BEHAVIOUR.md 4.1).
fn reader_for(bus: Bus, rx: Consumer) -> DriftReader {
    match bus {
        Bus::Monitor => DriftReader::with_limits(rx, target_ms_or_override(MONITOR_TARGET_MS), MAX_MS),
        Bus::Stream | Bus::MicOut => {
            DriftReader::with_limits(rx, target_ms_or_override(VIRTUAL_TARGET_MS), MAX_MS).with_tuning(DriftTuning::VIRTUAL_OUTPUT)
        }
    }
}

/// The whole graph plus its control side.
pub struct Graph {
    pub shared: Arc<Shared>,
    sources: Vec<Mutex<SourceProc>>,
    outputs: Vec<Mutex<OutputProc>>,
    eq_tx: Mutex<Vec<EqSender>>,
    mic_tx: Mutex<(Writer<MicChainConfig>, Option<MicChainConfig>)>,
}

impl Default for Graph {
    fn default() -> Self {
        Self::new()
    }
}

impl Graph {
    pub fn new() -> Self {
        let mut producers: Vec<Vec<Producer>> = (0..SOURCE_COUNT).map(|_| Vec::new()).collect();
        let mut readers: [Vec<DriftReader>; 3] = Default::default();
        for (i, p) in producers.iter_mut().enumerate() {
            for bus in [Bus::Monitor, Bus::Stream] {
                let (tx, rx) = ring(RING_FRAMES);
                p.push(tx);
                readers[bus.index()].push(reader_for(bus, rx));
            }
            if i == MIC {
                let (tx, rx) = ring(RING_FRAMES);
                p.push(tx);
                readers[Bus::MicOut.index()].push(reader_for(Bus::MicOut, rx));
            }
        }
        let reader_stats = [0, 1, 2].map(|b| readers[b].iter().map(DriftReader::stats).collect());
        let mic_meters = Arc::new(MicMeterCells::default());
        let shared = Arc::new(Shared {
            gains: GainCells::default(),
            source_meters: Default::default(),
            output_meters: Default::default(),
            send_meters: Default::default(),
            clip: Default::default(),
            mic: mic_meters.clone(),
            reader_stats,
        });
        let mut eq_tx = Vec::new();
        let (mic_writer, mic_reader) = mailbox(MicChainConfig::off());
        let mut mic_reader = Some(mic_reader);
        let sources = producers
            .into_iter()
            .enumerate()
            .map(|(i, producers)| {
                let eq = if i < MIC {
                    let (w, r) = mailbox(Some(EqParams::from_values(&EqValues::default())));
                    eq_tx.push((w, None));
                    let mut p = EqProcessor::new();
                    p.set(Some(EqParams::from_values(&EqValues::default())));
                    Some((p, r))
                } else {
                    None
                };
                let chain = (i == MIC).then(|| (MicChain::with_meters(mic_meters.clone()), mic_reader.take().expect("one mic")));
                Mutex::new(SourceProc {
                    index: i,
                    producers,
                    eq,
                    chain,
                    buf: vec![0.0; MAX_BLOCK * CHANNELS].into_boxed_slice(),
                    shared: shared.clone(),
                })
            })
            .collect();
        let outputs = Bus::ALL
            .into_iter()
            .zip(readers)
            .map(|(bus, readers)| {
                Mutex::new(OutputProc {
                    bus,
                    readers,
                    prev_gain: [0.0; SOURCE_COUNT],
                    prev_master: 0.0,
                    tmp: vec![0.0; MAX_BLOCK * CHANNELS].into_boxed_slice(),
                    shared: shared.clone(),
                })
            })
            .collect();
        Graph { shared, sources, outputs, eq_tx: Mutex::new(eq_tx), mic_tx: Mutex::new((mic_writer, None)) }
    }

    /// The source processor for one capture stream (held by its thread for the stream's life).
    pub fn source(&self, index: usize) -> MutexGuard<'_, SourceProc> {
        self.sources[index].lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn output(&self, bus: Bus) -> MutexGuard<'_, OutputProc> {
        self.outputs[bus.index()].lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn set_gains(&self, g: &GainTable) {
        self.shared.gains.set(g);
    }

    /// EQ of an app channel (Game..Aux); ignored for others. Unchanged values are not re-sent (no needless crossfade).
    pub fn set_channel_eq(&self, channel: ChannelId, values: &EqValues) {
        if !channel.is_app() {
            return;
        }
        let p = Some(EqParams::from_values(values));
        let mut tx = self.eq_tx.lock().unwrap_or_else(|e| e.into_inner());
        let (w, last) = &mut tx[channel.index()];
        if *last != p {
            w.publish(p);
            *last = p;
        }
    }

    pub fn set_mic_processing(&self, processing: &MicProcessing, mic_eq: &EqValues) {
        let cfg = MicChainConfig::from_settings(processing, Some(mic_eq));
        let mut tx = self.mic_tx.lock().unwrap_or_else(|e| e.into_inner());
        if tx.1 != Some(cfg) {
            tx.0.publish(cfg);
            tx.1 = Some(cfg);
        }
    }

    /// Peaks since the last take (sources pre-fader, outputs post-fader) and the mic-processing meters.
    pub fn take_meters(&self, mic_running: bool) -> MeterSnapshot {
        let s = &self.shared;
        let mic = s.mic.take();
        MeterSnapshot {
            sources: [0, 1, 2, 3, 4].map(|i| s.source_meters[i].take()),
            sends: Some([0, 1].map(|b| [0, 1, 2, 3, 4].map(|i| s.send_meters[b][i].take()))),
            clip: Some([0, 1, 2, 3, 4].map(|i| s.clip[i].swap(false, Ordering::Relaxed))),
            monitor: s.output_meters[0].take(),
            stream: s.output_meters[1].take(),
            mic_out: s.output_meters[2].take(),
            mic: if mic_running { mic } else { MicMeters::IDLE },
        }
    }

    /// (underruns, dropped frames, correction) of an output: sums, and the largest correction (as .NET reports).
    pub fn reader_stats(&self, bus: Bus) -> (i64, i64, f64) {
        let rs = &self.shared.reader_stats[bus.index()];
        let u = rs.iter().map(|r| r.underruns()).sum();
        let d = rs.iter().map(|r| r.dropped()).sum();
        let c = rs.iter().map(|r| r.correction()).fold(f64::NEG_INFINITY, f64::max);
        (u, d, if c.is_finite() { c } else { 1.0 })
    }

    /// (lowest fill in ms, all settled) over the readers of an output that are playing; `None` when none is.
    pub fn reader_lock(&self, bus: Bus) -> Option<(f64, bool)> {
        self.shared.reader_stats[bus.index()].iter().filter(|r| !r.starved()).fold(None, |acc, r| {
            let (fill, settled) = acc.unwrap_or((f64::INFINITY, true));
            Some((fill.min(r.fill_ms()), settled && r.settled()))
        })
    }

    /// The largest current (adaptive) target fill in ms over the readers of an output that are playing; `None` when none is.
    pub fn reader_target(&self, bus: Bus) -> Option<f64> {
        self.shared.reader_stats[bus.index()].iter().filter(|r| !r.starved()).map(|r| r.target_ms()).reduce(f64::max)
    }

    /// (source index, underruns, dropped frames) of every reader of an output, playing or not (the glitch log diffs them).
    pub fn reader_counters(&self, bus: Bus) -> Vec<(usize, i64, i64)> {
        self.shared.reader_stats[bus.index()]
            .iter()
            .enumerate()
            .map(|(i, r)| (if bus == Bus::MicOut { MIC } else { i }, r.underruns(), r.dropped()))
            .collect()
    }

    /// Per-source drift figures of an output for the log: (source index, ppm, underruns, dropped, fill ms, settled, target
    /// ms) of the readers that play.
    #[allow(clippy::type_complexity)]
    pub fn drift_report(&self, bus: Bus) -> Vec<(usize, f64, i64, i64, f64, bool, f64)> {
        self.shared.reader_stats[bus.index()]
            .iter()
            .enumerate()
            .filter(|(_, r)| !r.starved())
            .map(|(i, r)| {
                let source = if bus == Bus::MicOut { MIC } else { i };
                (source, (r.correction() - 1.0) * 1e6, r.underruns(), r.dropped(), r.fill_ms(), r.settled(), r.target_ms())
            })
            .collect()
    }
}
