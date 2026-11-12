//! Minimal console logging (stdout, one line each). The token is never logged in full. A host without a console
//! (the desktop shell) also gets every line in a file, see [`to_file`].

use std::fs::File;
use std::io::Write;
use std::path::Path;
use std::sync::Mutex;
use std::time::{SystemTime, UNIX_EPOCH};

/// The previous log is kept as `<name>.1` when the file is larger than this at start-up.
const ROTATE_AT_BYTES: u64 = 1024 * 1024;

static FILE: Mutex<Option<File>> = Mutex::new(None);

/// Also append every line to `path` from now on. A file that cannot be opened is ignored: logging never stops the app.
pub fn to_file(path: &Path) {
    if let Some(dir) = path.parent() {
        let _ = std::fs::create_dir_all(dir);
    }
    if std::fs::metadata(path).is_ok_and(|m| m.len() > ROTATE_AT_BYTES) {
        let mut old = path.as_os_str().to_owned();
        old.push(".1");
        let _ = std::fs::rename(path, old);
    }
    if let Ok(f) = std::fs::OpenOptions::new().create(true).append(true).open(path) {
        *FILE.lock().unwrap_or_else(|e| e.into_inner()) = Some(f);
    }
}

fn file_line(line: &str) {
    if let Some(f) = FILE.lock().unwrap_or_else(|e| e.into_inner()).as_mut() {
        let _ = writeln!(f, "{line}");
    }
}

fn stamp() -> String {
    let s = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
    format!("{:02}:{:02}:{:02}Z", (s / 3600) % 24, (s / 60) % 60, s % 60)
}

pub fn info(msg: &str) {
    let line = format!("{} info: {msg}", stamp());
    println!("{line}");
    file_line(&line);
}

pub fn warn(msg: &str) {
    let line = format!("{} warn: {msg}", stamp());
    println!("{line}");
    file_line(&line);
}

/// A start-up failure: the bare message on stderr (BEHAVIOUR.md 14), and a stamped line in the log file.
pub fn error(msg: &str) {
    eprintln!("{msg}");
    file_line(&format!("{} error: {msg}", stamp()));
}
