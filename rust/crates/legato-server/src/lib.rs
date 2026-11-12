//! Legato server: the /api/v1 contract over HTTP and WebSocket on 127.0.0.1, the static UI, and the process rules of
//! docs/BEHAVIOUR.md 14 (options, single instance, exit codes).
//!
//! A library so that two programs can run it: the console `legato` binary (`src/main.rs`) and the desktop shell
//! (`legato-app`), which runs [`run`] on a worker thread and stops it through a [`Stop`] handle.

mod api;
mod http;
mod log;
mod mixer;
mod options;
mod problem;
mod sonar_db;
mod ws;

use crate::http::App;
use crate::mixer::{Mixer, METER_RATE_HZ};
use legato_core::presets::{self, PresetStore};
use legato_core::settings;
use legato_platform::fixture::{FixtureEndpoints, FixtureEngine, FixtureSessions};
use legato_platform::{DisabledHelper, NoDevices, NullEngine, Platform, SimulatedRouting};
use std::io::{Read, Write};
use std::net::{Ipv4Addr, SocketAddr, TcpListener, TcpStream};
use std::path::PathBuf;
use std::process::ExitCode;
use std::sync::Arc;
use std::time::{Duration, Instant};

const EXIT_PORT_BUSY: u8 = 1;
const EXIT_INVALID_ARGUMENTS: u8 = 2;

/// Asks a running server to stop: it saves the settings, closes its WebSocket clients and [`run`] returns.
pub struct Stop(tokio::sync::oneshot::Sender<()>);

impl Stop {
    pub fn stop(self) {
        let _ = self.0.send(());
    }
}

/// The receiving end of a [`Stop`], passed to [`run`] in [`Host::stop`].
pub struct StopSignal(tokio::sync::oneshot::Receiver<()>);

pub fn stop_channel() -> (Stop, StopSignal) {
    let (tx, rx) = tokio::sync::oneshot::channel();
    (Stop(tx), StopSignal(rx))
}

/// Where a host without a console keeps the log: `legato.log` next to the default settings file.
pub fn default_log_file() -> PathBuf {
    settings::default_path().with_file_name("legato.log")
}

/// Receives the UI address (`http://127.0.0.1:<port>/`).
pub type UrlCallback = Box<dyn FnOnce(&str) + Send>;

/// What the program around the server wants from it. `Host::default()` is the console program: Ctrl+C stops it, the
/// browser opens unless an option says otherwise, messages go to the console only.
#[derive(Default)]
pub struct Host {
    /// Stops the server when its [`Stop`] is used. Ctrl+C stops it too when the process has a console.
    pub stop: Option<StopSignal>,
    /// Called once with the UI address: when this instance serves it, or when another instance already does.
    pub on_url: Option<UrlCallback>,
    /// Never open the browser, whatever the options say (the host shows the UI itself).
    pub no_browser: bool,
    /// Also append every log line and start-up error to this file (a program without a console has no other record).
    pub log_file: Option<PathBuf>,
}

enum Startup {
    Proceed(TcpListener),
    AlreadyRunning,
    PortBusy,
}

/// True when a 200 JSON object with status, version, backend and uptimeSeconds answers on the port.
fn probe(port: u16, timeout: Duration) -> bool {
    let addr = SocketAddr::from((Ipv4Addr::LOCALHOST, port));
    let Ok(mut s) = TcpStream::connect_timeout(&addr, timeout) else { return false };
    let _ = s.set_read_timeout(Some(timeout));
    let _ = s.set_write_timeout(Some(timeout));
    let req = format!("GET /api/v1/health HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAccept: application/json\r\nConnection: close\r\n\r\n");
    if s.write_all(req.as_bytes()).is_err() {
        return false;
    }
    let mut buf = Vec::new();
    let deadline = Instant::now() + timeout;
    let mut chunk = [0u8; 4096];
    while Instant::now() < deadline {
        match s.read(&mut chunk) {
            Ok(0) => break,
            Ok(n) => buf.extend_from_slice(&chunk[..n]),
            Err(_) => break,
        }
    }
    let text = String::from_utf8_lossy(&buf);
    let Some(status) = text.lines().next() else { return false };
    if status.split_whitespace().nth(1) != Some("200") {
        return false;
    }
    let Some(body_at) = text.find("\r\n\r\n") else { return false };
    let body = &text[body_at + 4..];
    let (Some(a), Some(b)) = (body.find('{'), body.rfind('}')) else { return false };
    let Ok(serde_json::Value::Object(o)) = serde_json::from_str::<serde_json::Value>(&body[a..=b]) else { return false };
    let keys: Vec<String> = o.keys().map(|k| k.to_lowercase()).collect();
    ["status", "version", "backend", "uptimeseconds"].iter().all(|k| keys.iter().any(|x| x == k))
}

fn bind(port: u16) -> Option<TcpListener> {
    TcpListener::bind(SocketAddr::from((Ipv4Addr::LOCALHOST, port))).ok()
}

/// One instance per port (BEHAVIOUR.md 14). Runs before anything opens a device.
fn check_single_instance(port: u16) -> Startup {
    let acquired = legato_platform::single_instance::try_acquire(port);
    let t = Duration::from_secs(2);
    if probe(port, t) {
        return Startup::AlreadyRunning;
    }
    if !acquired {
        for _ in 0..6 {
            std::thread::sleep(Duration::from_millis(500));
            if probe(port, t) {
                return Startup::AlreadyRunning;
            }
        }
        // Mutex held but no answer: the peer is still starting (port free) or someone else owns the port.
        return if bind(port).is_some() { Startup::AlreadyRunning } else { Startup::PortBusy };
    }
    match bind(port) {
        Some(l) => Startup::Proceed(l),
        None => Startup::PortBusy,
    }
}

/// The WASAPI engine, logging through the server log.
#[cfg(windows)]
fn real_engine() -> Box<dyn legato_platform::AudioEngine> {
    use legato_engine::LogLevel;
    Box::new(legato_engine::WasapiEngine::new(std::sync::Arc::new(|level, msg: &str| match level {
        LogLevel::Info => log::info(msg),
        LogLevel::Warn => log::warn(msg),
    })))
}

#[cfg(not(windows))]
fn real_engine() -> Box<dyn legato_platform::AudioEngine> {
    Box::new(NullEngine)
}

fn open_browser(url: &str) {
    let mut cmd = std::process::Command::new("cmd");
    cmd.args(["/c", "start", "", url]);
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        cmd.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
    }
    if let Err(e) = cmd.spawn() {
        log::warn(&format!("Could not open the browser: {e}"));
    }
}

/// The platform for this launch: the device fixture, or the real Windows endpoints and sessions. Routing is the real
/// Windows per-app setting only when it is not simulated (--fake-routing, implied by --no-audio; always simulated with the
/// fixture, whose pids are not real). The rename helper is contacted only when no dev flag disables it.
fn build_platform(opts: &options::Options) -> Platform {
    let helper_reason = opts.rename_helper_disabled_reason();
    if opts.fixture_devices {
        return Platform {
            endpoints: Box::new(FixtureEndpoints),
            sessions: Box::new(FixtureSessions),
            engine: Box::new(FixtureEngine { silent: opts.fixture_silent, ..Default::default() }),
            routing: Box::new(SimulatedRouting::default()),
            helper: Box::new(DisabledHelper::new(helper_reason.unwrap_or("--fixture-devices"))),
        };
    }
    let helper: Box<dyn legato_platform::RenameHelper> = match helper_reason {
        Some(why) => Box::new(DisabledHelper::new(why)),
        None => real_helper(),
    };
    let mut platform = Platform {
        endpoints: Box::new(NoDevices),
        sessions: Box::new(NoDevices),
        engine: Box::new(NullEngine),
        routing: Box::new(SimulatedRouting::default()),
        helper,
    };
    if opts.audio {
        platform.engine = real_engine(); // the WASAPI engine (stage 2b-B); --no-audio keeps the null engine
    }
    #[cfg(windows)]
    match legato_win::WinAudio::start() {
        Ok(audio) => {
            platform.endpoints = Box::new(audio.endpoints());
            platform.sessions = Box::new(audio.sessions());
            if !opts.routing_simulated() {
                platform.routing = Box::new(audio.routing());
            }
        }
        Err(e) => log::warn(&format!("Windows audio devices cannot be read ({e}): running without devices, routing simulated.")),
    }
    platform
}

#[cfg(windows)]
fn real_helper() -> Box<dyn legato_platform::RenameHelper> {
    Box::new(legato_win::PipeHelper::new())
}

#[cfg(not(windows))]
fn real_helper() -> Box<dyn legato_platform::RenameHelper> {
    Box::new(DisabledHelper::unavailable("The rename helper exists only on Windows."))
}

/// Runs the server until Ctrl+C or the host's [`Stop`]. `args` are the command-line options without the program name.
/// Returns the process exit code of BEHAVIOUR.md 14.
pub fn run(args: &[String], host: Host) -> ExitCode {
    let Host { stop, on_url, no_browser, log_file } = host;
    if let Some(path) = &log_file {
        log::to_file(path);
    }
    let mut opts = match options::parse(args) {
        Ok(o) => o,
        Err(why) => {
            log::error(&format!("audiomixer cannot start: {why}"));
            return ExitCode::from(EXIT_INVALID_ARGUMENTS);
        }
    };
    if no_browser {
        opts.open_browser = false;
    }
    legato_engine::dsp::drift::set_buffer_override_ms(opts.buffer_ms);
    let port = opts.port;
    let url = format!("http://127.0.0.1:{port}/");
    let listener = match check_single_instance(port) {
        Startup::AlreadyRunning => {
            println!("audiomixer is already running at {url}{}", if opts.open_browser { " - opening it" } else { "" });
            if opts.open_browser {
                open_browser(&url);
            }
            if let Some(f) = on_url {
                f(&url);
            }
            return ExitCode::SUCCESS;
        }
        Startup::PortBusy => {
            log::error(&format!(
                "audiomixer cannot start: port {port} is in use by another program. Free it, or pick another port with --port <number>."
            ));
            return ExitCode::from(EXIT_PORT_BUSY);
        }
        Startup::Proceed(l) => l,
    };

    let token_override = opts.token.clone();
    let token = token_override.clone().unwrap_or_else(http::generate_token);
    let settings_path = opts.settings_path.clone().unwrap_or_else(settings::default_path);
    let loaded = settings::load(&settings_path);
    if loaded.corrupt {
        log::warn(&format!("{} could not be read; kept as .corrupt and started with defaults.", settings_path.display()));
    }
    match settings::backup_before_migration(&settings_path, &loaded) {
        Ok(Some(b)) => log::info(&format!(
            "Settings version {} migrated to {}; the original is kept as {}.",
            loaded.old_version.unwrap_or(0),
            settings::CURRENT_VERSION,
            b.display()
        )),
        Ok(None) => {}
        Err(e) => log::warn(&format!("Could not back up the old settings file: {e}")),
    }
    let preset_store = PresetStore::load(presets::path_for(&settings_path));

    let fixture = opts.fixture_devices;
    let real_audio = !fixture && opts.audio;
    let helper_reason = opts.rename_helper_disabled_reason();
    let platform = build_platform(&opts);
    let routing_simulated = platform.routing.simulated();
    let sonar_db = match &opts.sonar_db {
        Some(p) => std::path::absolute(p).unwrap_or_else(|_| p.clone()),
        None if fixture => std::env::temp_dir().join("audiomixer-fixture-no-sonar").join("database.db"),
        None => sonar_db::default_path(),
    };

    let mut mixer = Mixer::new(loaded.settings, settings_path.clone(), preset_store, platform, sonar_db);
    mixer.save_now(); // an older or hand-edited file is stored as version 4 at once
    mixer.refresh_devices();
    mixer.platform.engine.start();
    mixer.check_helper();
    mixer.refresh_sessions();
    mixer.publish(); // the baseline (version 0)

    let app = Arc::new(App::new(mixer, opts.clone(), token.clone()));
    let rt = match tokio::runtime::Builder::new_current_thread().enable_all().build() {
        Ok(rt) => rt,
        Err(e) => {
            log::error(&format!("audiomixer cannot start: {e}"));
            return ExitCode::from(EXIT_PORT_BUSY);
        }
    };
    rt.block_on(async move {
        let _ = listener.set_nonblocking(true);
        let listener = match tokio::net::TcpListener::from_std(listener) {
            Ok(l) => l,
            Err(e) => {
                log::error(&format!("audiomixer cannot start: {e}"));
                return ExitCode::from(EXIT_PORT_BUSY);
            }
        };
        log::info(&format!(
            "UI at {url}, API at {url}api/v1{}",
            if fixture {
                " (fixture devices)"
            } else if real_audio {
                " (WASAPI engine)"
            } else {
                " (no-audio mode: no streams are opened)"
            }
        ));
        if routing_simulated {
            let why = if app.opts.fake_routing {
                "--fake-routing"
            } else if !app.opts.audio {
                "implied by --no-audio"
            } else {
                "--fixture-devices"
            };
            log::warn(&format!(
                "App routing is SIMULATED ({why}): routes are kept in memory for this launch only; Windows per-app devices are never changed."
            ));
        }
        match helper_reason {
            Some(why) => log::warn(&format!(
                "Rename helper DISABLED ({why}): this instance will not contact it and cannot rename Windows devices."
            )),
            None if app.opts.allow_rename_helper && (!app.opts.audio || app.opts.fake_routing) => {
                log::warn("Rename helper ENABLED by --allow-rename-helper on a dev instance: renames affect REAL Windows devices.")
            }
            None => log::info("Rename helper enabled: device renames reach the Windows helper service."),
        }
        let masked = format!("{}... ({} chars)", &token[..4], token.len());
        log::info(&format!(
            "API token {masked} ({}). The UI gets it automatically; other clients need --token or AUDIOMIXER_TOKEN to know it.",
            if token_override.is_some() { "from --token/AUDIOMIXER_TOKEN" } else { "random for this launch" }
        ));
        spawn_pumps(app.clone());
        if app.opts.open_browser {
            open_browser(&url);
        }
        if let Some(f) = on_url {
            f(&url);
        }
        let router = axum::Router::new().fallback(http::handle).with_state(app.clone());
        let shutdown_app = app.clone();
        let serve = axum::serve(listener, router).with_graceful_shutdown(async move {
            let host_stop = async {
                let asked = match stop {
                    Some(StopSignal(rx)) => rx.await.is_ok(),
                    None => false,
                };
                if !asked {
                    std::future::pending::<()>().await; // no host, or its Stop was dropped unused
                }
            };
            tokio::select! {
                _ = tokio::signal::ctrl_c() => {}
                _ = host_stop => {}
            }
            let mut m = shutdown_app.lock();
            m.save_now();
            m.close_subscribers();
        });
        if let Err(e) = serve.await {
            log::warn(&format!("Server stopped: {e}"));
        }
        app.lock().save_now();
        ExitCode::SUCCESS
    })
}

/// Background work: meters (25 Hz, only with meter subscribers), engine status (1 Hz), app sessions (every 2 s while a
/// WebSocket client is connected), the debounced settings save, and the helper ping (15 s).
fn spawn_pumps(app: Arc<App>) {
    let a = app.clone();
    tokio::spawn(async move {
        let mut tick = tokio::time::interval(Duration::from_millis(1000 / u64::from(METER_RATE_HZ)));
        tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        loop {
            tick.tick().await;
            a.lock().pump_meters();
        }
    });
    let a = app.clone();
    tokio::spawn(async move {
        let mut tick = tokio::time::interval(Duration::from_secs(1));
        loop {
            tick.tick().await;
            let mut m = a.lock();
            m.apply_platform_changes();
            m.publish();
        }
    });
    let a = app.clone();
    let poll = Duration::from_millis(app.opts.session_poll_ms);
    tokio::spawn(async move {
        let mut tick = tokio::time::interval(poll);
        loop {
            tick.tick().await;
            let mut m = a.lock();
            if !m.subscribers.is_empty() {
                m.refresh_sessions();
                m.publish();
            }
        }
    });
    let a = app.clone();
    tokio::spawn(async move {
        let mut tick = tokio::time::interval(Duration::from_millis(100));
        let mut dirty_since: Option<Instant> = None;
        loop {
            tick.tick().await;
            let mut m = a.lock();
            if m.dirty {
                m.dirty = false;
                dirty_since = Some(Instant::now());
            }
            if dirty_since.is_some_and(|t| t.elapsed() >= Duration::from_millis(500)) {
                dirty_since = None;
                m.save_now();
            }
        }
    });
    tokio::spawn(async move {
        let mut tick = tokio::time::interval(Duration::from_secs(15));
        loop {
            tick.tick().await;
            let mut m = app.lock();
            if m.check_helper() {
                m.publish();
            }
        }
    });
}
