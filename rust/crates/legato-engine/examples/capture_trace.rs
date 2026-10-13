//! Diagnostic: records the packet timing of one capture endpoint (shared mode, event-driven, MMCSS "Pro Audio", like the
//! engine) as `delta_us,frames,flags` lines, the format of `tests/data`. Reading a capture endpoint in shared mode is
//! passive: other clients of the device are not affected.
//!
//! `cargo run --release -p legato-engine --example capture_trace -- <endpoint id> <seconds> <out.csv> [buffer ms, 20]`

#[cfg(windows)]
fn main() {
    use std::io::Write;
    use std::time::Instant;
    use windows::core::{HSTRING, PCWSTR};
    use windows::Win32::Foundation::WAIT_OBJECT_0;
    use windows::Win32::Media::Audio::{
        IAudioCaptureClient, IAudioClient, IMMDeviceEnumerator, MMDeviceEnumerator, AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY,
        AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
    };
    use windows::Win32::System::Com::{CoCreateInstance, CoInitializeEx, CLSCTX_ALL, COINIT_MULTITHREADED};
    use windows::Win32::System::Threading::{AvSetMmThreadCharacteristicsW, CreateEventW, WaitForSingleObject};

    let args: Vec<String> = std::env::args().collect();
    let (id, secs, out) = (&args[1], args[2].parse::<f64>().expect("seconds"), &args[3]);
    let buffer_ms: i64 = args.get(4).and_then(|v| v.parse().ok()).unwrap_or(20);
    // SAFETY: COM initialised on this thread; every pointer passed is valid for its call; the capture buffer is read only
    // between GetBuffer and ReleaseBuffer.
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED).ok().expect("COM");
        let en: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL).expect("enumerator");
        let device = en.GetDevice(&HSTRING::from(id.as_str())).expect("device");
        let client: IAudioClient = device.Activate(CLSCTX_ALL, None).expect("activate");
        let mix = client.GetMixFormat().expect("mix format");
        let event = CreateEventW(None, false, false, PCWSTR::null()).expect("event");
        client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, buffer_ms * 10_000, 0, mix, None).expect("init");
        client.SetEventHandle(event).expect("event handle");
        let capture: IAudioCaptureClient = client.GetService().expect("capture client");
        let mut idx = 0u32;
        let _mm = AvSetMmThreadCharacteristicsW(windows::core::w!("Pro Audio"), &mut idx);
        let bytes_per_frame = usize::from((*mix).nBlockAlign);
        client.Start().expect("start");
        let t0 = Instant::now();
        let mut last = 0u128;
        let mut lines = Vec::new();
        while t0.elapsed().as_secs_f64() < secs {
            if WaitForSingleObject(event, 200) != WAIT_OBJECT_0 {
                lines.push(format!("{},0,timeout", t0.elapsed().as_micros() - last));
                continue;
            }
            loop {
                let n = capture.GetNextPacketSize().expect("packet");
                if n == 0 {
                    break;
                }
                let mut data = std::ptr::null_mut();
                let (mut frames, mut flags) = (0u32, 0u32);
                capture.GetBuffer(&mut data, &mut frames, &mut flags, None, None).expect("get");
                let peak = if data.is_null() {
                    0.0
                } else {
                    let s = std::slice::from_raw_parts(data as *const f32, frames as usize * bytes_per_frame / 4);
                    s.iter().fold(0f32, |m, v| m.max(v.abs()))
                };
                capture.ReleaseBuffer(frames).expect("release");
                let now = t0.elapsed().as_micros();
                let disc = if flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY.0 as u32 != 0 { "disc" } else { "" };
                lines.push(format!("{},{frames},{flags}{disc},{peak:.3}", now - last));
                last = now;
            }
        }
        client.Stop().ok();
        let mut f = std::fs::File::create(out).expect("out");
        writeln!(f, "# delta_us,frames,flags,peak (capture trace of {id})").ok();
        for l in lines {
            writeln!(f, "{l}").ok();
        }
    }
}

#[cfg(not(windows))]
fn main() {}
