# Legato in Rust

The Rust implementation of the `/api/v1` contract (`api/openapi.json`, `api/events.schema.json`, `docs/API.md`,
`docs/BEHAVIOUR.md`). Stage 2a: it passes the conformance suite in fixture mode (324/324). It has no Windows audio engine
yet; without `--fixture-devices` it runs as `--no-audio` (no devices, simulated routing, the rename helper never contacted).

| Crate | What |
|---|---|
| `legato-core` | State model, settings v1..v4 reading/migration/writing, presets (built-ins embedded from `spec/`), ChatMix and gain math, EQ design and response, compressor amount, name rules, VAC line mapping, device selection. No unsafe, no devices. |
| `legato-platform` | Traits for endpoints, sessions, engine, routing and the rename helper; the `--fixture-devices` implementation; the single-instance mutex (the only `unsafe`). Windows implementations come in stage 2b. |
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
