//! Legato desktop shell. One process: the server of `legato_server` on a worker thread, a window that shows its UI,
//! a tray icon and "Start with Windows".
//!
//! - Closing the window keeps the mixer running in the tray. The window (and its WebView2 processes) is destroyed, not
//!   hidden, so a closed Legato costs what the console server costs.
//! - "Quit Legato" in the tray menu stops the server (which saves the settings) and exits.
//! - `--minimized` starts without a window; "Start with Windows" launches with it.
//! - Every other option is passed to the server unchanged (`--buffer-ms 35`, `--port`, ...).
//! - A second launch shows the window of the first. A second launch with `--quit` makes the first one quit (the
//!   installer uses it before it replaces the executable).

#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc;
use std::sync::Mutex;
use std::time::Duration;
use tauri::menu::{CheckMenuItem, Menu, MenuItem, PredefinedMenuItem};
use tauri::tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent};
use tauri::{AppHandle, Manager, RunEvent, WebviewUrl, WebviewWindowBuilder};
use tauri_plugin_autostart::ManagerExt;
use tauri_plugin_dialog::{DialogExt, MessageDialogKind};

const WINDOW: &str = "main";
const MINIMIZED: &str = "--minimized";
const QUIT: &str = "--quit";
/// How long "Quit" waits for the server to save and stop before the process exits anyway.
const STOP_TIMEOUT: Duration = Duration::from_secs(4);

#[derive(Default)]
struct Shell {
    /// The UI address, known once the server serves it (or found another instance serving it).
    url: Mutex<Option<String>>,
    /// Show the window as soon as the address is known (a normal launch, or "Open" clicked while starting).
    show_when_ready: AtomicBool,
    stop: Mutex<Option<legato_server::Stop>>,
    /// Signalled when the server thread has returned.
    stopped: Mutex<Option<mpsc::Receiver<()>>>,
    quitting: AtomicBool,
}

fn lock<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

/// Shows the window, creating it when it does not exist. Before the server is ready it only records the wish.
fn show_window(app: &AppHandle) {
    if let Some(w) = app.get_webview_window(WINDOW) {
        let _ = w.unminimize();
        let _ = w.show();
        let _ = w.set_focus();
        return;
    }
    let shell = app.state::<Shell>();
    let Some(url) = lock(&shell.url).clone() else {
        shell.show_when_ready.store(true, Ordering::SeqCst);
        return;
    };
    let Ok(parsed) = url.parse() else { return };
    let built = WebviewWindowBuilder::new(app, WINDOW, WebviewUrl::External(parsed))
        .title("Legato")
        .inner_size(1320.0, 900.0)
        .min_inner_size(760.0, 560.0)
        .build();
    if let Err(e) = built {
        fail(app, &format!("Legato could not open its window: {e}"));
    }
}

/// A message box, then nothing more: the caller decides whether the app goes on. Never call it on the main thread.
fn fail(app: &AppHandle, message: &str) {
    app.dialog().message(message).title("Legato").kind(MessageDialogKind::Error).blocking_show();
}

/// The last start-up error the server wrote to its log, for the message box.
fn last_error(log: &std::path::Path) -> Option<String> {
    let text = std::fs::read_to_string(log).ok()?;
    let line = text.lines().rev().find(|l| l.contains(" error: "))?;
    Some(line.split_once(" error: ")?.1.to_string())
}

/// Runs the server on its own thread until it is stopped or fails to start.
fn start_server(app: &AppHandle, args: Vec<String>) {
    let (stop, signal) = legato_server::stop_channel();
    let (done_tx, done_rx) = mpsc::channel();
    let shell = app.state::<Shell>();
    *lock(&shell.stop) = Some(stop);
    *lock(&shell.stopped) = Some(done_rx);

    let log = legato_server::default_log_file();
    let ready_app = app.clone();
    let app = app.clone();
    std::thread::Builder::new()
        .name("legato-server".into())
        .spawn(move || {
            let host = legato_server::Host {
                stop: Some(signal),
                on_url: Some(Box::new(move |url: &str| {
                    let shell = ready_app.state::<Shell>();
                    *lock(&shell.url) = Some(url.to_string());
                    if shell.show_when_ready.load(Ordering::SeqCst) {
                        show_window(&ready_app);
                    }
                })),
                no_browser: true,
                log_file: Some(log.clone()),
            };
            let _ = legato_server::run(&args, host);
            let _ = done_tx.send(());
            let shell = app.state::<Shell>();
            // Returned without an address: it never started (bad option, port in use). Say why and leave.
            // With an address and no quit: another instance serves the UI, and this process is only its window.
            if lock(&shell.url).is_none() && !shell.quitting.load(Ordering::SeqCst) {
                let why = last_error(&log).unwrap_or_else(|| "Legato could not start.".to_string());
                fail(&app, &format!("{why}\n\nLog: {}", log.display()));
                shell.quitting.store(true, Ordering::SeqCst);
                app.exit(1);
            }
        })
        .expect("the server thread starts");
}

/// Stops the server, waits for it to save, and exits.
fn quit(app: &AppHandle) {
    let shell = app.state::<Shell>();
    if shell.quitting.swap(true, Ordering::SeqCst) {
        return;
    }
    if let Some(w) = app.get_webview_window(WINDOW) {
        let _ = w.destroy(); // its WebSocket would otherwise hold the server's graceful shutdown open
    }
    if let Some(stop) = lock(&shell.stop).take() {
        stop.stop();
    }
    if let Some(done) = lock(&shell.stopped).take() {
        let _ = done.recv_timeout(STOP_TIMEOUT);
    }
    app.exit(0);
}

fn build_tray(app: &AppHandle) -> tauri::Result<()> {
    let open = MenuItem::with_id(app, "open", "Open Legato", true, None::<&str>)?;
    let autostart_on = app.autolaunch().is_enabled().unwrap_or(false);
    let autostart = CheckMenuItem::with_id(app, "autostart", "Start with Windows", true, autostart_on, None::<&str>)?;
    let quit_item = MenuItem::with_id(app, "quit", "Quit Legato", true, None::<&str>)?;
    let menu = Menu::with_items(app, &[&open, &autostart, &PredefinedMenuItem::separator(app)?, &quit_item])?;

    let mut tray = TrayIconBuilder::with_id("legato").tooltip("Legato").menu(&menu).show_menu_on_left_click(false);
    if let Some(icon) = app.default_window_icon() {
        tray = tray.icon(icon.clone());
    }
    tray.on_menu_event(move |app, event| match event.id().as_ref() {
        "open" => show_window(app),
        "autostart" => {
            // The check mark has already flipped; make Windows match it, or flip it back.
            let want = autostart.is_checked().unwrap_or(false);
            let launcher = app.autolaunch();
            let done = if want { launcher.enable() } else { launcher.disable() };
            if done.is_err() {
                let _ = autostart.set_checked(!want);
            }
        }
        "quit" => quit(app),
        _ => {}
    })
    .on_tray_icon_event(|tray, event| {
        if let TrayIconEvent::Click { button: MouseButton::Left, button_state: MouseButtonState::Up, .. } = event {
            show_window(tray.app_handle());
        }
    })
    .build(app)?;
    Ok(())
}

fn main() {
    let mut args: Vec<String> = std::env::args().skip(1).collect();
    let minimized = args.iter().any(|a| a == MINIMIZED);
    let quit_only = args.iter().any(|a| a == QUIT);
    args.retain(|a| a != MINIMIZED && a != QUIT);

    let app = tauri::Builder::default()
        // First, so a second launch stops here and only asks the running one for its window.
        .plugin(tauri_plugin_single_instance::init(|app, args, _cwd| {
            if args.iter().any(|a| a == QUIT) {
                quit(app);
            } else {
                show_window(app);
            }
        }))
        // The Run value is named "Legato": scripts\install-legato.ps1 -Uninstall removes it by that name.
        .plugin(tauri_plugin_autostart::Builder::new().app_name("Legato").args([MINIMIZED]).build())
        .plugin(tauri_plugin_dialog::init())
        .manage(Shell::default())
        .setup(move |app| {
            let handle = app.handle().clone();
            if quit_only {
                // Nothing was running (a running instance would have taken the request above).
                handle.state::<Shell>().quitting.store(true, Ordering::SeqCst);
                handle.exit(0);
                return Ok(());
            }
            handle.state::<Shell>().show_when_ready.store(!minimized, Ordering::SeqCst);
            build_tray(&handle)?;
            start_server(&handle, args);
            Ok(())
        })
        .build(tauri::generate_context!())
        .expect("the Legato shell starts");

    app.run(|app, event| {
        // Closing the last window asks to exit (no code). The mixer lives in the tray until "Quit Legato".
        if let RunEvent::ExitRequested { code: None, api, .. } = event {
            if !app.state::<Shell>().quitting.load(Ordering::SeqCst) {
                api.prevent_exit();
            }
        }
    });
}
