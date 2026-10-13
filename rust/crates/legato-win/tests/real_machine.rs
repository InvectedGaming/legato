//! Integration tests against the real Windows machine. All `#[ignore]`d: run them on purpose with
//! `cargo test -p legato-win --test real_machine -- --ignored --test-threads=1 --nocapture`.
//!
//! They only read: endpoints, defaults, formats, sessions, the routing of a throwaway child process (this test binary,
//! playing silence) and a helper ping. The one write is the routing round trip of that child's own pid, which is reset at
//! the end. Nothing calls ClearAll, rename or restore, and no default device is changed.

#![cfg(windows)]
#![warn(clippy::undocumented_unsafe_blocks)]

use legato_core::devices::{self, Flow};
use legato_core::model::ChannelId;
use legato_platform::{EndpointSource, RenameHelper, RoutingStore, SessionSource};
use legato_win::{PipeHelper, WinAudio};
use std::time::{Duration, Instant};

const CHILD_ENV: &str = "LEGATO_SILENCE_CHILD";

#[test]
#[ignore = "reads the real machine's endpoints"]
fn enumeration_shape() {
    let audio = WinAudio::start().expect("COM worker");
    let src = audio.endpoints();
    let all = src.endpoints();
    assert!(!all.is_empty(), "no endpoints at all");
    for e in &all {
        println!(
            "{:7} {:6} {:60} desc={:?} iface={:?}",
            if e.flow == Flow::Render { "render" } else { "capture" },
            if e.active { "active" } else { "-" },
            e.friendly_name,
            e.description,
            e.interface_name
        );
    }
    let map = devices::map_vac(&all);
    println!("problems: {:?}", map.problems);
    let mut render_lines: Vec<i64> = Vec::new();
    let mut capture_lines: Vec<i64> = Vec::new();
    for e in all.iter().filter(|e| e.active && devices::vac_owns(e)) {
        if let Some(n) = devices::line_number(e) {
            if e.flow == Flow::Render {
                render_lines.push(n);
            } else {
                capture_lines.push(n);
            }
        }
    }
    render_lines.sort();
    capture_lines.sort();
    println!("VAC render lines {render_lines:?}, capture lines {capture_lines:?}");
    assert_eq!(render_lines, vec![1, 2, 3, 4, 5, 6], "6 active VAC render lines");
    assert_eq!(capture_lines, vec![1, 2, 3, 4, 5, 6], "6 active VAC capture lines");
    for c in ChannelId::ALL {
        let ce = map.get(c).expect("channel mapped");
        assert!(ce.is_complete(), "{} mapped to an active render and capture endpoint", c.name());
        println!(
            "{:7} -> Line {} render {} / capture {}",
            c.name(),
            ce.line,
            ce.render.as_ref().unwrap().id,
            ce.capture.as_ref().unwrap().id
        );
    }
    let outs = devices::real_devices(&all, Flow::Render, &map);
    let ins = devices::real_devices(&all, Flow::Capture, &map);
    assert!(outs.iter().any(|e| e.friendly_name.to_lowercase().contains("arctis")), "an Arctis output");
    assert!(ins.iter().any(|e| e.friendly_name.to_lowercase().contains("solocast")), "a SoloCast input");
    assert!(outs.iter().chain(&ins).all(|e| !map.is_vac(&e.id)), "real devices exclude VAC");
    let dr = src.default_endpoint(Flow::Render).expect("default render");
    let dc = src.default_endpoint(Flow::Capture).expect("default capture");
    println!("defaults: render {dr}, capture {dc}");
    let f = src.format(&dr).expect("format of the default render endpoint");
    println!("default render format: {f:?}");
    assert!(f.sample_rate >= 8000 && f.channels >= 1);
}

#[test]
#[ignore = "reads the real machine's audio sessions"]
fn sessions_read() {
    let audio = WinAudio::start().expect("COM worker");
    let s = audio.sessions().sessions();
    for x in &s {
        println!("{:6} {:24} {:30} active={} on {:?}", x.pid, x.process_name, x.display_name, x.active, x.device_ids);
    }
    assert!(s.iter().all(|x| x.pid != 0 && x.pid != std::process::id()));
    assert!(s.iter().all(|x| !x.device_ids.is_empty()));
}

#[test]
#[ignore = "pings the installed rename helper (read-only)"]
fn helper_ping_only() {
    let (svc, exe) = legato_win::helper_service_facts();
    println!("service: {svc:?}; expected image {exe:?}");
    match PipeHelper::new().ping() {
        Ok(i) => println!("helper available: {i:?}"),
        Err(e) => println!("helper unavailable: {e:?}"),
    }
}

/// Not a test on its own: the child process of `routing_round_trip_on_throwaway_process`. Plays silence on the default
/// render endpoint for up to 30 s.
#[test]
#[ignore = "child process of the routing round trip"]
fn silence_child() {
    if std::env::var(CHILD_ENV).is_err() {
        return;
    }
    silence::play(Duration::from_secs(30));
}

#[test]
#[ignore = "routes and resets one throwaway child process (its own pid only)"]
fn routing_round_trip_on_throwaway_process() {
    let audio = WinAudio::start().expect("COM worker");
    let all = audio.endpoints().endpoints();
    let map = devices::map_vac(&all);
    let target = map.render_id(ChannelId::Aux).expect("VAC Line 4 render").to_string();
    let mut child = std::process::Command::new(std::env::current_exe().unwrap())
        .args(["silence_child", "--exact", "--ignored", "--nocapture", "--test-threads=1"])
        .env(CHILD_ENV, "1")
        .stdout(std::process::Stdio::null())
        .spawn()
        .expect("spawn the silence child");
    let pid = child.id();
    let sessions = audio.sessions();
    let deadline = Instant::now() + Duration::from_secs(15);
    let mut seen = None;
    while Instant::now() < deadline {
        if let Some(s) = sessions.sessions().into_iter().find(|s| s.pid == pid) {
            seen = Some(s);
            break;
        }
        std::thread::sleep(Duration::from_millis(200));
    }
    let result = std::panic::catch_unwind(|| {
        let s = seen.expect("the child's session appears");
        println!("child session: {s:?}");
        let routing = audio.routing();
        println!("policy interface: {:?}", routing.variant());
        assert_eq!(routing.get(pid), None, "a fresh process follows the default");
        routing.set(pid, Some(&target)).expect("route the child");
        let got = routing.get(pid).expect("route read back");
        assert!(got.eq_ignore_ascii_case(&target), "routed to {got}, expected {target}");
        std::thread::sleep(Duration::from_millis(500));
        if let Some(s) = sessions.sessions().into_iter().find(|s| s.pid == pid) {
            println!("child now plays on {:?}", s.device_ids);
        }
        routing.set(pid, None).expect("reset the child");
        assert_eq!(routing.get(pid), None, "reset back to the default");
    });
    // Always reset and stop the child, even when an assertion failed.
    let _ = audio.routing().set(pid, None);
    let _ = child.kill();
    let _ = child.wait();
    if let Err(e) = result {
        std::panic::resume_unwind(e);
    }
}

mod silence {
    use std::time::{Duration, Instant};
    use windows::Win32::Media::Audio::{
        eConsole, eRender, IAudioClient, IAudioRenderClient, IMMDeviceEnumerator, MMDeviceEnumerator, AUDCLNT_BUFFERFLAGS_SILENT,
        AUDCLNT_SHAREMODE_SHARED,
    };
    use windows::Win32::System::Com::{CoCreateInstance, CoInitializeEx, CoTaskMemFree, CLSCTX_ALL, COINIT_MULTITHREADED};

    /// Opens a shared-mode stream on the default render endpoint and feeds it silent buffers.
    pub fn play(for_how_long: Duration) {
        // SAFETY: COM init for this thread (the child process's main test thread), never uninitialized before exit.
        let _ = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
        // SAFETY: standard WASAPI setup on live objects; every pointer passed is valid for the call, and the mix format is
        // freed after Initialize copied it.
        unsafe {
            let e: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL).unwrap();
            let d = e.GetDefaultAudioEndpoint(eRender, eConsole).unwrap();
            let client: IAudioClient = d.Activate(CLSCTX_ALL, None).unwrap();
            let fmt = client.GetMixFormat().unwrap();
            client.Initialize(AUDCLNT_SHAREMODE_SHARED, 0, 1_000_000, 0, fmt, None).unwrap();
            CoTaskMemFree(Some(fmt as *const _));
            let size = client.GetBufferSize().unwrap();
            let render: IAudioRenderClient = client.GetService().unwrap();
            client.Start().unwrap();
            let end = Instant::now() + for_how_long;
            while Instant::now() < end {
                let pad = client.GetCurrentPadding().unwrap_or(size);
                let n = size - pad;
                if n > 0 && render.GetBuffer(n).is_ok() {
                    let _ = render.ReleaseBuffer(n, AUDCLNT_BUFFERFLAGS_SILENT.0 as u32);
                }
                std::thread::sleep(Duration::from_millis(20));
            }
            let _ = client.Stop();
        }
    }
}
