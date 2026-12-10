# Legato

A lightweight Sonar-style audio mixer for Windows 11. It uses Virtual Audio Cable (VAC) lines as virtual devices.

## Install on Windows

[Download the Windows x64 setup EXE](https://github.com/InvectedGaming/legato/releases/latest). The installer runs per user and uses Microsoft Edge WebView2. For virtual audio routing, install Virtual Audio Cable (VAC) 4.x separately and configure six lines.

Build instructions for the desktop app are in [the Rust workspace README](rust/README.md).


- **Engine** (`src/AudioMixer.Engine`): WASAPI shared-mode, event-driven capture and render, float32 mixing, drift-compensated resampling, device mapping, per-app routing, settings.
- **App** (`src/AudioMixer.App`): the host. It serves the versioned **v1 API** (REST + WebSocket) and the web UI, on `127.0.0.1` only. Any frontend can use the API without backend changes. See [docs/API.md](docs/API.md).
- **Web UI** (`ui/`): Vite + TypeScript + Preact, built into `src/AudioMixer.App/wwwroot`. It talks only to the v1 API. See "Web UI" below and [DESIGN.md](DESIGN.md).
- **Contract** (`api/`): `openapi.json` (OpenAPI 3) and `events.schema.json` (WebSocket messages). Both are generated from the code. Tests fail if the committed copies differ from the generated ones.
- **Helper** (`src/AudioMixer.Helper`, `src/AudioMixer.Helper.Protocol`): optional Windows service (SYSTEM) that renames the VAC endpoints in Windows for the app. See "Windows device names" below.
- **TypeScript client** (`clients/ts`): types generated from the spec, plus a typed WebSocket wrapper.
- **Conformance suite** (`conformance/`): black-box HTTP + WebSocket tests of the v1 contract that run against any implementation. See "Conformance suite" below.
- **Tests** (`tests/AudioMixer.Tests`): xUnit tests:
  - engine: gain and ChatMix math, VAC mapping from fake endpoints, settings round-trip and migration, DSP, mic processing (gate, EQ placement, compressor, limiter, RNNoise framing, resampling at 44.1/96 kHz, bypass, no allocations), preset categories, Sonar import from a fixture, and routing against a fake policy store;
  - API contract: every endpoint, the validation errors, the WebSocket events checked against the schema, and spec drift. These tests use a fake engine, fake devices and a fake routing store.

## Run

Requires the .NET 8 SDK and VAC 4.x with 6 lines.

```
cd E:\Dev\audiomixer
dotnet run --project src/AudioMixer.App
```

The app opens http://127.0.0.1:47800/ in your browser. Press Ctrl+C to stop it.

Options (command line, environment variable, or the `AudioMixer` section in `appsettings.json`):

| Command line | Environment | Effect |
|---|---|---|
| `--port N` | `AUDIOMIXER_PORT` | Port (default 47800). The server always listens on 127.0.0.1 only. |
| `--settings path.json` | `AUDIOMIXER_SETTINGS` | Use another settings file. |
| `--no-browser` | `AUDIOMIXER_NO_BROWSER=1` | Do not open the browser. |
| `--no-audio` | `AUDIOMIXER_NO_AUDIO=1` | Open no audio streams. Devices and sessions are still read. Use this for UI work next to a running mixer. Implies `--fake-routing` and `--no-rename-helper`. |
| `--fake-routing` | `AUDIOMIXER_FAKE_ROUTING=1` | Simulate app routing: routes are kept in memory for this launch and shown in sessions and the UI, but Windows per-app devices ("App volume and device preferences") are never read or changed, and routes are not saved. The log says so at startup and `GET /api/v1/version` reports `routingSimulated: true`. Always on with `--no-audio`, so a dev instance cannot move your real browser or game. Also implies `--no-rename-helper`. |
| `--token T` | `AUDIOMIXER_TOKEN` | Use `T` as the API token instead of a random one (16-200 characters from `A-Z a-z 0-9 - _`). For tools and dev. The log shows only its first 4 characters. |
| `--no-rename-helper` | `AUDIOMIXER_NO_RENAME_HELPER=1` | Dev/test: never contact the rename helper service, so this instance cannot rename the Windows cables, even when the helper is installed. Implied by `--no-audio`, `--fake-routing` and `--fixture-devices`: the log says `Rename helper DISABLED (...)` at startup and `GET /api/v1/version` reports `deviceRename: false` with `deviceRenameError` "disabled for dev instance (--no-audio); ...". |
| `--allow-rename-helper` | `AUDIOMIXER_ALLOW_RENAME_HELPER=1` | Dev/test opt-in for the rare case of deliberately testing the real helper from a `--no-audio` / `--fake-routing` instance. Renames then change REAL Windows devices; the log warns. Never overrides `--no-rename-helper` or `--fixture-devices`. |
| `--fixture-devices` | `AUDIOMIXER_FIXTURE_DEVICES=1` | Dev/test: fixed fake devices, app sessions and a fake running engine instead of Windows (the conformance suite's fixture, see [conformance/README.md](conformance/README.md)). Implies `--no-rename-helper`. |
| `--sonar-db path` | `AUDIOMIXER_SONAR_DB` | Dev/test: read "Import from Sonar" from this SQLite file instead of SteelSeries Sonar's database. |

One instance per port: a second launch on a port where audiomixer already runs opens that one in the browser (unless `--no-browser`) and exits with code 0. If another program holds the port, it exits with code 1 and says so. Invalid options (a bad `--port` or `--token`) exit with code 2 before anything starts (docs/BEHAVIOUR.md).

Settings are saved in `%APPDATA%\audiomixer\settings.json`, EQ presets in `presets.json` in the same folder.

To run a second instance next to a running mixer, without touching its audio, its settings or any app's real routing (`--no-audio` simulates routing):

```
dotnet run --project src/AudioMixer.App -- --port 47801 --no-audio --no-browser --settings $env:TEMP\audiomixer-dev.json
```

Run the tests with `dotnet test`. If the app is running, its DLLs in `bin` are locked. Build into another folder with `dotnet test --artifacts-path $env:TEMP\audiomixer-build`.

## Conformance suite

`conformance/` is a black-box test suite for the v1 API (TypeScript + vitest). It starts an implementation as a subprocess (its own port, a temp settings file, no audio, simulated routing, no rename helper, fake devices), drives it only over HTTP and WebSocket, and validates every response and event against `api/openapi.json` and `api/events.schema.json`. It runs against the .NET app now and against any other backend (the planned Rust engine) later:

```
powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl dotnet
powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl rust -Exe path\to\audiomixer.exe
```

It is safe next to a running mixer. How it works, the flags an implementation must support, and how to add tests: [conformance/README.md](conformance/README.md).

## Web UI

The page the app serves is built from `ui/` (Vite + TypeScript + Preact, typed by the generated client in `clients/ts`). The built files in `src/AudioMixer.App/wwwroot` are committed, so `dotnet run --project src/AudioMixer.App` needs no Node. After changing `ui/`, rebuild them (Node 20.19+):

```
powershell -ExecutionPolicy Bypass -File scripts\build-ui.ps1    # npm ci, typecheck, unit tests, build
dotnet build src/AudioMixer.App -p:BuildUi=true                    # or: rebuild the UI as part of a .NET build/publish
```

For UI work, run a second mixer and the Vite dev server against it:

```
dotnet run --project src/AudioMixer.App -- --port 47801 --no-audio --no-browser --settings $env:TEMP\audiomixer-dev.json --token dev-token-0123456789
cd ui; $env:AUDIOMIXER_TOKEN='dev-token-0123456789'; npm run dev      # http://localhost:5173
```

In the dev server only, `?data=worst`, `?data=empty` or `?data=one` (plus optional `&link=reconnecting|unreachable|unauthorized`) swap in worst-case fixture data from `ui/src/dev/fixtures.ts`; nothing is sent to the mixer while a fixture is showing. Design direction and tokens: [DESIGN.md](DESIGN.md).

## API

The full guide is [docs/API.md](docs/API.md). It covers the concepts, every endpoint and event, errors, and how to build a frontend.

- **Authentication**: every call except `GET /api/v1/version` and `GET /api/v1/health` needs the per-launch API token (`Authorization: Bearer <token>`; for the WebSocket, the subprotocols `audiomixer.bearer, <token>`). The app's own page gets the token injected into `index.html`. See "Authentication" in [docs/API.md](docs/API.md).
- REST under `/api/v1`, for example `GET /api/v1/state` and `PATCH /api/v1/channels/game`. Errors are RFC 7807 `application/problem+json`.
- WebSocket `/api/v1/events`: one snapshot when you connect, then typed delta events with a version number that only goes up, and level meters at 25 Hz.
- `GET /api/v1/health` always answers 200 with a `status` (`ok`, `degraded`, `down`), so a UI can show a down engine.
- App sessions are read every 2 s only while a WebSocket client is connected.
- `GET /api/v1/version` lists capability flags (`eq`, `presets`, `micProcessing` and `micEq` are on; `deviceRename` is on only while the helper service answers), so a UI can detect features.
- Spec: `GET /api/v1/openapi.json` (committed copy: `api/openapi.json`). Events: `api/events.schema.json`.
- After a contract change, run `powershell -ExecutionPolicy Bypass -File scripts\regen-api.ps1`.

## Channels

| Channel | VAC line | Flow |
|---|---|---|
| Game | Line 1 | Apps play to **Line 1** (playback). The mixer captures Line 1 (recording). |
| Chat | Line 2 | Same as Game |
| Media | Line 3 | Same as Game |
| Aux | Line 4 | Same as Game |
| Mic | Line 5 | The mixer captures your real mic, runs the mic processing chain, applies level and mute, and plays the result to Line 5. Apps record from **Line 5**. |
| Stream | Line 6 | The mixer plays the streaming mix to Line 6. OBS records from **Line 6**. |

The mixer finds VAC endpoints by their properties, not by fixed GUIDs:
- the device path contains the VAC product GUID, or the interface name is "Virtual Audio Cable";
- the line number comes from the device description "Line N".

Renaming a device in Windows does not break the mapping: when the description no longer says "Line N", the line number comes from the endpoint's wave-filter device path (`...\wave<N>_r_rt` / `_c_rt`). Channel names (Game, Chat, ...) are stored in the app settings. To change a name, double-click it in the UI, or use `PATCH /api/v1/channels/{id}` with a `name`. The app renames the Windows devices only when you ask it to, through the optional helper service (next section).

## Windows device names (optional helper service)

With the helper installed, the app can rename the cables in Windows, so Sound settings, Discord and OBS show `Game (Virtual Audio Cable)` instead of `Line 1 (Virtual Audio Cable)`. Use "Rename in Windows" in a strip's menu (or the System tab) in the UI, or `POST /api/v1/channels/{id}/rename-device` (see [docs/API.md](docs/API.md#windows-device-names)). Without the helper, `capabilities.deviceRename` is `false` and those calls return 503 `helper_unavailable`.

> **Warning: the helper is a Windows service that runs as SYSTEM.** Writing endpoint names needs Administrator or SYSTEM rights, and the service is what lets the app rename without a UAC prompt. Install it only if you want this feature.

Install in two steps, from the repo folder. Step 1 builds as **you**; step 2 is the only elevated step and never builds:

```
# 1. Normal (NOT elevated) PowerShell: build, write a SHA-256 manifest, print the hash and the step-2 command.
powershell -ExecutionPolicy Bypass -File scripts\publish-helper.ps1

# 2. Elevated PowerShell (Run as administrator), within 60 minutes, same Windows session: copy, verify, install.
powershell -ExecutionPolicy Bypass -File scripts\install-helper.ps1 -ManifestSha256 <hash printed by step 1>
```

Remove (elevated PowerShell):

```
powershell -ExecutionPolicy Bypass -File scripts\uninstall-helper.ps1
```

- `publish-helper.ps1` refuses to run elevated: building runs repository code (MSBuild, NuGet), which must never run as administrator. It publishes to `%LOCALAPPDATA%\audiomixer\helper-publish` and writes `manifest.json` there (every file's SHA-256, your account SID, your session id, the time).
- `install-helper.ps1` refuses to run unelevated and never runs `dotnet`. It checks that the manifest's SHA-256 is the one you pass and that it was written by your account, in this Windows session, within 60 minutes and after the last boot. It copies exactly the listed files (no links) into a staging folder that only SYSTEM and Administrators can write, hashes every copy against the manifest, and only then swaps it in as `%ProgramFiles%\audiomixer\helper`, registers the service `AudioMixerHelper` (automatic start, LocalSystem, restart on failure) and starts it. Run both steps again to update.
- Paths come from the known-folder API, not from `%ProgramFiles%`/`%ProgramData%` (a user can override those). Both roots are checked: owner SYSTEM, Administrators or TrustedInstaller, no user write (for `%ProgramData%`, users may create but not delete or re-permission). The installer creates its folders with a protected DACL and re-checks owner, DACL and reparse points afterwards. It never deletes a folder it did not create: an existing `%ProgramData%\audiomixer` or `%ProgramFiles%\audiomixer` that is not trusted stops the install with a message; inspect and remove it yourself.
- **One account only.** The service serves the account that ran step 1. With UAC's usual admin approval, the elevated step runs under the same SID, and the two must match. If you elevate with another account's credentials, pass `-AllowedUserSid <your SID>` (it must match the manifest). The SID is stored in `HKLM\SYSTEM\CurrentControlSet\Services\AudioMixerHelper\Parameters` (`AllowedUserSid`; the key is writable by SYSTEM and Administrators only). The service refuses to start without it, or if the key is writable by anyone else.
- Uninstall first restores every name the helper changed, then re-reads each endpoint's name from Windows (`AudioMixer.Helper.exe --read-name`) and compares it with `originals.json`. Only a verified restore deletes `originals.json`. If restoring or verifying fails, it stops; `-Force` removes the service anyway and keeps `originals.json`.
- Trust model: the elevated step trusts what your unelevated session built. The hash you pass ties it to the publish you just ran, and hashing the copies (not the sources) leaves no window between check and install. It does not protect against malware already running as your user before you publish. The scripts themselves live in your repo: review them before running step 2.

What the helper accepts (everything else is refused and logged):
- **One local named pipe**, `\\.\pipe\audiomixer.helper.v1`. Its DACL is protected: SYSTEM full control, the configured user read/write only, NETWORK denied; the owner is SYSTEM. Remote clients are also refused by computer name. Only the service can create pipe instances, and it fails to start if another process already owns the name.
- **Client check**: for each connection the server reads the client's user SID (TokenUser) from its token (identification-level impersonation, reverted at once) and refuses anyone but the configured user (`forbidden`). Your elevated and non-elevated sessions have the same user SID, so both are served. While impersonating, the server makes native calls only: under an identification-level token every file open fails, including assembly loads (before 2026-10-12 this made the service refuse everyone). The installer's final ping checks this: it warns if the service refuses the account it was installed for. When renaming is unavailable, the app says why in `deviceRenameError` on `GET /api/v1/version`.
- **Server check**: the app, and `AudioMixer.Helper.exe --ping` / `--restore-all`, send nothing until they have checked that the pipe is served by the process the service manager reports for `AudioMixerHelper`, configured as LocalSystem with the installed image path, and that the pipe is owned by SYSTEM. Elevated callers also check the server's process token and image path.
- **Three operations**: ping, rename an endpoint, restore an endpoint (or all). A fixed JSON schema (unknown properties rejected), at most 1 KB per request. Each connection has one 5 s deadline covering the read, the reply and the close. Four connections are served at once, so a stalled client cannot block others, and stopping the service never waits for a client.
- **Targets**: re-read from Windows on every request. The device path must contain the VAC driver GUID `83ed7f0e-2028-4956-b0b4-39c76fdaef1d`, and the endpoint must be a line endpoint (`Line N`, or one the helper renamed before). Other devices, and VAC's `Mic N`/`S/PDIF N` endpoints, are refused.
- **Names**: 1-32 characters after trimming and NFC normalization; letters, digits, single spaces and `-_.,'&+!()[]#@~`. No control, format or path characters; bidi controls and zero-width or other invisible characters are refused explicitly. Driver labels such as `Line 3` are reserved, look-alikes included: the check runs on a skeleton (NFKD, accents removed, common Cyrillic/Greek look-alikes mapped to Latin, fullwidth digits to ASCII), so `Line 3` written with a Cyrillic i or a fullwidth 3 is refused too. Other mixed-script names are allowed.
- **Rate limit**: 24 changes and 120 pings per minute, per client account.
- **Audit**: every change goes to the Application event log, source `audiomixer helper`, with the client process id and account. Rejections, rate-limit hits and failures are capped at 20 per minute; the rest are counted in one "suppressed" entry.
- **Originals**: the first rename of an endpoint stores its original name in `%ProgramData%\audiomixer\helper\originals.json`. The folder grants only SYSTEM and Administrators. The service refuses to use it unless its owner is SYSTEM or Administrators, its DACL gives nobody else write, delete or permission rights, and no folder on its path is a junction or link. On load, entries that are not a well-formed endpoint id with a valid `Line N` name are skipped and logged.
- No registry, file or process operations beyond these.

How the rename works: the helper sets `PKEY_Device_DeviceDesc` ({a45c254e-df1c-4efd-8020-67d146a850e0},2) through `IMMDevice::OpenPropertyStore(STGM_READWRITE)` + `IPropertyStore::SetValue` + `Commit`. Windows builds the visible name from that description and the interface name `Virtual Audio Cable` (`PKEY_Device_FriendlyName` is empty on VAC endpoints). The write goes through the AudioEndpointBuilder service, which updates the registry and notifies apps, so no restart should be needed. Not yet verified on this machine. Alternatives that were not used:
- the undocumented `IPolicyConfig` interface that the Sound control panel uses: same rights needed, but its interface id changes between Windows builds;
- writing `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{Render|Capture}\{guid}\Properties` directly: the keys are owned by SYSTEM, Administrators have SetValue, but Windows does not notify apps and the endpoint builder may keep or restore its cached value until it restarts.

The app stores the names you applied (`windowsDeviceNames` in the settings). At start, if `reapplyOnStart` is on (the default) and the helper answers, it renames lines again whose Windows name changed, for example after a VAC update.

The VAC code sits behind `IVirtualDriverBackend`. A different virtual driver can replace it.

## Mixes

- **Monitoring** goes to your headphones (until you pick one, the Windows default output). It mixes each channel's Monitor fader, the ChatMix balance, and mic sidetone (off by default). The master Monitor fader sets the overall level.
- **Streaming** goes to Line 6. It mixes each channel's Stream fader and the mic's Stream fader. The master Stream fader sets the overall level.
- **ChatMix** affects monitoring only. You pick the two channels (the pair, Game and Chat by default; for example Chat and Media) with the two drop-downs at the ends of the slider. In the centre, both are at 100%. Left end = left channel 100% and right silent; right end = right channel 100% and left silent. The side you move away from stays at 100% and the other fades linearly (in amplitude) to zero. Channels outside the pair are not affected. Changing the pair applies at once without clicks.
- The Mic "Mic" fader and mute control what Line 5 receives. Muting the mic also mutes it in the sidetone and streaming mixes.

## EQ and presets

- Game, Chat, Media and Aux each have an EQ: 10 parametric bands (RBJ biquads: peaking, low/high shelf, low/high pass, notch; 20 Hz-20 kHz, ±12 dB, Q 0.1-10), preamp, bass boost (100 Hz shelf), treble boost (8 kHz shelf), voice clarity (3 kHz peak) and a safety limiter that keeps the channel at or below 0 dBFS.
- The EQ runs on the captured audio before the Monitoring/Streaming split, so both mixes hear it (as in Sonar). The mic has the same EQ as a stage of its processing chain (see below), without the safety limiter.
- Changes crossfade over one buffer, so moving a band or switching a preset does not click. A flat EQ leaves the audio bit-for-bit unchanged.
- Presets come in two categories. **Channel presets** (built-in: Flat, Bass Boost, Bright, Loudness, Footsteps, Voice Clarity, Movie Dialog) apply to Game, Chat, Media and Aux. **Mic presets** (built-in: Flat, Broadcast, Warm, Clarity) apply only to the mic EQ. You cannot apply one category to the other. Your presets are saved in `presets.json` next to `settings.json`. A channel shows "modified" when you change it after applying a preset.
- **Import from Sonar**: "Import from Sonar" in the EQ tab's preset menu (or `POST /api/v1/presets/import/sonar`) reads a temporary read-only copy of SteelSeries Sonar's database. It never writes to Sonar's files. Sonar's mic configs become mic presets. Features we lack (surround, reverb, smart volume, chat noise reduction, and Sonar's own mic noise cancelling, gate and volume stabilizer) are skipped and listed.

## Mic processing

The mic goes through a processing chain before it reaches Line 5, the sidetone and the streaming mix. The order is fixed:

1. **Input gain** (-20..+20 dB).
2. **High-pass** at about 80 Hz (adjustable 20..300 Hz). Removes rumble and handling noise.
3. **Noise suppression** with RNNoise, an AI denoiser (BSD licence, see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)). The strength blends denoised and original audio. It adds **20 ms** of latency at 48 kHz. RNNoise needs 48 kHz, so a mic at another rate (8..192 kHz) is resampled to 48 kHz and back (windowed-sinc, no allocation on the audio thread). That adds about 1.7 ms at 44.1 kHz and 1.5 ms at 96 kHz.
4. **Noise gate** with threshold, hysteresis, attack, hold, release and range.
5. **EQ**: the same EQ as the channels (10 bands, preamp, bass/treble, voice clarity), with mic presets. It comes after the denoiser and the gate, so its boosts do not raise the noise they work on, and before the compressor, so the compressor reacts to the final tone. It has no limiter of its own (stage 7 is the limiter). On by default with the mic Flat preset, which changes nothing.
6. **Compressor**: one "amount" knob, or manual threshold, ratio, attack, release, knee and makeup.
7. **Limiter**: a ceiling (default -1 dBFS), so the mic never clips into Line 5.

Processing is off by default (also for existing settings files). Turn it on in the Mic chain tab or with `PATCH /api/v1/channels/mic/processing` (see [docs/API.md](docs/API.md#mic-processing)). The mic EQ uses the channel EQ endpoints with the channel id `mic` (`/api/v1/channels/mic/eq`, see [docs/API.md](docs/API.md#mic-eq)). Each stage has its own switch. Changes are smooth: no clicks. The meters show the input and output level, whether the gate is open, and how much the gate, compressor and limiter reduce the level.

If you use the mixer's noise suppression, turn off Discord's own noise suppression (Krisp) and its automatic gain control.

## Set up Discord, OBS and games

- **Discord**:
  - Set Input Device to `Line 5 (Virtual Audio Cable)`.
  - Set Output Device to `Line 2 (Virtual Audio Cable)` (Chat).
  - Turn off Discord's own noise suppression and auto gain if they sound wrong.
- **OBS**: add an *Audio Input Capture* source on `Line 6 (Virtual Audio Cable)`. Mute OBS's desktop and mic sources, so you do not capture audio twice.
- **Games, browsers, music**: drag the app onto a channel strip in the UI (or use the Apps tab), or set the output in Windows Settings > System > Sound > Volume mixer.

## Per-app routing

The UI lists apps that have audio sessions: on the channel strip they are routed to, or in the "Not routed" tray. Drag an app onto a strip to route it there, or use its menu (the dots on the app) or the Apps tab, which also has Reset and Reset all apps.

The mixer sets the app's Windows per-app output device for the console and multimedia roles. EarTrumpet uses the same method: the undocumented `IAudioPolicyConfigFactory` from `Windows.Media.Internal.AudioPolicyConfig`. The mixer tries the Win10 21H2+/Win11 interface GUID first, then the older one.

Notes:
- **Windows stores this setting per app.** It stays in place after the mixer closes. To undo it, use **Reset** on the app, or **Reset all apps**. Reset all apps also clears per-app devices that you set in Windows yourself.
- Some apps switch only after they restart playback, or after you restart the app.
- Windows routes by executable, so routing does not work well for MME-only apps or multi-process browsers.

## Engine notes

- All devices open in shared mode at their Windows mix format. The VAC cables stay at their fixed 48 kHz format.
- Each source feeds a ring buffer for each output. Each output reads through a drift-compensating resampler. A PI controller on the buffer fill level adjusts the rate by at most ±0.5%. The resampler also converts sample rates.
- VAC runs on the system timer, so it drifts against the headphones and the mic. The mixer logs drift once a minute (`Drift ...` lines) and shows it in the System tab (engine table) and in the engine status chip. The mixer does not use VAC's own clock correction.
- Unplugged or invalidated devices are reopened automatically, through device notifications and a 1 s supervisor loop. A failed device is retried every 3 s.
- The mixer never offers VAC endpoints as the monitoring output or the mic input. This prevents feedback loops.

## Not done yet

- Virtual surround, reverb and smart volume (Sonar has them; the EQ import skips them).
- App icons
- Latency: all streams are shared mode, about 40-60 ms end to end. Exclusive mode and `IAudioClient3` are not used.
