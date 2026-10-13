# Legato in Rust

The Rust implementation of the `/api/v1` contract (`api/openapi.json`, `api/events.schema.json`, `docs/API.md`,
`docs/BEHAVIOUR.md`). Stage 2a: it passes the conformance suite in fixture mode (324/324). Stage 2b-B: the real-time WASAPI
engine (`legato-engine`) runs whenever neither `--fixture-devices` nor `--no-audio` is given. App routing and the rename
helper client come with the platform layer (stage 2b-A); until then routing is simulated and the helper is never contacted.

| Crate | What |
|---|---|
| `legato-core` | State model, settings v1..v4 reading/migration/writing, presets (built-ins embedded from `spec/`), ChatMix and gain math, EQ design and response, compressor amount, name rules, VAC line mapping, device selection. No unsafe, no devices. |
| `legato-platform` | Traits for endpoints, sessions, engine, routing and the rename helper; the `--fixture-devices` implementation; the single-instance mutex (its only `unsafe`). Windows implementations come in stage 2b. |
| `legato-engine` | The audio engine: event-driven WASAPI shared-mode capture (VAC Lines 1-4, the mic) and render (monitor, Line 6, Line 5), one MMCSS "Pro Audio" thread per stream, lock-free SPSC rings with drift-correcting readers (PI ASRC), gain ramps, channel EQ, the mic chain (high-pass, `nnnoiseless` RNNoise, gate, EQ, compressor, limiter), meters. The DSP and graph run anywhere; tests cover the .NET DSP suite, a no-allocation audio path and an offline render. `cargo run -p legato-engine --example targets` lists the streams it would open without opening any. |
| `legato-server` | The `legato` executable: axum + tokio HTTP/WebSocket on 127.0.0.1, Host/Origin checks, bearer token (header or WebSocket subprotocol), the UI from `src/AudioMixer.App/wwwroot` (embedded) with the token injected, single instance and exit codes, the Sonar import (rusqlite, read-only copy). |

```
cd rust
cargo fmt --check
cargo clippy --all-targets -- -D warnings
cargo test
cargo build --release            # target\release\legato.exe

# from the repo root
powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl rust -Exe rust\target\release\legato.exe
```

The executable takes the same options as the .NET app (`--port`, `--settings`, `--token`, `--no-browser`, `--no-audio`,
`--fake-routing`, `--fixture-devices`, `--no-rename-helper`, `--allow-rename-helper`, `--sonar-db`, and the `AUDIOMIXER_*`
variables) and uses the same settings file, `presets.json` and messages.
