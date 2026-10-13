# Legato in Rust

The Rust implementation of the `/api/v1` contract (`api/openapi.json`, `api/events.schema.json`, `docs/API.md`,
`docs/BEHAVIOUR.md`). It passes the conformance suite in fixture mode (324/324). Stage 2b-A adds the Windows platform
layer: without `--fixture-devices` it reads the real endpoints and app sessions, routes apps through the Windows per-app
setting (unless routing is simulated) and talks to the rename helper (unless a dev flag disables it). Stage 2b-B adds the
real-time WASAPI engine (`legato-engine`), which runs whenever neither `--fixture-devices` nor `--no-audio` is given.

| Crate | What |
|---|---|
| `legato-core` | State model, settings v1..v5 reading/migration/writing (v5: effect chains), the effect catalog (`spec/effects.catalog.json`), presets (built-ins embedded from `spec/`), ChatMix and gain math, EQ design and response, compressor amount, name rules, VAC line mapping, device selection. No unsafe, no devices. |
| `legato-platform` | Traits for endpoints, sessions, engine, routing and the rename helper; the `--fixture-devices` implementation; the single-instance mutex (its only `unsafe`). |
| `legato-win` | The Windows implementations: MMDevice endpoints with IMMNotificationClient, audio sessions (IAudioSessionManager2), per-app routing (IAudioPolicyConfigFactory, raw vtable), the rename-helper pipe client with the server identity check. All COM on one MTA worker thread; every `unsafe` block has a SAFETY comment. |
| `legato-engine` | The audio engine: event-driven WASAPI shared-mode capture (VAC Lines 1-4, the mic) and render (monitor, Line 6, Line 5), one MMCSS "Pro Audio" thread per stream, lock-free SPSC rings with drift-correcting readers (PI ASRC), gain ramps, user-editable effect chains on every channel (gain, high/low-pass, `nnnoiseless` RNNoise, gate, expander, EQ, compressor, limiter, de-esser, saturation; rebuilt off the audio thread and crossfaded in), meters. The DSP and graph run anywhere; tests cover the .NET DSP suite, a no-allocation audio path and an offline render. `cargo run -p legato-engine --example targets` lists the streams it would open without opening any. |
| `legato-server` | The `legato` executable: axum + tokio HTTP/WebSocket on 127.0.0.1, Host/Origin checks, bearer token (header or WebSocket subprotocol), the UI from `src/AudioMixer.App/wwwroot` (embedded) with the token injected, single instance and exit codes, the Sonar import (rusqlite, read-only copy). |

```
cd rust
cargo fmt --check
cargo clippy --all-targets -- -D warnings
cargo test
cargo build --release            # target\release\legato.exe
# read-only checks against this machine, plus one routing round trip on a throwaway child process (its own pid only)
cargo test -p legato-win --test real_machine -- --ignored --test-threads=1 --nocapture

# from the repo root
powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl rust -Exe rust\target\release\legato.exe
powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl rust -Exe rust\target\release\legato.exe -RealDevices -Filter real-devices
```

The executable takes the same options as the .NET app (`--port`, `--settings`, `--token`, `--no-browser`, `--no-audio`,
`--fake-routing`, `--buffer-ms` (10 to 60; drift-reader target fill of every output), `--fixture-devices`, `--no-rename-helper`, `--allow-rename-helper`, `--sonar-db`, and the `AUDIOMIXER_*`
variables) and uses the same settings file, `presets.json` and messages.
