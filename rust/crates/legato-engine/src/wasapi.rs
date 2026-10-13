//! Event-driven WASAPI shared-mode streams, each on its own MMCSS ("Pro Audio") thread.
//!
//! The thread opens the device itself (COM objects stay on the thread that made them), reports the result, then runs the
//! audio loop: wait for the device event, move one period between the device buffer and the graph. Format: the endpoint's
//! shared mix format (for VAC the cable's fixed 48 kHz format); if that cannot be used, float32 stereo at the mix rate with
//! Windows' converter (`AUTOCONVERTPCM`). Never exclusive mode, never a change to any device setting.

use crate::dsp::convert::{from_stereo, to_stereo, SampleKind};
use crate::dsp::denoise::NoiseSuppressor;
use crate::dsp::flush_denormals;
use crate::graph::{Bus, Graph};
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicU32, AtomicU8, Ordering};
use std::sync::mpsc;
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::Duration;
use windows::core::{HSTRING, PCWSTR};
use windows::Win32::Foundation::{CloseHandle, HANDLE, WAIT_OBJECT_0};
use windows::Win32::Media::Audio::{
    IAudioCaptureClient, IAudioClient, IAudioRenderClient, IMMDevice, IMMDeviceEnumerator, MMDeviceEnumerator,
    AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY, AUDCLNT_BUFFERFLAGS_SILENT, AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM,
    AUDCLNT_STREAMFLAGS_EVENTCALLBACK, AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, DEVICE_STATE_ACTIVE, WAVEFORMATEX, WAVEFORMATEXTENSIBLE,
    WAVEFORMATEXTENSIBLE_0,
};
use windows::Win32::Media::KernelStreaming::{KSDATAFORMAT_SUBTYPE_PCM, SPEAKER_FRONT_LEFT, SPEAKER_FRONT_RIGHT, WAVE_FORMAT_EXTENSIBLE};
use windows::Win32::Media::Multimedia::{KSDATAFORMAT_SUBTYPE_IEEE_FLOAT, WAVE_FORMAT_IEEE_FLOAT};
use windows::Win32::System::Com::{CoCreateInstance, CoInitializeEx, CoTaskMemFree, CoUninitialize, CLSCTX_ALL, COINIT_MULTITHREADED};
use windows::Win32::System::Threading::{
    AvRevertMmThreadCharacteristics, AvSetMmThreadCharacteristicsW, CreateEventW, SetEvent, WaitForSingleObject,
};

/// 20 ms device buffer (the shared engine period is 10 ms).
const BUFFER_DURATION_100NS: i64 = 20 * 10_000;
/// Render wake-ups after a start that may find the buffer empty without counting as a glitch (the pre-roll drains).
const SETTLE_WAKES: u32 = 5;
const WAVE_FORMAT_PCM: u16 = 1;
pub const AUDCLNT_E_DEVICE_INVALIDATED: i32 = 0x8889_0004_u32 as i32;
const E_ACCESSDENIED: i32 = 0x8007_0005_u32 as i32;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum State {
    Starting = 0,
    Running = 1,
    Failed = 2,
    Stopped = 3,
}

/// What one stream does with its device.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Work {
    /// Capture into the graph source (0 = Game .. 4 = Mic).
    Capture(usize),
    /// Render a graph output.
    Render(Bus),
}

/// Stream status shared with the supervisor.
pub struct StreamStatus {
    state: AtomicU8,
    rate: AtomicU32,
    error: Mutex<Option<String>>,
    /// Device-level glitches (see [`StreamStatus::glitches`]).
    glitches: AtomicI64,
}

impl StreamStatus {
    pub fn state(&self) -> State {
        match self.state.load(Ordering::Relaxed) {
            0 => State::Starting,
            1 => State::Running,
            2 => State::Failed,
            _ => State::Stopped,
        }
    }

    pub fn rate(&self) -> u32 {
        self.rate.load(Ordering::Relaxed)
    }

    /// Capture: packets Windows marked as a data discontinuity (audio lost before the mixer got it; the first packet after
    /// a start is not counted). Render: wake-ups that found the device buffer empty (the device played a gap; the first
    /// few wake-ups after a start are not counted).
    pub fn glitches(&self) -> i64 {
        self.glitches.load(Ordering::Relaxed)
    }

    pub fn error(&self) -> Option<String> {
        self.error.lock().unwrap_or_else(|e| e.into_inner()).clone()
    }

    fn fail(&self, msg: String) {
        *self.error.lock().unwrap_or_else(|e| e.into_inner()) = Some(msg);
        self.state.store(State::Failed as u8, Ordering::Relaxed);
    }
}

/// What the stream opened (for the log and the status).
#[derive(Clone, Debug)]
pub struct OpenInfo {
    pub device_name: String,
    pub rate: u32,
    pub channels: usize,
    pub kind: SampleKind,
    pub buffer_frames: u32,
    pub converted: bool,
}

/// An open stream: its thread, stop flag and wake event.
pub struct Stream {
    pub device_id: String,
    pub info: OpenInfo,
    pub status: Arc<StreamStatus>,
    stop: Arc<AtomicBool>,
    /// Owned here (closed after the thread is joined), so a late SetEvent never hits a reused handle.
    event: HANDLE,
    thread: Option<JoinHandle<()>>,
}

// SAFETY: `event` is a kernel event handle; handles are process-wide and usable from any thread.
unsafe impl Send for Stream {}

impl Drop for Stream {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::SeqCst);
        // SAFETY: `event` is a valid event handle owned by this Stream until the CloseHandle below.
        unsafe {
            let _ = SetEvent(self.event);
        }
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
        // SAFETY: the thread that waited on it has exited; nobody else holds the handle.
        unsafe {
            let _ = CloseHandle(self.event);
        }
    }
}

/// Opens `device_id` for `work` on a new audio thread. Blocks until the device is open (or failed, up to 5 s).
pub fn open(device_id: &str, label: &'static str, work: Work, graph: Arc<Graph>) -> Result<Stream, String> {
    // SAFETY: plain auto-reset, initially unsignalled, unnamed event.
    let event = unsafe { CreateEventW(None, false, false, PCWSTR::null()) }.map_err(|e| e.message())?;
    let status = Arc::new(StreamStatus {
        state: AtomicU8::new(State::Starting as u8),
        rate: AtomicU32::new(0),
        error: Mutex::new(None),
        glitches: AtomicI64::new(0),
    });
    let stop = Arc::new(AtomicBool::new(false));
    let (tx, rx) = mpsc::channel::<Result<OpenInfo, String>>();
    let id = device_id.to_string();
    let ev = event.0 as usize;
    let (st, sp) = (status.clone(), stop.clone());
    let thread = std::thread::Builder::new()
        .name(format!("wasapi-{label}"))
        .spawn(move || audio_thread(&id, work, graph, HANDLE(ev as *mut _), st, sp, tx))
        .map_err(|e| e.to_string());
    let thread = match thread {
        Ok(t) => t,
        Err(e) => {
            // SAFETY: the event was created above and nobody else has it.
            unsafe {
                let _ = CloseHandle(event);
            }
            return Err(e);
        }
    };
    let mut stream = Stream {
        device_id: device_id.to_string(),
        info: OpenInfo { device_name: String::new(), rate: 0, channels: 0, kind: SampleKind::Float32, buffer_frames: 0, converted: false },
        status,
        stop,
        event,
        thread: Some(thread),
    };
    match rx.recv_timeout(Duration::from_secs(5)) {
        Ok(Ok(info)) => {
            stream.info = info;
            Ok(stream)
        }
        Ok(Err(e)) => Err(e), // dropping `stream` joins the (finished) thread
        Err(_) => Err("The device did not open within 5 s.".into()),
    }
}

fn hr_message(e: &windows::core::Error) -> String {
    match e.code().0 {
        AUDCLNT_E_DEVICE_INVALIDATED => "Device was removed or changed (AUDCLNT_E_DEVICE_INVALIDATED).".into(),
        E_ACCESSDENIED => "Access denied. Check Windows microphone privacy settings (ms-settings:privacy-microphone).".into(),
        _ => format!("{} (0x{:08X})", e.message().trim(), e.code().0 as u32),
    }
}

struct Opened {
    client: IAudioClient,
    info: OpenInfo,
}

/// Format of a WAVEFORMATEX the engine can convert, else None.
///
/// # Safety
/// `fmt` must point to a valid WAVEFORMATEX (and a WAVEFORMATEXTENSIBLE when its tag says so).
unsafe fn describe(fmt: *const WAVEFORMATEX) -> Option<(SampleKind, usize, u32)> {
    // SAFETY: the caller guarantees `fmt` is valid; the packed fields are read by value.
    let (tag, channels, rate, bits, cb) = unsafe {
        let f = std::ptr::read_unaligned(fmt);
        (f.wFormatTag, usize::from(f.nChannels), f.nSamplesPerSec, f.wBitsPerSample, f.cbSize)
    };
    let pcm = |bits: u16| match bits {
        16 => Some(SampleKind::Pcm16),
        24 => Some(SampleKind::Pcm24),
        32 => Some(SampleKind::Pcm32),
        _ => None,
    };
    let kind = match tag {
        t if u32::from(t) == WAVE_FORMAT_IEEE_FLOAT && bits == 32 => Some(SampleKind::Float32),
        WAVE_FORMAT_PCM => pcm(bits),
        t if u32::from(t) == WAVE_FORMAT_EXTENSIBLE && cb >= 22 => {
            // SAFETY: an EXTENSIBLE tag with cbSize >= 22 means the full WAVEFORMATEXTENSIBLE is present.
            let ext = unsafe { std::ptr::read_unaligned(fmt as *const WAVEFORMATEXTENSIBLE) };
            let sub = ext.SubFormat;
            if sub == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT && bits == 32 {
                Some(SampleKind::Float32)
            } else if sub == KSDATAFORMAT_SUBTYPE_PCM {
                pcm(bits)
            } else {
                None
            }
        }
        _ => None,
    }?;
    (channels > 0 && rate > 0).then_some((kind, channels, rate))
}

fn float_stereo(rate: u32) -> WAVEFORMATEXTENSIBLE {
    WAVEFORMATEXTENSIBLE {
        Format: WAVEFORMATEX {
            wFormatTag: WAVE_FORMAT_EXTENSIBLE as u16,
            nChannels: 2,
            nSamplesPerSec: rate,
            nAvgBytesPerSec: rate * 8,
            nBlockAlign: 8,
            wBitsPerSample: 32,
            cbSize: 22,
        },
        Samples: WAVEFORMATEXTENSIBLE_0 { wValidBitsPerSample: 32 },
        dwChannelMask: SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT,
        SubFormat: KSDATAFORMAT_SUBTYPE_IEEE_FLOAT,
    }
}

/// Opens the device in shared, event-driven mode. Runs on the audio thread (COM initialised there).
fn open_device(device_id: &str, event: HANDLE) -> Result<Opened, String> {
    // SAFETY: COM is initialised (MTA) on this thread; every pointer passed below is valid for the call.
    unsafe {
        let en: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL).map_err(|e| hr_message(&e))?;
        let device: IMMDevice = en.GetDevice(&HSTRING::from(device_id)).map_err(|e| hr_message(&e))?;
        let state = device.GetState().map_err(|e| hr_message(&e))?;
        if state != DEVICE_STATE_ACTIVE {
            return Err(format!("Device is not active (state {}).", state.0));
        }
        let device_name = crate::endpoints::friendly_name(&device).unwrap_or_else(|| device_id.to_string());
        let client: IAudioClient = device.Activate(CLSCTX_ALL, None).map_err(|e| hr_message(&e))?;
        let mix = client.GetMixFormat().map_err(|e| hr_message(&e))?;
        let described = describe(mix);
        let mix_rate = std::ptr::read_unaligned(mix).nSamplesPerSec;
        let flags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK;
        let mut converted = false;
        let first = match described {
            Some(_) => client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, BUFFER_DURATION_100NS, 0, mix, None),
            None => Err(windows::core::Error::from_hresult(windows::core::HRESULT(0x8889_0008_u32 as i32))), // UNSUPPORTED_FORMAT
        };
        CoTaskMemFree(Some(mix as *const _));
        let (kind, channels, rate) = match (first, described) {
            (Ok(()), Some(d)) => d,
            (first, _) => {
                // The mix format is unusable (or refused): ask for float stereo at the mix rate and let Windows convert.
                // A failed Initialize leaves the client unusable, so activate a fresh one.
                let client2: IAudioClient = device.Activate(CLSCTX_ALL, None).map_err(|e| hr_message(&e))?;
                let want = float_stereo(if mix_rate > 0 { mix_rate } else { 48000 });
                let f = flags | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                client2.Initialize(AUDCLNT_SHAREMODE_SHARED, f, BUFFER_DURATION_100NS, 0, &want.Format, None).map_err(|e| {
                    let why = first.err().map(|e| hr_message(&e)).unwrap_or_default();
                    format!("Unsupported device format ({why}); float stereo also failed: {}", hr_message(&e))
                })?;
                converted = true;
                return finish(client2, event, device_name, (SampleKind::Float32, 2, want.Format.nSamplesPerSec), converted);
            }
        };
        finish(client, event, device_name, (kind, channels, rate), converted)
    }
}

fn finish(
    client: IAudioClient,
    event: HANDLE,
    device_name: String,
    fmt: (SampleKind, usize, u32),
    converted: bool,
) -> Result<Opened, String> {
    // SAFETY: `client` is initialised; `event` is a valid event handle that outlives the stream.
    unsafe {
        let buffer_frames = client.GetBufferSize().map_err(|e| hr_message(&e))?;
        client.SetEventHandle(event).map_err(|e| hr_message(&e))?;
        let (kind, channels, rate) = fmt;
        Ok(Opened { client, info: OpenInfo { device_name, rate, channels, kind, buffer_frames, converted } })
    }
}

#[allow(clippy::too_many_arguments)]
fn audio_thread(
    device_id: &str,
    work: Work,
    graph: Arc<Graph>,
    event: HANDLE,
    status: Arc<StreamStatus>,
    stop: Arc<AtomicBool>,
    tx: mpsc::Sender<Result<OpenInfo, String>>,
) {
    // SAFETY: initialises COM for this thread; balanced by CoUninitialize at the end.
    let com = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }.is_ok();
    flush_denormals();
    let opened = open_device(device_id, event);
    match opened {
        Err(e) => {
            status.fail(e.clone());
            let _ = tx.send(Err(e));
        }
        Ok(o) => {
            if matches!(work, Work::Capture(_)) {
                // FFT plans for this thread, before the real-time loop: any chain (not only the mic's) may hold a denoiser.
                NoiseSuppressor::warm_up_thread();
            }
            status.rate.store(o.info.rate, Ordering::Relaxed);
            let result = run(&o, work, &graph, event, &status, &stop, &tx);
            if let Err(e) = result {
                if !stop.load(Ordering::SeqCst) {
                    status.fail(e.clone());
                }
                let _ = tx.send(Err(e));
            }
            // SAFETY: stopping an initialised client is always allowed.
            unsafe {
                let _ = o.client.Stop();
            }
            if status.state() != State::Failed {
                status.state.store(State::Stopped as u8, Ordering::Relaxed);
            }
        }
    }
    if com {
        // SAFETY: balances the successful CoInitializeEx above; every COM object of this thread has been dropped by now
        // except `opened`, which is moved into the match arms and dropped there.
        unsafe { CoUninitialize() };
    }
}

fn run(
    o: &Opened,
    work: Work,
    graph: &Graph,
    event: HANDLE,
    status: &StreamStatus,
    stop: &AtomicBool,
    tx: &mpsc::Sender<Result<OpenInfo, String>>,
) -> Result<(), String> {
    let info = &o.info;
    let cap = (info.buffer_frames as usize).max(4096);
    let mut stereo = vec![0f32; cap * 2];
    let mut bytes = vec![0u8; cap * info.channels * info.kind.bytes()];
    // SAFETY (whole function): `o.client` is an initialised shared-mode client owned by this thread; buffer pointers returned
    // by GetBuffer are valid for the frame counts WASAPI reports until the matching ReleaseBuffer.
    unsafe {
        match work {
            Work::Capture(index) => {
                let capture: IAudioCaptureClient = o.client.GetService().map_err(|e| hr_message(&e))?;
                o.client.Start().map_err(|e| hr_message(&e))?;
                let mut src = graph.source(index); // owned for the stream's life: the lock is never taken in the loop
                status.state.store(State::Running as u8, Ordering::Relaxed);
                let _ = tx.send(Ok(info.clone()));
                let mmcss = mmcss_begin();
                let block_align = info.kind.bytes() * info.channels;
                let mut first_packet = true;
                let result = (|| -> Result<(), String> {
                    while !stop.load(Ordering::Relaxed) {
                        let w = WaitForSingleObject(event, 200);
                        if stop.load(Ordering::Relaxed) {
                            break;
                        }
                        if w != WAIT_OBJECT_0 {
                            continue;
                        }
                        loop {
                            let packet = capture.GetNextPacketSize().map_err(|e| hr_message(&e))?;
                            if packet == 0 {
                                break;
                            }
                            let mut data: *mut u8 = std::ptr::null_mut();
                            let mut frames = 0u32;
                            let mut flags = 0u32;
                            capture.GetBuffer(&mut data, &mut frames, &mut flags, None, None).map_err(|e| hr_message(&e))?;
                            let total = frames as usize;
                            if flags & (AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY.0 as u32) != 0 && !first_packet {
                                status.glitches.fetch_add(1, Ordering::Relaxed);
                            }
                            first_packet = false;
                            let silent = flags & (AUDCLNT_BUFFERFLAGS_SILENT.0 as u32) != 0 || data.is_null();
                            let mut done = 0;
                            while done < total {
                                let n = (total - done).min(cap);
                                let out = &mut stereo[..n * 2];
                                if silent {
                                    out.fill(0.0);
                                } else {
                                    let src_bytes = std::slice::from_raw_parts(data.add(done * block_align), n * block_align);
                                    to_stereo(src_bytes, info.kind, info.channels, n, out);
                                }
                                src.on_captured(out, info.rate);
                                done += n;
                            }
                            capture.ReleaseBuffer(frames).map_err(|e| hr_message(&e))?;
                        }
                    }
                    Ok(())
                })();
                mmcss_end(mmcss);
                result
            }
            Work::Render(bus) => {
                let render: IAudioRenderClient = o.client.GetService().map_err(|e| hr_message(&e))?;
                // Pre-roll silence so the first period does not glitch.
                let frames = info.buffer_frames;
                render.GetBuffer(frames).map_err(|e| hr_message(&e))?;
                render.ReleaseBuffer(frames, AUDCLNT_BUFFERFLAGS_SILENT.0 as u32).map_err(|e| hr_message(&e))?;
                let mut out = graph.output(bus); // owned for the stream's life
                out.reset();
                o.client.Start().map_err(|e| hr_message(&e))?;
                status.state.store(State::Running as u8, Ordering::Relaxed);
                let _ = tx.send(Ok(info.clone()));
                let mmcss = mmcss_begin();
                let block_align = info.kind.bytes() * info.channels;
                let mut wakes = 0u32;
                let result = (|| -> Result<(), String> {
                    while !stop.load(Ordering::Relaxed) {
                        let w = WaitForSingleObject(event, 200);
                        if stop.load(Ordering::Relaxed) {
                            break;
                        }
                        if w != WAIT_OBJECT_0 {
                            continue;
                        }
                        let padding = o.client.GetCurrentPadding().map_err(|e| hr_message(&e))?;
                        if padding == 0 && wakes >= SETTLE_WAKES {
                            status.glitches.fetch_add(1, Ordering::Relaxed);
                        }
                        wakes = wakes.saturating_add(1);
                        let avail = (info.buffer_frames.saturating_sub(padding) as usize).min(cap);
                        if avail == 0 {
                            continue;
                        }
                        let s = &mut stereo[..avail * 2];
                        out.fill(s, info.rate);
                        let b = &mut bytes[..avail * block_align];
                        from_stereo(s, b, info.kind, info.channels, avail);
                        let ptr = render.GetBuffer(avail as u32).map_err(|e| hr_message(&e))?;
                        std::ptr::copy_nonoverlapping(b.as_ptr(), ptr, b.len());
                        render.ReleaseBuffer(avail as u32, 0).map_err(|e| hr_message(&e))?;
                    }
                    Ok(())
                })();
                mmcss_end(mmcss);
                result
            }
        }
    }
}

fn mmcss_begin() -> Option<HANDLE> {
    let mut index = 0u32;
    // SAFETY: registers the calling thread with MMCSS; `index` outlives the call.
    unsafe { AvSetMmThreadCharacteristicsW(windows::core::w!("Pro Audio"), &mut index) }.ok()
}

fn mmcss_end(h: Option<HANDLE>) {
    if let Some(h) = h {
        // SAFETY: `h` came from AvSetMmThreadCharacteristicsW on this thread.
        unsafe {
            let _ = AvRevertMmThreadCharacteristics(h);
        }
    }
}
