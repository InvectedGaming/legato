//! Minimal console logging (stdout, one line each). The token is never logged in full.

use std::time::{SystemTime, UNIX_EPOCH};

fn stamp() -> String {
    let s = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
    format!("{:02}:{:02}:{:02}Z", (s / 3600) % 24, (s / 60) % 60, s % 60)
}

pub fn info(msg: &str) {
    println!("{} info: {msg}", stamp());
}

pub fn warn(msg: &str) {
    println!("{} warn: {msg}", stamp());
}
