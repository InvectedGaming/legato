//! The console program `legato`: the server of `legato_server`, stopped with Ctrl+C.

use std::process::ExitCode;

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    legato_server::run(&args, legato_server::Host::default())
}
