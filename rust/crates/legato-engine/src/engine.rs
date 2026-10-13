//! The WASAPI engine: a supervisor thread (re)opens the eight streams to match the targets, survives device loss, and backs
//! off 3 s after a failure on the same device; the streams themselves run the graph on their own MMCSS threads.

use crate::endpoints::{ensure_com, DeviceWatch};
use crate::graph::{Bus, Graph, MIC};
use crate::wasapi::{self, State, Stream, StreamStatus, Work};
use legato_core::eq::EqValues;
use legato_core::mic::MicProcessing;
use legato_core::model::ChannelId;
use legato_platform::{
    AudioEngine, EngineTargets, GainTable, GlitchEvent, GlitchKind, MeterSnapshot, Slot, SlotStatus, StreamState, GLITCH_LOG_LEN,
};
use std::collections::VecDeque;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

const BACKOFF: Duration = Duration::from_secs(3);
const DRIFT_LOG_FIRST: Duration = Duration::from_secs(30);
const DRIFT_LOG_EVERY: Duration = Duration::from_secs(60);
/// How often the supervisor wakes (stream reconciling and the glitch log's time resolution).
const TICK: Duration = Duration::from_millis(250);

#[derive(Clone, Copy)]
pub enum LogLevel {
    Info,
    Warn,
}

pub type Logger = Arc<dyn Fn(LogLevel, &str) + Send + Sync>;

/// What `status()` reports for a slot.
#[derive(Default)]
struct SlotRec {
    device_id: Option<String>,
    device_name: Option<String>,
    live: Option<Arc<StreamStatus>>,
    last_error: Option<String>,
    last_attempt: Option<Instant>,
}

struct Inner {
    graph: Arc<Graph>,
    targets: Mutex<EngineTargets>,
    slots: Mutex<Vec<SlotRec>>,
    wake: Mutex<bool>,
    wake_cv: Condvar,
    shutdown: AtomicBool,
    /// Set by the notification client: the supervisor retries failed streams at once (the server re-enumerates on its own
    /// notification, through `EndpointSource::generation`, and sends new targets).
    devices_changed: Arc<AtomicBool>,
    log: Logger,
    /// The recent-glitch log, oldest first.
    glitches: Mutex<VecDeque<GlitchEvent>>,
}

impl Inner {
    fn wake(&self) {
        *self.wake.lock().unwrap_or_else(|e| e.into_inner()) = true;
        self.wake_cv.notify_all();
    }
}

/// The real-time engine (stage 2b-B). Construct, then `start()`; dropping it stops every stream.
pub struct WasapiEngine {
    inner: Arc<Inner>,
    supervisor: Mutex<Option<JoinHandle<()>>>,
    watch: Mutex<Option<DeviceWatch>>,
}

impl WasapiEngine {
    pub fn new(log: Logger) -> Self {
        WasapiEngine {
            inner: Arc::new(Inner {
                graph: Arc::new(Graph::new()),
                targets: Mutex::new(EngineTargets::default()),
                slots: Mutex::new((0..Slot::ALL.len()).map(|_| SlotRec::default()).collect()),
                wake: Mutex::new(false),
                wake_cv: Condvar::new(),
                shutdown: AtomicBool::new(false),
                devices_changed: Arc::new(AtomicBool::new(false)),
                log,
                glitches: Mutex::new(VecDeque::with_capacity(GLITCH_LOG_LEN)),
            }),
            supervisor: Mutex::new(None),
            watch: Mutex::new(None),
        }
    }

    pub fn graph(&self) -> &Arc<Graph> {
        &self.inner.graph
    }
}

impl Drop for WasapiEngine {
    fn drop(&mut self) {
        self.inner.shutdown.store(true, Ordering::SeqCst);
        self.inner.wake();
        if let Some(t) = self.supervisor.lock().unwrap_or_else(|e| e.into_inner()).take() {
            let _ = t.join();
        }
        self.watch.lock().unwrap_or_else(|e| e.into_inner()).take();
    }
}

fn slot_index(slot: Slot) -> usize {
    Slot::ALL.iter().position(|&s| s == slot).unwrap_or(0)
}

fn work_for(slot: Slot) -> Work {
    match slot {
        Slot::CaptureGame => Work::Capture(0),
        Slot::CaptureChat => Work::Capture(1),
        Slot::CaptureMedia => Work::Capture(2),
        Slot::CaptureAux => Work::Capture(3),
        Slot::CaptureMic => Work::Capture(MIC),
        Slot::OutputMonitor => Work::Render(Bus::Monitor),
        Slot::OutputStream => Work::Render(Bus::Stream),
        Slot::OutputMic => Work::Render(Bus::MicOut),
    }
}

fn bus_for(slot: Slot) -> Option<Bus> {
    match work_for(slot) {
        Work::Render(b) => Some(b),
        Work::Capture(_) => None,
    }
}

/// Counters the glitch log compares between ticks.
#[derive(Default)]
struct GlitchWatch {
    /// Per output: (underruns, dropped) per reader.
    readers: [Vec<(i64, i64)>; 3],
    /// Per slot: the stream status it counted (a reopened stream starts again from 0) and its device glitches.
    devices: Vec<(Option<Arc<StreamStatus>>, i64)>,
}

fn unix_ms() -> u64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_millis() as u64).unwrap_or(0)
}

/// Appends what changed since the last tick to the recent-glitch log (reader underruns and drops per source, device
/// discontinuities and starvation per stream).
fn watch_glitches(inner: &Inner, watch: &mut GlitchWatch, streams: &[Option<Stream>]) {
    let at = unix_ms();
    let mut events = Vec::new();
    for (slot, bus) in [(Slot::OutputMonitor, Bus::Monitor), (Slot::OutputStream, Bus::Stream), (Slot::OutputMic, Bus::MicOut)] {
        let now = inner.graph.reader_counters(bus);
        let prev = &mut watch.readers[bus as usize];
        prev.resize(now.len(), (0, 0));
        for (k, &(source, u, d)) in now.iter().enumerate() {
            let channel = ChannelId::EQ.get(source).copied();
            if u > prev[k].0 {
                events.push(GlitchEvent { at_unix_ms: at, slot, kind: GlitchKind::Underrun, channel, count: u - prev[k].0 });
            }
            if d > prev[k].1 {
                // Drops count frames; the log counts events, one per tick.
                events.push(GlitchEvent { at_unix_ms: at, slot, kind: GlitchKind::Drop, channel, count: 1 });
            }
            prev[k] = (u, d);
        }
    }
    watch.devices.resize(Slot::ALL.len(), (None, 0));
    for (i, &slot) in Slot::ALL.iter().enumerate() {
        let status = streams[i].as_ref().map(|s| s.status.clone());
        let (seen, last) = &mut watch.devices[i];
        let same = match (seen.as_ref(), status.as_ref()) {
            (Some(a), Some(b)) => Arc::ptr_eq(a, b),
            _ => false,
        };
        if !same {
            *seen = status.clone();
            *last = 0;
        }
        if let Some(s) = status {
            let g = s.glitches();
            if g > *last {
                let kind = if slot.is_render() { GlitchKind::DeviceStarved } else { GlitchKind::CaptureDiscontinuity };
                events.push(GlitchEvent { at_unix_ms: at, slot, kind, channel: None, count: g - *last });
                *last = g;
            }
        }
    }
    if events.is_empty() {
        return;
    }
    let mut log = inner.glitches.lock().unwrap_or_else(|e| e.into_inner());
    for e in events {
        if log.len() == GLITCH_LOG_LEN {
            log.pop_front();
        }
        log.push_back(e);
    }
}

fn supervisor(inner: Arc<Inner>) {
    ensure_com();
    let mut streams: Vec<Option<Stream>> = (0..Slot::ALL.len()).map(|_| None).collect();
    let mut watch = GlitchWatch::default();
    let mut next_drift_log = Instant::now() + DRIFT_LOG_FIRST;
    while !inner.shutdown.load(Ordering::SeqCst) {
        if inner.devices_changed.swap(false, Ordering::SeqCst) {
            // A device came or went: forget the back-off so a returning device reopens at once.
            for r in inner.slots.lock().unwrap_or_else(|e| e.into_inner()).iter_mut() {
                r.last_attempt = None;
            }
        }
        let targets = inner.targets.lock().unwrap_or_else(|e| e.into_inner()).clone();
        for (i, &slot) in Slot::ALL.iter().enumerate() {
            reconcile(&inner, slot, &mut streams[i], targets.for_slot(slot));
        }
        watch_glitches(&inner, &mut watch, &streams);
        if Instant::now() >= next_drift_log {
            next_drift_log = Instant::now() + DRIFT_LOG_EVERY;
            log_drift(&inner);
        }
        let mut woken = inner.wake.lock().unwrap_or_else(|e| e.into_inner());
        if !*woken {
            woken = inner.wake_cv.wait_timeout(woken, TICK).unwrap_or_else(|e| e.into_inner()).0;
        }
        *woken = false;
    }
    // Shut down: close every stream (each join waits for its audio thread).
    for s in streams.iter_mut() {
        s.take();
    }
}

fn reconcile(inner: &Inner, slot: Slot, current: &mut Option<Stream>, wanted: Option<&str>) {
    let idx = slot_index(slot);
    if let Some(s) = current.as_ref() {
        let same = wanted.is_some_and(|w| w.eq_ignore_ascii_case(&s.device_id));
        if same && s.status.state() == State::Running {
            return;
        }
        let failed = s.status.state() == State::Failed;
        let err = if failed { s.status.error() } else { None };
        (inner.log)(
            if failed { LogLevel::Warn } else { LogLevel::Info },
            &format!(
                "{}: closing stream on {}{}",
                slot.name(),
                s.info.device_name,
                err.as_deref().map(|e| format!(" (failed: {e})")).unwrap_or_default()
            ),
        );
        let id = s.device_id.clone();
        current.take(); // joins the audio thread
        let mut slots = inner.slots.lock().unwrap_or_else(|e| e.into_inner());
        let r = &mut slots[idx];
        r.live = None;
        r.device_id = Some(id);
        r.last_attempt = err.as_ref().map(|_| Instant::now());
        r.last_error = err;
    }
    let Some(wanted) = wanted else {
        let mut slots = inner.slots.lock().unwrap_or_else(|e| e.into_inner());
        slots[idx] = SlotRec::default();
        return;
    };
    {
        let slots = inner.slots.lock().unwrap_or_else(|e| e.into_inner());
        let r = &slots[idx];
        if r.last_error.is_some()
            && r.device_id.as_deref().is_some_and(|d| d.eq_ignore_ascii_case(wanted))
            && r.last_attempt.is_some_and(|t| t.elapsed() < BACKOFF)
        {
            return;
        }
    }
    match wasapi::open(wanted, slot.name(), work_for(slot), inner.graph.clone()) {
        Ok(stream) => {
            let i = &stream.info;
            (inner.log)(
                LogLevel::Info,
                &format!(
                    "{}: opened {} ({} Hz, {} ch, {}, buffer {} frames{})",
                    slot.name(),
                    i.device_name,
                    i.rate,
                    i.channels,
                    i.kind.name(),
                    i.buffer_frames,
                    if i.converted { ", converted by Windows" } else { "" }
                ),
            );
            let mut slots = inner.slots.lock().unwrap_or_else(|e| e.into_inner());
            slots[idx] = SlotRec {
                device_id: Some(wanted.to_string()),
                device_name: Some(i.device_name.clone()),
                live: Some(stream.status.clone()),
                last_error: None,
                last_attempt: Some(Instant::now()),
            };
            *current = Some(stream);
        }
        Err(e) => {
            (inner.log)(LogLevel::Warn, &format!("{}: cannot open {wanted}: {e}", slot.name()));
            let mut slots = inner.slots.lock().unwrap_or_else(|e| e.into_inner());
            let r = &mut slots[idx];
            *r = SlotRec {
                device_id: Some(wanted.to_string()),
                device_name: r.device_name.take(),
                live: None,
                last_error: Some(e),
                last_attempt: Some(Instant::now()),
            };
        }
    }
}

/// Drift and buffer health per output, so long sessions can be diagnosed from the log.
fn log_drift(inner: &Inner) {
    for (slot, bus) in [(Slot::OutputMonitor, Bus::Monitor), (Slot::OutputStream, Bus::Stream), (Slot::OutputMic, Bus::MicOut)] {
        let parts: Vec<String> = inner
            .graph
            .drift_report(bus)
            .into_iter()
            .map(|(i, ppm, u, d, fill, settled, target)| {
                let lock = if settled { "locked" } else { "acquiring" };
                format!("{}:{:+.0} ppm/u{u}/d{d}/fill {fill:.1} of {target:.0} ms/{lock}", ChannelId::EQ[i].name(), ppm)
            })
            .collect();
        if !parts.is_empty() {
            (inner.log)(LogLevel::Info, &format!("Drift {}: {}", slot.name(), parts.join(" ")));
        }
    }
}

impl AudioEngine for WasapiEngine {
    fn start(&self) {
        let mut sup = self.supervisor.lock().unwrap_or_else(|e| e.into_inner());
        if sup.is_some() {
            return;
        }
        let w = self.inner.clone();
        let wake: Arc<dyn Fn() + Send + Sync> = Arc::new(move || w.wake());
        match DeviceWatch::register(self.inner.devices_changed.clone(), wake) {
            Some(watch) => *self.watch.lock().unwrap_or_else(|e| e.into_inner()) = Some(watch),
            None => (self.inner.log)(LogLevel::Warn, "Could not register for device notifications; relying on polling."),
        }
        let inner = self.inner.clone();
        *sup = std::thread::Builder::new().name("engine-supervisor".into()).spawn(move || supervisor(inner)).ok();
    }

    fn status(&self) -> Vec<SlotStatus> {
        let slots = self.inner.slots.lock().unwrap_or_else(|e| e.into_inner());
        Slot::ALL
            .iter()
            .enumerate()
            .map(|(i, &slot)| {
                let r = &slots[i];
                let (state, error, rate) = match &r.live {
                    Some(l) => {
                        let st = match l.state() {
                            State::Starting => StreamState::Starting,
                            State::Running => StreamState::Running,
                            State::Failed => StreamState::Failed,
                            State::Stopped => StreamState::Stopped,
                        };
                        (st, l.error(), if st == StreamState::Running { l.rate() } else { 0 })
                    }
                    None if r.last_error.is_some() => (StreamState::Failed, r.last_error.clone(), 0),
                    None => (StreamState::Stopped, None, 0),
                };
                let (underruns, dropped, correction) = bus_for(slot).map(|b| self.inner.graph.reader_stats(b)).unwrap_or((0, 0, 1.0));
                let lock = bus_for(slot).and_then(|b| self.inner.graph.reader_lock(b));
                let target_ms = bus_for(slot).and_then(|b| self.inner.graph.reader_target(b));
                let device_glitches = Some(r.live.as_ref().map_or(0, |l| l.glitches()));
                SlotStatus {
                    slot,
                    device_id: r.device_id.clone(),
                    device_name: r.device_name.clone(),
                    state,
                    error,
                    sample_rate: rate,
                    underruns,
                    dropped_frames: dropped,
                    correction,
                    fill_ms: lock.map(|l| l.0),
                    drift_settled: lock.map(|l| l.1),
                    target_ms,
                    device_glitches,
                }
            })
            .collect()
    }

    fn take_meters(&self) -> MeterSnapshot {
        let mic_running = {
            let slots = self.inner.slots.lock().unwrap_or_else(|e| e.into_inner());
            slots[slot_index(Slot::CaptureMic)].live.as_ref().is_some_and(|l| l.state() == State::Running)
        };
        self.inner.graph.take_meters(mic_running)
    }

    fn set_gains(&self, gains: &GainTable) {
        self.inner.graph.set_gains(gains);
    }

    fn recent_glitches(&self) -> Vec<GlitchEvent> {
        self.inner.glitches.lock().unwrap_or_else(|e| e.into_inner()).iter().cloned().collect()
    }

    fn set_channel_eq(&self, channel: ChannelId, values: &EqValues) {
        self.inner.graph.set_channel_eq(channel, values);
    }

    fn set_mic_processing(&self, processing: &MicProcessing, mic_eq: &EqValues) {
        self.inner.graph.set_mic_processing(processing, mic_eq);
    }

    fn poke(&self) {
        self.inner.wake();
    }

    fn set_targets(&self, targets: &EngineTargets) {
        let mut t = self.inner.targets.lock().unwrap_or_else(|e| e.into_inner());
        if *t != *targets {
            *t = targets.clone();
            drop(t);
            self.inner.wake();
        }
    }
}
