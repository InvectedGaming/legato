# audiomixer

A Sonar-style audio mixer for Windows 11. It uses Virtual Audio Cable (VAC) lines as virtual devices. Working title.

- **Engine** (`src/AudioMixer.Engine`): WASAPI shared-mode, event-driven capture and render, float32 mixing, drift-compensated resampling, device mapping, per-app routing, settings.
- **App** (`src/AudioMixer.App`): the host. It serves the versioned **v1 API** (REST + WebSocket) and a throwaway test UI, on `127.0.0.1` only. Any frontend can use the API without backend changes. See [docs/API.md](docs/API.md).
- **Contract** (`api/`): `openapi.json` (OpenAPI 3) and `events.schema.json` (WebSocket messages). Both are generated from the code. Tests fail if the committed copies differ from the generated ones.
- **TypeScript client** (`clients/ts`): types generated from the spec, plus a typed WebSocket wrapper.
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
| `--no-audio` | `AUDIOMIXER_NO_AUDIO=1` | Open no audio streams. Devices and sessions are still read. Use this for UI work next to a running mixer. |
| `--token T` | `AUDIOMIXER_TOKEN` | Use `T` as the API token instead of a random one (16-200 characters from `A-Z a-z 0-9 - _`). For tools and dev. The log shows only its first 4 characters. |

Settings are saved in `%APPDATA%\audiomixer\settings.json`, EQ presets in `presets.json` in the same folder.

To run a second instance next to a running mixer, without touching its audio or settings:

```
dotnet run --project src/AudioMixer.App -- --port 47801 --no-audio --no-browser --settings $env:TEMP\audiomixer-dev.json
```

Run the tests with `dotnet test`. If the app is running, its DLLs in `bin` are locked. Build into another folder with `dotnet test --artifacts-path $env:TEMP\audiomixer-build`.

## API

The full guide is [docs/API.md](docs/API.md). It covers the concepts, every endpoint and event, errors, and how to build a frontend.

- **Authentication**: every call except `GET /api/v1/version` and `GET /api/v1/health` needs the per-launch API token (`Authorization: Bearer <token>`; for the WebSocket, the subprotocols `audiomixer.bearer, <token>`). The app's own page gets the token injected into `index.html`. See "Authentication" in [docs/API.md](docs/API.md).
- REST under `/api/v1`, for example `GET /api/v1/state` and `PATCH /api/v1/channels/game`. Errors are RFC 7807 `application/problem+json`.
- WebSocket `/api/v1/events`: one snapshot when you connect, then typed delta events with a version number that only goes up, and level meters at 25 Hz.
- `GET /api/v1/health` always answers 200 with a `status` (`ok`, `degraded`, `down`), so a UI can show a down engine.
- App sessions are read every 2 s only while a WebSocket client is connected.
- `GET /api/v1/version` lists capability flags (`eq`, `presets`, `micProcessing` and `micEq` are on), so a UI can detect features.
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

Renaming a device in Windows does not break the mapping. Channel names (Game, Chat, ...) are stored in the app settings. To change a name, double-click it in the UI, or use `PATCH /api/v1/channels/{id}` with a `name`. The app never renames Windows devices.

The VAC code sits behind `IVirtualDriverBackend`. A different virtual driver can replace it.

## Mixes

- **Monitoring** goes to your headphones (default: Arctis Nova 7 headphones). It mixes each channel's Monitor fader, the ChatMix balance, and mic sidetone (off by default). The master Monitor fader sets the overall level.
- **Streaming** goes to Line 6. It mixes each channel's Stream fader and the mic's Stream fader. The master Stream fader sets the overall level.
- **ChatMix** affects monitoring only. You pick the two channels (the pair, Game and Chat by default; for example Chat and Media) with the two drop-downs at the ends of the slider. In the centre, both are at 100%. Left end = left channel 100% and right silent; right end = right channel 100% and left silent. The side you move away from stays at 100% and the other fades linearly (in amplitude) to zero. Channels outside the pair are not affected. Changing the pair applies at once without clicks.
- The Mic "Mic" fader and mute control what Line 5 receives. Muting the mic also mutes it in the sidetone and streaming mixes.

## EQ and presets

- Game, Chat, Media and Aux each have an EQ: 10 parametric bands (RBJ biquads: peaking, low/high shelf, low/high pass, notch; 20 Hz-20 kHz, ±12 dB, Q 0.1-10), preamp, bass boost (100 Hz shelf), treble boost (8 kHz shelf), voice clarity (3 kHz peak) and a safety limiter that keeps the channel at or below 0 dBFS.
- The EQ runs on the captured audio before the Monitoring/Streaming split, so both mixes hear it (as in Sonar). The mic has the same EQ as a stage of its processing chain (see below), without the safety limiter.
- Changes crossfade over one buffer, so moving a band or switching a preset does not click. A flat EQ leaves the audio bit-for-bit unchanged.
- Presets come in two categories. **Channel presets** (built-in: Flat, Bass Boost, Bright, Loudness, Footsteps, Voice Clarity, Movie Dialog) apply to Game, Chat, Media and Aux. **Mic presets** (built-in: Flat, Broadcast, Warm, Clarity) apply only to the mic EQ. You cannot apply one category to the other. Your presets are saved in `presets.json` next to `settings.json`. A channel shows "modified" when you change it after applying a preset.
- **Import from Sonar**: the "Import Sonar presets" button (or `POST /api/v1/presets/import/sonar`) reads a temporary read-only copy of SteelSeries Sonar's database. It never writes to Sonar's files. Sonar's mic configs become mic presets. Features we lack (surround, reverb, smart volume, chat noise reduction, and Sonar's own mic noise cancelling, gate and volume stabilizer) are skipped and listed.

## Mic processing

The mic goes through a processing chain before it reaches Line 5, the sidetone and the streaming mix. The order is fixed:

1. **Input gain** (-20..+20 dB).
2. **High-pass** at about 80 Hz (adjustable 20..300 Hz). Removes rumble and handling noise.
3. **Noise suppression** with RNNoise, an AI denoiser (BSD licence, see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)). The strength blends denoised and original audio. It adds **20 ms** of latency at 48 kHz. RNNoise needs 48 kHz, so a mic at another rate (8..192 kHz) is resampled to 48 kHz and back (windowed-sinc, no allocation on the audio thread). That adds about 1.7 ms at 44.1 kHz and 1.5 ms at 96 kHz.
4. **Noise gate** with threshold, hysteresis, attack, hold, release and range.
5. **EQ**: the same EQ as the channels (10 bands, preamp, bass/treble, voice clarity), with mic presets. It comes after the denoiser and the gate, so its boosts do not raise the noise they work on, and before the compressor, so the compressor reacts to the final tone. It has no limiter of its own (stage 7 is the limiter). On by default with the mic Flat preset, which changes nothing.
6. **Compressor**: one "amount" knob, or manual threshold, ratio, attack, release, knee and makeup.
7. **Limiter**: a ceiling (default -1 dBFS), so the mic never clips into Line 5.

Processing is off by default (also for existing settings files). Turn it on in the Mic processing panel or with `PATCH /api/v1/channels/mic/processing` (see [docs/API.md](docs/API.md#mic-processing)). The mic EQ uses the channel EQ endpoints with the channel id `mic` (`/api/v1/channels/mic/eq`, see [docs/API.md](docs/API.md#mic-eq)). Each stage has its own switch. Changes are smooth: no clicks. The meters show the input and output level, whether the gate is open, and how much the gate, compressor and limiter reduce the level.

If you use the mixer's noise suppression, turn off Discord's own noise suppression (Krisp) and its automatic gain control.

## Set up Discord, OBS and games

- **Discord**:
  - Set Input Device to `Line 5 (Virtual Audio Cable)`.
  - Set Output Device to `Line 2 (Virtual Audio Cable)` (Chat).
  - Turn off Discord's own noise suppression and auto gain if they sound wrong.
- **OBS**: add an *Audio Input Capture* source on `Line 6 (Virtual Audio Cable)`. Mute OBS's desktop and mic sources, so you do not capture audio twice.
- **Games, browsers, music**: use the Apps panel in the UI, or set the output in Windows Settings > System > Sound > Volume mixer.

## Per-app routing

The Apps panel lists apps that have audio sessions. Pick a channel for an app to route it there.

The mixer sets the app's Windows per-app output device for the console and multimedia roles. EarTrumpet uses the same method: the undocumented `IAudioPolicyConfigFactory` from `Windows.Media.Internal.AudioPolicyConfig`. The mixer tries the Win10 21H2+/Win11 interface GUID first, then the older one.

Notes:
- **Windows stores this setting per app.** It stays in place after the mixer closes. To undo it, use **Reset** on the app, or **Reset all apps**. Reset all apps also clears per-app devices that you set in Windows yourself.
- Some apps switch only after they restart playback, or after you restart the app.
- Windows routes by executable, so routing does not work well for MME-only apps or multi-process browsers.

## Engine notes

- All devices open in shared mode at their Windows mix format. The VAC cables stay at their fixed 48 kHz format.
- Each source feeds a ring buffer for each output. Each output reads through a drift-compensating resampler. A PI controller on the buffer fill level adjusts the rate by at most ±0.5%. The resampler also converts sample rates.
- VAC runs on the system timer, so it drifts against the headphones and the mic. The mixer logs drift once a minute (`Drift ...` lines) and shows it in the Engine table. The mixer does not use VAC's own clock correction.
- Unplugged or invalidated devices are reopened automatically, through device notifications and a 1 s supervisor loop. A failed device is retried every 3 s.
- The mixer never offers VAC endpoints as the monitoring output or the mic input. This prevents feedback loops.

## Not done yet

- Virtual surround, reverb and smart volume (Sonar has them; the EQ import skips them).
- App icons
- Latency: all streams are shared mode, about 40-60 ms end to end. Exclusive mode and `IAudioClient3` are not used.
