# audiomixer API conformance suite

A black-box test suite for the `/api/v1` contract (REST + WebSocket). It talks to an implementation only over HTTP and
WebSocket, so the same tests run against the .NET app today and against any other implementation (the planned Rust engine)
later. An implementation that passes it can replace the current backend without the UI noticing.

The contract is [`docs/API.md`](../docs/API.md), [`api/openapi.json`](../api/openapi.json) and
[`api/events.schema.json`](../api/events.schema.json), plus the behaviour spec [`docs/BEHAVIOUR.md`](../docs/BEHAVIOUR.md) and
its data files in [`spec/`](../spec) (built-in presets, the compressor amount table, the settings file schema and migration
fixtures). Every response the suite receives is validated against the OpenAPI
operation it belongs to (status code documented, content type, body schema), and every WebSocket frame against the events
schema, in addition to what each test asserts.

## Why TypeScript + vitest

- Neutral between backends: the .NET side would otherwise need cargo, or the Rust side dotnet, just to be tested.
- Node is already required for the UI (`ui/`) and the generated client (`clients/ts`), so there is no new toolchain.
- The spec files are JSON Schema; `ajv` validates against them directly, without code generation.
- `ws` and `node:http` let the tests control every header (Host, Origin, Sec-Fetch-Site, Sec-WebSocket-Protocol), which the
  security tests need.

## Run it

Requires Node 20.19+ (and the .NET 8 SDK for `-Impl dotnet`).

```
# The .NET app: builds src/AudioMixer.App into $env:TEMP\am-conf-build, then runs the suite.
powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl dotnet

# Any other implementation, e.g. the Rust engine:
powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl rust -Exe path\to\audiomixer.exe

# One area only (matches test file paths):
powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl dotnet -Filter eq
```

The script installs the suite's packages (`npm ci`) on first use, sets `AM_IMPL_CMD` and runs `vitest run`. A full run takes
about a minute. It is safe next to a running mixer: every instance uses its own free port, its own temp settings file, no
audio device, simulated routing and no rename helper, and the suite stops only the processes it started.

Without the script: `cd conformance; npm ci; $env:AM_IMPL_CMD='["C:\\path\\to\\impl.exe"]'; npx vitest run`.
`AM_IMPL_CMD` is a JSON array: the executable plus any leading arguments; the suite appends the harness flags.

### Against an instance you started yourself

```
impl.exe --port 47811 --no-audio --fake-routing --no-browser --settings $env:TEMP\am.json --token conf-token-0123456789 `
         --fixture-devices --no-rename-helper --sonar-db <a database built from fixtures/sonar-configs.json>
cd conformance; $env:AM_BASE_URL='http://127.0.0.1:47811'; $env:AM_TOKEN='conf-token-0123456789'; npx vitest run
```

The files then run one after another on that instance, and the tests that start their own instances (`startup.test.ts`, `settings-file.test.ts`)
are skipped. Useful while debugging an implementation in a debugger.

## What an implementation must support (the harness flags)

Each test file starts one instance with:

```
--port <free port> --no-audio --fake-routing --no-browser --settings <fresh temp file> --token <random>
--fixture-devices --no-rename-helper --sonar-db <fixture database>
```

and waits until `GET /api/v1/health` answers. The first five are the app's documented options (README.md). The last three
are dev/test-only and are not part of the HTTP contract, but a conforming implementation must accept them:

| Flag | Environment | Meaning |
|---|---|---|
| `--fixture-devices` | `AUDIOMIXER_FIXTURE_DEVICES=1` | Use the fixed device fixture below instead of Windows: endpoints, app sessions and a fake running engine. No audio device is opened or read. Implies `--no-rename-helper`. |
| `--fixture-silent` | `AUDIOMIXER_FIXTURE_SILENT=1` | With `--fixture-devices`: the fake engine reports silence (every meter level 0) instead of the steady Game/monitoring signal. Only the meters-in-silence test passes it. |
| `--no-rename-helper` | `AUDIOMIXER_NO_RENAME_HELPER=1` | Never contact the rename helper service: `capabilities.deviceRename` is false, rename calls answer 503 `helper_unavailable`, and `deviceRenameError` says why. A test instance can then never rename a real Windows endpoint, even when the helper is installed. `--no-audio` and `--fake-routing` imply it too (an implementation may also offer `--allow-rename-helper` to opt back in, which the harness never passes), so `deviceRename` is false under the harness flags even without it. |
| `--sonar-db <path>` | `AUDIOMIXER_SONAR_DB` | Read the Sonar import from this SQLite file instead of SteelSeries' own. A missing file answers 404, an unreadable one 409. In fixture mode without it, the import never reads the real Sonar database (it answers 404). |

The suite refuses to run if `GET /version` does not report `routingSimulated: true`.

### The device fixture (`--fixture-devices`)

Tests that depend on these exact values have `[fixture]` in their names.

- **Endpoints.** Virtual Audio Cable lines 1-6, each a render and a capture endpoint named `Line N (Virtual Audio Cable)`
  (description `Line N`, interface `Virtual Audio Cable`, a VAC device path), plus an inactive `Mic N` capture endpoint per
  line. Render ids `{0.0.0.00000000}.{00000000-0000-0000-0000-00000000000N}`, capture ids
  `{0.0.1.00000000}.{00000000-0000-0000-0000-00000000010N}`. So every channel and the streaming mix are mapped (lines 1-6).
- **Real devices.** Outputs `{0.0.0.00000000}.{fixture-headphones}` "Headphones (Fixture Arctis Nova 7)" and
  `{0.0.0.00000000}.{fixture-speakers}` "Speakers (Fixture Realtek)" (the Windows default). Inputs
  `{0.0.1.00000000}.{fixture-solocast}` "Microphone (Fixture SoloCast)" and `{0.0.1.00000000}.{fixture-webcam}`
  "Microphone (Fixture Webcam)" (the Windows default).
- **App sessions.** pid 1111 `fixturegame` "Fixture Game", active, playing on the speakers; pid 2222 `fixturebrowser`
  "Fixture Browser", inactive, playing on Line 3 render (so `playingOn` is `[{ name: "Media", channel: "media" }]`).
  The list never changes.
- **Engine.** Every stream (five captures, three renders) reports `running` at 48000 Hz; render streams report a drift
  correction (any number), `fillMs` 20 and `driftSettled` true, captures `null` for all three. Health is therefore
  `ok`. Meters: Game's pre-fader level and the monitoring output are a steady linear peak of 0.5 (-6.02 dBFS, meter value
  0.8997); everything else is 0 (with `--fixture-silent` every level is 0). Mic processing meters are idle. The RNNoise denoiser counts as available and the mic runs at 48 kHz.
- **Sonar fixture.** `src/sonar-fixture.ts` builds `database.db` (table `configs (id, name, vad, data, is_preset)`) from
  [`fixtures/sonar-configs.json`](fixtures/sonar-configs.json): user configs for game, chat and mic, one shipped preset
  (media), one unknown role and one row with broken JSON.

### Real devices (opt-in smoke group)

`tests/real-devices.test.ts` starts one instance **without** `--fixture-devices`, so it reads this machine's Windows endpoints
and app sessions (still `--no-audio --fake-routing --no-rename-helper`: no stream is opened, and Windows routing and device
names are never changed; the tests only read). It expects Virtual Audio Cable lines 1-6 and at least one real output and
input, so it is skipped unless `AM_REAL_DEVICES=1`:

```
powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl rust -Exe rust\target\release\legato.exe -RealDevices -Filter real-devices
```

Tests in it are tagged `[real]`.

## Layout

| Path | What |
|---|---|
| `src/launch.ts` | Starts an implementation (free port, temp settings, random token, fixture database), waits for health, stops it. |
| `src/context.ts` | `useInstance()`: one instance per test file, and a reset before every test (restore the fresh settings document, delete user and imported presets, clear routes, re-select the initial devices). Problem assertion helpers. |
| `src/http.ts` | Raw HTTP client; checks every `/api/v1` response against the spec and records which operations were hit. |
| `src/ws.ts` | WebSocket client; checks every frame against the events schema. |
| `src/spec.ts` | Builds the validators from `api/openapi.json` (OpenAPI 3.0 `nullable` converted to JSON Schema) and `api/events.schema.json`. |
| `src/global-setup.ts` | Operation coverage: a full run fails if an operation in `api/openapi.json` was never called. |
| `src/behaviour.ts` | Reference formulas written from docs/BEHAVIOUR.md (rounding, fader taper, ChatMix, RBJ biquads and the EQ response) and the spec-file loaders. |
| `tests/behaviour.test.ts` | Compressor amount table, built-in presets, the Sonar report against `fixtures/sonar-import.expected.json`, reported numbers, EQ response vs formulas, parse-error codes. |
| `tests/settings-file.test.ts` | One launch per `spec/settings/fixtures.json` case: the migrated document, the rewritten file, `.corrupt` copies and the resulting `/state`. |
| `fixtures/sonar-import.expected.json` | The expected Sonar import report for `fixtures/sonar-configs.json`. |
| `tests/*.test.ts` | The tests, one file per area. |

## Adding tests

1. Put the test in the file for its area (or a new `tests/<area>.test.ts`). Start the file with `const ctx = useInstance();`
   and use `ctx.api` (REST) and `connect`/`subscribe` from `src/ws.ts` (events). State is reset before every test.
2. Assert only what `docs/API.md`, `api/openapi.json` or `api/events.schema.json` promise. The response and frame shapes are
   already checked for you; assert values and behaviour. Use `expectProblem(r, status, code)` / `expectValidation(r, field)`
   for errors: match the stable `code`, never `title` or `detail`.
3. If a test needs the fixture's exact data, put `[fixture]` in its name. If it can only observe something outside the HTTP
   contract (exit codes, process behaviour), put `[impl]` in its name and keep it minimal.
4. If the docs are ambiguous about the behaviour you are testing, make them precise in `docs/API.md` first (and fix the
   spec through the code plus `scripts/regen-api.ps1` if it is wrong) instead of encoding what one implementation happens to do.
5. A new operation in the spec fails the full run until a test calls it.
6. Tests that start extra instances (other flags, the same port twice) go in `describeLaunch(...)` blocks and call `launch()`.

## Not covered here (internal behaviour, kept in the .NET unit tests)

- How often app sessions are polled (only while a WebSocket client is connected): not observable over HTTP with a static fixture.
- Audio and DSP correctness (filtering real audio, the mic chain, resampling, no allocations), spec generation and drift, the helper
  service. The EQ *response curve* is covered: `tests/behaviour.test.ts` checks it against the RBJ formulas of docs/BEHAVIOUR.md.
- With the rename helper present: the actual renames, 429/502 mapping and re-apply at start (the suite never offers a helper).
