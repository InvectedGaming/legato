// The web UI is embedded with include_dir!, which does not tell Cargo about the files it reads on stable Rust. Without
// this, rebuilding after `scripts\build-ui.ps1` could keep serving the previous UI. Cargo scans the directory for changes.
fn main() {
    println!("cargo:rerun-if-changed=../../../src/AudioMixer.App/wwwroot");
}
