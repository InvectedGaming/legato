# audiomixer API v1

This is the contract between the audiomixer backend and any frontend. A frontend renders the state that the server sends and sends commands. It does no audio math: dB values, meter levels, ChatMix levels, drift and health come from the server.

- Machine-readable spec: [`api/openapi.json`](../api/openapi.json) (OpenAPI 3.0). The server also serves it at `GET /api/v1/openapi.json`.
- WebSocket messages: [`api/events.schema.json`](../api/events.schema.json) (JSON Schema 2020-12). The server also serves it at `GET /api/v1/events.schema.json`.
- Typed TypeScript client: [`clients/ts`](../clients/ts).

- Behaviour behind the values (formulas, rounding, defaults, built-in presets, the compressor mapping, the settings file, exit codes): [`docs/BEHAVIOUR.md`](BEHAVIOUR.md), with its data tables in [`spec/`](../spec).

Tests generate both spec files from the code and fail if the committed copies differ. See [Changing the contract](#changing-the-contract).

## Contents

- [Concepts](#concepts)
- [Conventions](#conventions)
- [Security](#security)
- [Authentication](#authentication)
- [Endpoints](#endpoints)
- [Effect chains](#effect-chains)
- [Events (WebSocket)](#events-websocket)
- [Data types](#data-types)
- [Errors](#errors)
- [Building a frontend](#building-a-frontend)
- [Extension points](#extension-points)
- [Changing the contract](#changing-the-contract)

## Concepts

| Term | Meaning |
|---|---|
| **Channel** | An input strip. Ids: `game`, `chat`, `media`, `aux` (apps play into them through a virtual cable) and `mic` (your real microphone). The ids are stable. Display names are separate and can be changed. |
| **Mix** | An output. `monitoring` goes to your headphones. `streaming` goes to the stream cable that OBS records. Each channel has one fader for each mix. |
| **Fader** | `volume` is 0..100, `muted` is true or false. The taper is square-law: 100 = 0 dB, 50 = -12 dB, 0 = silence. `gainDb` is the dB value at that position, for display. |
| **Mic processing** | A chain of effects on the mic, in a fixed order: input gain, high-pass, AI noise suppression, noise gate, EQ, compressor, limiter. It runs before the mic main fader, so the Mic cable, sidetone and the streaming mix all get the processed mic. There is a global on/off switch and one switch per stage. |
| **Main** | Only the mic has a main fader. It sets what the virtual mic sends to apps such as Discord. Muting it mutes the mic in every mix. |
| **Master** | One master fader for each mix. Only the streaming mix can be renamed. |
| **ChatMix** | A balance between two channels, the **pair** (`left` and `right`), in the **monitoring** mix only. The default pair is Game (left) and Chat (right). `balance` -1..+1: -1 = left channel 100%, right silent (exactly 0). 0 = both 100% (no attenuation). +1 = right 100%, left silent. Between the centre and an end, the side you move away from stays at 100% and the other side fades linearly in amplitude (`1 - |balance|`) to exactly 0. `leftLevel` and `rightLevel` are these amplitudes in percent. Channels outside the pair are not affected. |
| **Effective gain** | `channel.effective` is the total gain from a channel to each mix output. It includes mute, ChatMix, the mic main fader and the master fader. `null` means silent. |
| **Devices** | Real Windows devices: monitoring outputs and microphones. Virtual-cable endpoints are never listed, because using them would cause feedback loops. |
| **Sessions** | Apps that have audio sessions. You can route an app to a playback channel. Windows stores this setting for each app, and it stays after the mixer closes. |
| **EQ** | A per-channel effect chain on game, chat, media and aux (10 parametric bands, preamp, bass/treble boost, voice clarity, safety limiter). It runs before the mixes split, so both mixes hear it. The mic has the same EQ (without the safety limiter) as a stage of its processing chain. See [EQ](#eq) and [Mic EQ](#mic-eq). |
| **Preset category** | Presets are either `channel` presets (for game, chat, media, aux) or `mic` presets (for the mic EQ only). A preset can only be applied within its category. See [Presets](#presets). |
| **Preset** | A named set of EQ values. Built-in presets are read-only; user and Sonar-imported presets can be edited. A channel remembers the preset it came from and whether it was `modified`. |
| **Effect chain** | Capability `effectChains` (the Rust implementation). Every channel's processing is an ordered list of **stages** (gain, filters, AI noise suppression, gate, expander, EQ, compressor, limiter, de-esser, saturation) that you can reorder, add, remove, duplicate and switch. The fixed EQ and mic processing above become the default chains, and their endpoints keep working on the first stage of each type. See [Effect chains](#effect-chains). |
| **Version** | A state version number. It only goes up. Each state delta event adds exactly 1. Use it to detect missed updates. |

## Conventions

- Base path: `/api/v1`. Breaking changes require `/api/v2`. Within v1, the server can add optional request fields, response fields, enum values, endpoints and event types. **Clients must ignore unknown response fields and unknown event types.**
- JSON in camelCase. Enums are lower-camelCase strings (`game`, `otherDevice`). The server never uses integers for enums. Every documented response property is always present. Optional values are `null`, not left out.
- **Unknown request properties are rejected** with 400. This catches typos such as `volum`. Request bodies are matched exactly: property names and enum values are case-sensitive (`"Monitoring"` and `"Peaking"` are errors), a property may appear only once per object, and numbers must be JSON numbers (`"50"` is an error). All of these are 400 `bad_request`.
- `GET` reads data. `PATCH` updates part of a resource: properties you leave out (or set to `null`) do not change, and all changes in one request apply together. `PUT` replaces one value or selection. `POST` runs an action. `DELETE` removes a route.
- Every successful mutation returns the updated resource with status **200**.
- Every successful (2xx) `/api/v1` response has the header `X-State-Version` with the state version after the request. Error responses may omit it.
- Request bodies need `Content-Type: application/json`. Any other content type returns 415.
- Ids in the path: an unknown id returns **404** (for example `/channels/stream` or `/sessions/999`). A value with the wrong format returns **400** (for example `/sessions/abc`).
- Ids in the body: an unknown device id returns **404**. Other bad values (out of range, wrong type, an unknown enum string) return **400**.

## Security

- The server listens on `127.0.0.1` only.
- The `Host` header must be `127.0.0.1:<port>` or `localhost:<port>`. This blocks DNS rebinding. If the browser sends an `Origin` header, it must be the server's own origin. Both checks apply to every route, including the WebSocket. Any other request gets 403 `forbidden`.
- A frontend must be served by the mixer itself (from `wwwroot`) or use a non-browser client. Non-browser clients send no `Origin` header. The server does not support CORS.
- Every call except `GET /version` and `GET /health` needs the per-launch API token. See [Authentication](#authentication).

## Authentication

On every start the app generates a random API token: 256 bits from the operating system's cryptographic random generator, encoded as 43 base64url characters. It lives only in memory, so a restart invalidates it.

**What needs it.** Every `/api/v1` request and the WebSocket, except `GET /api/v1/version` and `GET /api/v1/health`. Those two stay open so that tooling can find the app and check that it is alive without any secret. They reveal no state. The spec (`/openapi.json`) and the event schema need the token like everything else.

**REST.** Send `Authorization: Bearer <token>`. The scheme name is case-insensitive. A token in the query string is not accepted, because URLs end up in logs.

**WebSocket.** Browsers cannot set headers on a WebSocket, so the token travels in the `Sec-WebSocket-Protocol` header as a pair of subprotocols: `audiomixer.bearer, <token>`. In a browser: `new WebSocket(url, ["audiomixer.bearer", token])`. The server answers with the subprotocol `audiomixer.bearer` only and never echoes the token. Non-browser clients may send `Authorization: Bearer <token>` on the upgrade request instead. There is no query-string option.

**Failure.** A missing or wrong token returns `401` with `application/problem+json`, code `unauthorized`, and `WWW-Authenticate: Bearer`. For the WebSocket this is an HTTP 401 on the handshake, so the connection never opens. The check runs after the Host and Origin checks and before routing and validation, so an unauthenticated caller learns nothing about which paths exist. The token is compared in constant time.

**How the app's own UI gets the token.** When the server sends `index.html` it writes the token into `<meta name="audiomixer-token" content="...">`. The page script reads it and sends it explicitly with every call. Why this and not a cookie:
- A cookie is sent automatically with every request to `127.0.0.1`, whatever the port, and `SameSite` treats all ports on one host as the same site. Another local web server's page could then drive the mixer with the user's own cookie. A token that the page must read and attach has no such ambient authority.
- Another origin cannot read the page. Cross-origin reads are blocked (the server sends no CORS headers), the Host and Origin checks reject foreign origins, and the page is sent with `Cache-Control: no-store`, `X-Frame-Options: DENY` and `frame-ancestors 'none'`. If a browser marks the load as cross-site (`Sec-Fetch-Site: cross-site` or `same-site`), the server sends the page with an empty token.
- Other static files (the UI's scripts, styles and fonts under `/assets/`) never contain the token.

**What this does not do.** It does not protect against a hostile process running as the same Windows user: that process can fetch `/` and read the token, as it could read the app's memory. The token stops web pages and other cross-origin or blind local callers, and it makes the API unusable without a deliberate step.

**Tooling and dev.** A tool that is not served by the app needs the token. Start the app with `--token <value>` (or `AUDIOMIXER_TOKEN`) so that you know it. The value must be 16 to 200 characters from `A-Z a-z 0-9 - _`; anything else stops the app at start-up. The log shows only the first four characters and the length, never the full token. Without an override the log says the token is random for this launch.

```http
GET /api/v1/state
Authorization: Bearer <token>
```

## Endpoints

| Method | Path | Body | Returns | Errors |
|---|---|---|---|---|
| GET | `/version` | | `VersionInfo` (`capabilities`, `limits`, `deviceRenameError`, `routingSimulated`). No token needed. | |
| GET | `/health` | | `Health` (always 200, even when the engine is down; read `status`). No token needed. | |
| GET | `/state` | | `State` (everything) | |
| GET | `/engine` | | `EngineStatus` | |
| GET | `/channels` | | `Channel[]` | |
| GET | `/channels/{channelId}` | | `Channel` | 404 |
| PATCH | `/channels/{channelId}` | `ChannelUpdate` | `Channel` | 400, 404 |
| GET | `/channels/mic/processing` | | `MicProcessing` | |
| PATCH | `/channels/mic/processing` | `MicProcessingUpdate` | `MicProcessing` | 400 |
| POST | `/channels/mic/processing/reset` | | `MicProcessing` (every stage back to defaults, the mic EQ to the mic Flat preset; the global switch is kept) | |
| GET | `/master` | | `Master` | |
| PATCH | `/master` | `MasterUpdate` | `Master` | 400 |
| GET | `/chatmix` | | `ChatMix` | |
| PUT | `/chatmix` | `{ "balance"?: -1..1, "left"?: id, "right"?: id }` (at least one) | `ChatMix` | 400 |
| GET | `/devices` | | `Devices` | |
| PUT | `/devices/output` | `{ "id": "<device id>" }` | `Devices` | 400, 404 |
| PUT | `/devices/input` | `{ "id": "<device id>" }` | `Devices` | 400, 404 |
| POST | `/devices/refresh` | | `Devices` | |
| GET | `/sessions` | | `AppSession[]` (reads Windows sessions again) | |
| GET | `/sessions/{pid}` | | `AppSession` | 400, 404 |
| PUT | `/sessions/{pid}/route` | `{ "channel": "game" }` | `AppSession` | 400, 404, 409, 503 |
| DELETE | `/sessions/{pid}/route` | | `AppSession` | 400, 404, 503 |
| POST | `/sessions/reset-routes` | | `AppSession[]` | 503 |
| GET | `/eq` | | `ChannelEq[]` (game, chat, media, aux, mic) | |
| GET | `/channels/{channelId}/eq` | | `ChannelEq` (also `mic`) | 404 |
| PATCH | `/channels/{channelId}/eq` | `EqUpdate` | `ChannelEq` | 400, 404 |
| PUT | `/channels/{channelId}/eq/preset` | `{ "presetId": "footsteps" }` | `ChannelEq` | 400, 404, 409 (preset of the other category) |
| GET | `/channels/{channelId}/eq/response?points=N` | | `EqResponse` (dB vs Hz) | 400, 404 |
| GET | `/presets?channel=id` | | `Preset[]` | 400 |
| GET | `/presets/{presetId}` | | `Preset` | 404 |
| POST | `/presets` | `PresetCreate` | `Preset` | 400, 409 |
| PATCH | `/presets/{presetId}` | `PresetUpdate` | `Preset` | 400, 404, 409 |
| DELETE | `/presets/{presetId}` | | `Preset[]` (the remaining presets) | 404, 409 |
| POST | `/presets/import/sonar` | `{ "includeBuiltIn"?: bool }` (body optional) | `SonarImportReport` | 400, 404, 409 |
| GET | `/settings` | | `SettingsInfo` | |
| PUT | `/settings` | `{ "document": { ... } }` | `SettingsInfo` | 400 |
| GET | `/device-names` | | `DeviceNames` (pings the helper first) | |
| PATCH | `/device-names` | `{ "reapplyOnStart"?: bool }` | `DeviceNames` | 400 |
| POST | `/channels/{channelId}/rename-device` | `{ "name"?: string, "restore"?: bool }` | `DeviceRenameResult` | 400, 404, 409, 429, 502, 503 |
| POST | `/master/streaming/rename-device` | `{ "name"?: string, "restore"?: bool }` | `DeviceRenameResult` | 400, 409, 429, 502, 503 |
| GET | `/effects` | | `Effect[]`, the effect catalog (capability `effectChains`) | |
| GET | `/channels/{channelId}/chain` | | `Chain` (capability `effectChains`) | 404 |
| PUT | `/channels/{channelId}/chain` | `ChainUpdate` | `Chain` | 400, 404, 409 |
| PATCH | `/channels/{channelId}/chain/stages/{stageId}` | `ChainStageUpdate` | `Chain` | 400, 404, 409 |
| GET | `/openapi.json` | | OpenAPI document | |
| GET | `/events.schema.json` | | JSON Schema of the events | |
| WS | `/events` | | event stream | 400 if not a WebSocket upgrade, 401, 403 |

### Channels

```http
PATCH /api/v1/channels/chat
Content-Type: application/json

{ "name": "Discord", "monitoring": { "volume": 70 }, "streaming": { "muted": true } }
```

```json
{
  "id": "chat", "name": "Discord", "defaultName": "Chat", "kind": "playback", "routable": true,
  "main": null,
  "monitoring": { "volume": 70, "muted": false, "gainDb": -6.2 },
  "streaming": { "volume": 100, "muted": true, "gainDb": 0 },
  "effective": { "monitoringDb": -6.2, "streamingDb": null },
  "virtualDevice": { "line": 2, "playbackEndpoint": "Line 2 (Virtual Audio Cable)", "recordingEndpoint": "Line 2 (Virtual Audio Cable)",
                     "appEndpoint": "Line 2 (Virtual Audio Cable)", "mapped": true }
}
```

- `name: ""` resets the name to `defaultName`. Names are trimmed. The maximum is `limits.nameMaxLength` (40) characters. Control characters are rejected.
- `main` is accepted only for `mic`. Sending it for other channels returns 400.
- `virtualDevice.appEndpoint` is the Windows device that other apps should select for this channel. For playback channels, apps play to it. For `mic`, apps record from it.

### Mic processing

Capability flag: `micProcessing`. With `effectChains` (Rust) the mic chain is editable and this endpoint is a view of the first stage of each type, see [Legacy endpoints on chains](#legacy-endpoints-on-chains). Without it, the mic is processed in this fixed order (`order` in the response):

1. `inputGain`: trim, `gainDb` -20..+20.
2. `highPass`: 12 dB/octave Butterworth high-pass, `frequencyHz` 20..300 (80 removes rumble and handling noise).
3. `noiseSuppression`: AI noise suppression with [RNNoise](https://gitlab.xiph.org/xiph/rnnoise). `strength` 0..100 blends the denoised and the original (time-aligned) signal. RNNoise needs 48 kHz: at any other mic rate from 8000 to 192000 Hz the stage resamples to 48 kHz (windowed-sinc, Kaiser window, 32 zero crossings) and back, and `resampled` is true. While it is active it adds **20 ms** of latency at 48 kHz (10 ms to collect a 480-sample frame, 10 ms model delay), plus the resampler delay at other rates: **about 1.7 ms at 44.1 kHz** (21.7 ms in total) and **about 1.5 ms at 96 kHz** (21.5 ms). `latencyMs` reports the exact value. The other stages add none.
4. `gate`: opens when the peak level rises above `thresholdDb`. It closes when the level falls below `thresholdDb - hysteresisDb` and `holdMs` has passed, so a level near the threshold does not make it chatter. `attackMs` is the opening time, `releaseMs` the closing fade, `rangeDb` the attenuation when closed (-90 = mute).
5. `eq`: the [mic EQ](#mic-eq). It is configured through `/channels/mic/eq`, not here: its `enabled` is the stage switch. It comes after the denoiser and the gate, so its boosts do not raise the noise those stages work on, and before the compressor, so the compressor reacts to the tone the listener hears. Default: on, mic Flat preset (transparent).
6. `compressor`: `mode: "simple"` uses one knob, `amount` 0..100 (light to heavy). `mode: "manual"` uses `thresholdDb`, `ratio`, `attackMs`, `releaseMs`, `kneeDb` and `makeupDb`. `effective` always shows the parameters in use. Manual values may be sent in simple mode; they are stored for later.
7. `limiter`: the output never exceeds `ceilingDb` (no look-ahead, so no latency). It keeps the mic from clipping into the Mic cable. It is the only limiter in the chain: the mic EQ has none.

After the chain come the mic main fader (Mic cable), the sidetone fader (monitoring) and the mic streaming fader.

```http
PATCH /api/v1/channels/mic/processing
{ "enabled": true, "gate": { "thresholdDb": -45 }, "compressor": { "mode": "simple", "amount": 60 } }
```

returns the whole chain:

```json
{
  "enabled": true,
  "order": ["inputGain", "highPass", "noiseSuppression", "gate", "eq", "compressor", "limiter"],
  "latencyMs": 20,
  "inputGain": { "enabled": true, "gainDb": 0 },
  "highPass": { "enabled": true, "frequencyHz": 80 },
  "noiseSuppression": { "enabled": true, "strength": 100, "engine": "rnnoise", "available": true, "active": true, "status": null, "latencyMs": 20, "resampled": false },
  "gate": { "enabled": true, "thresholdDb": -45, "hysteresisDb": 6, "attackMs": 1, "holdMs": 100, "releaseMs": 150, "rangeDb": -60 },
  "compressor": { "enabled": true, "mode": "simple", "amount": 60, "thresholdDb": -18, "ratio": 3, "attackMs": 5, "releaseMs": 120, "kneeDb": 6, "makeupDb": 0,
                  "effective": { "thresholdDb": -25, "ratio": 4.2, "attackMs": 5, "releaseMs": 150, "kneeDb": 6, "makeupDb": 9.52 } },
  "limiter": { "enabled": true, "ceilingDb": -1, "releaseMs": 50 }
}
```

- `enabled` is the global switch. `false` bypasses the whole chain: the mic is bit-for-bit untouched. Stage settings are kept.
- Each stage has its own `enabled`. Switching a stage or the whole chain on or off crossfades over 10 ms, and parameter changes are smoothed, so changes never click.
- The ranges are in `limits.micProcessing` from `GET /version`. A value outside its range returns 400 `validation_failed` with the field path (for example `gate.thresholdDb`). An empty body returns 400 too.
- `noiseSuppression.available` is false if the RNNoise library could not be loaded. `active` is true only when the denoiser runs now (chain and stage on, library loaded, the mic running at 8000..192000 Hz). Otherwise `status` gives the reason as display text. `resampled` is true when the mic does not run at 48 kHz.
- `latencyMs` is the delay the chain adds right now.
- Defaults (a new settings file, and what `reset` restores): chain off; `inputGain` 0 dB; `highPass` 80 Hz; `noiseSuppression` strength 100; `gate` threshold -50 dB, hysteresis 6 dB, attack 1 ms, hold 100 ms, release 150 ms, range -60 dB; `compressor` simple, amount 50 (manual values: threshold -18 dB, ratio 3, attack 5 ms, release 120 ms, knee 6 dB, makeup 0 dB); `limiter` ceiling -1 dBFS, release 50 ms. Every stage switch is on. `compressor.effective` for a simple `amount` follows [`spec/compressor-amount.json`](../spec/compressor-amount.json) exactly (threshold -10 to -35 dBFS and ratio 1.5:1 to 6:1, linear in `amount`, knee 6 dB, attack 5 ms, release 150 ms, makeup half the reduction of a 0 dBFS peak, each rounded to 2 decimals; see [BEHAVIOUR.md 7.3](BEHAVIOUR.md#73-compressor-amount)). In manual mode it is the manual values rounded to 2 decimals.
- The settings are saved with the other settings (`mic.processing` in the settings document; the mic EQ in `eq.Mic`). Settings files from before this feature get the defaults with processing **off**, so the mic sounds the same until the user turns it on.
- `POST /channels/mic/processing/reset` also puts the mic EQ back to the mic Flat preset (on). It emits `eq.updated` and `mic.processing.updated` (two versions).
- Live values (input and output level, gate open or closed, gain reduction) are in the `meters` event, under `micProcessing`.

### Master

```http
PATCH /api/v1/master
{ "monitoring": { "volume": 80 }, "streaming": { "name": "OBS", "muted": false } }
```

Renaming `monitoring` returns 400. `streaming.name: ""` resets the name to `streaming.defaultName` (`Stream`); names follow the channel name rules (trimmed, at most `limits.nameMaxLength`).

### ChatMix

```http
PUT /api/v1/chatmix
{ "balance": 0.5 }
```
returns `{ "balance": 0.5, "left": "game", "right": "chat", "leftLevel": 50, "rightLevel": 100, "gameLevel": 50, "chatLevel": 100 }`.

The body may carry `balance`, `left`, `right`, or any combination, but at least one. Values you leave out do not change. One request applies all of them together.

```http
PUT /api/v1/chatmix
{ "left": "chat", "right": "media", "balance": 0.5 }
```

- `left` and `right` must be two different channels from `limits.routableChannelIds` (game, chat, media, aux). `mic` returns 400 `validation_failed`, and so does an equal pair. The check uses the current value for a side you leave out, so `{ "left": "chat" }` fails while `right` is still `chat`. An unknown id such as `stream` returns 400 `bad_request`.
- The pair is saved in the settings and restored at start. Settings files from before this feature get the default pair, game and chat. An invalid pair in a file is replaced by the default.
- Changing the pair takes effect at once. The engine ramps every gain change linearly across one audio buffer (about 10 ms), so a channel that enters or leaves the pair does not click.
- `gameLevel` and `chatLevel` are the ChatMix levels of those two channels (100 when the channel is not in the pair). They keep their old meaning for clients that only know Game and Chat. New clients should use `left`, `right`, `leftLevel` and `rightLevel`.
- The streaming mix is never affected.

### Devices

`PUT /devices/output` and `PUT /devices/input` take an `id` from `GET /devices`. They change only the mixer's own setting, never the Windows default device. An unknown id or a virtual-cable id returns 404.

### Sessions and routing

`PUT /sessions/{pid}/route` with `{ "channel": "media" }` routes an app to a channel. Only `limits.routableChannelIds` are allowed: `mic` returns 400. Windows stores the route for each executable, and it stays after the mixer closes. Some apps switch only after they restart playback. `DELETE` sets the app back to the Windows default.

`POST /sessions/reset-routes` clears **every** per-app device in Windows, including routes that you set outside the mixer. Ask the user to confirm first.

`AppSession.route` is one of these:
- `default`: the app follows the Windows default.
- `channel`: the app is routed to `channel`.
- `otherDevice`: the app is pinned to a device that is not a mixer channel. `pinnedDevice` gives its name.

`playingOn` lists the devices where the app has sessions now.

The server reads Windows sessions (a slow call) only when someone needs them:
- every 2 s **while at least one WebSocket client is connected**, and the timer stops when the last client disconnects;
- once, on every request to `GET /state`, `GET /sessions`, `GET /sessions/{pid}` and the route calls;
- once, when a WebSocket connects, so its snapshot is current.

With no client connected the server does not poll, so `sessions` in other responses (such as `/channels`) can be out of date until one of those calls runs.

Errors:
- 409 `conflict`: the channel's cable is not mapped.
- 503 `unavailable`: the Windows routing API failed.

### EQ

With `effectChains` (Rust) these endpoints are a view of the first `eq` stage of each channel's [effect chain](#effect-chains), and the safety limiter is the first `limiter` stage. Each app channel (game, chat, media, aux) has an effect chain. It runs on the captured audio **before** the split into the monitoring and streaming mixes, so both mixes hear it (as in Sonar). The mic has the same EQ as a stage of its processing chain: see [Mic EQ](#mic-eq). `limits.eq.channelIds` lists every channel with an EQ (game, chat, media, aux, mic); other ids return 404.

Order: preamp, 10 parametric bands, bass boost (low shelf at `limits.eq.bassFrequency`, 100 Hz), treble boost (high shelf at `limits.eq.trebleFrequency`, 8 kHz), voice clarity (peak at `limits.eq.voiceClarityFrequency`, 3 kHz), safety limiter.

- Bands are RBJ cookbook biquads. `type`: `peaking`, `lowShelf`, `highShelf`, `lowPass`, `highPass`, `notch`. `frequency` 20..20000 Hz, `gain` -12..+12 dB (peaking and shelves only), `q` 0.1..10. Each band has its own `enabled`.
- `enabled` is the global switch. When it is false the channel passes through untouched, limiter included.
- `limiter` keeps the channel at or below 0 dBFS (instant attack, 80 ms release), so boosts cannot clip. A flat EQ is bit-transparent: the limiter does nothing below full scale.
- Changes are click-free: the engine designs the new coefficients off to the side and crossfades from the old filters across one audio buffer (about 10 ms). Nothing is allocated on the audio thread.

```http
PATCH /api/v1/channels/game/eq
{ "bassBoost": 4, "bands": [ { "index": 0, "type": "highPass", "frequency": 80, "q": 0.7071 }, { "index": 5, "gain": -3.5 } ] }
```

returns the `ChannelEq`:

```json
{ "channel": "game", "presetId": "flat", "presetName": "Flat", "modified": true,
  "eq": { "enabled": true, "preamp": 0, "bassBoost": 4, "trebleBoost": 0, "voiceClarity": 0, "limiter": true,
          "bands": [ { "enabled": true, "type": "highPass", "frequency": 80, "gain": 0, "q": 0.7071 }, "...9 more" ] } }
```

- `bands` in a PATCH lists only the bands to change, each with its `index` (0..9, at most once per request). Out-of-range values return 400 `validation_failed` with field paths such as `bands[0].frequency`. Values are never clamped silently.
- `presetId` is the preset last applied. `modified` is true when the values differ from that preset (Sonar's "modified" marker). `PUT /channels/{id}/eq/preset` copies a preset's values into the channel and clears `modified`; sending the same preset again reverts edits.
- `GET /channels/{id}/eq/response?points=N` (2..`limits.eq.responsePointsMax`, default 128) returns the magnitude curve, log-spaced from 20 Hz to 20 kHz, computed at 48 kHz: `{ channel, enabled, sampleRate, points: [ { frequency, gainDb } ] }`. It shows the configured values even when `enabled` is false. `frequency` is rounded to 0.01 Hz and `gainDb` to 0.001 dB. Draw it as-is; a UI needs no DSP code.
- EQ values are stored in the settings document (`GET /settings`), so a settings backup includes them.

### Mic EQ

Capability flag: `micEq`. The mic EQ uses the same endpoints, request and response shapes as the channel EQ, with channel id `mic`:

| Method | Path | Body | Returns |
|---|---|---|---|
| GET | `/channels/mic/eq` | | `ChannelEq` (`channel: "mic"`) |
| PATCH | `/channels/mic/eq` | `EqUpdate` | `ChannelEq` |
| PUT | `/channels/mic/eq/preset` | `{ "presetId": "mic-broadcast" }` | `ChannelEq` (409 for a channel preset) |
| GET | `/channels/mic/eq/response?points=N` | | `EqResponse` |

- It is the `eq` stage of the [mic processing](#mic-processing) chain: input gain, high-pass, noise suppression, gate, **EQ**, compressor, limiter. It only affects the mic when mic processing is on (`micProcessing.enabled`); `eq.enabled` is the stage switch.
- Same controls as the channel EQ (preamp, 10 bands, bass/treble boost, voice clarity), **without the safety limiter**: the chain already ends in its own limiter (`micProcessing.limiter`), so the mic is never limited twice. `limiter` is always `false` on the mic EQ; sending `"limiter": true` returns 400 `validation_failed` (field `limiter`).
- Default: on, preset `mic-flat` (bit-transparent). It adds no latency. Changes crossfade over one buffer, like the channel EQ.
- It is part of the state (`state.eq`, the entry with `channel: "mic"`, last in the list) and of `GET /eq`. Changes emit `eq.updated` with `channel: "mic"`.
- Only mic presets can be applied (see [Presets](#presets)).
- Saved in the settings document as `eq.Mic` (added in settings version 3 of the mic EQ build; current version 4). Older settings files get the mic Flat preset, on, so the mic sounds the same as before.

### Presets

A preset is a named full set of EQ values: `{ id, name, builtIn, origin, channel, eq, category }`.

- `category`: `channel` or `mic`. Channel presets apply to game, chat, media and aux; mic presets apply only to the mic EQ. Applying a preset of the other category returns 409 `conflict`. The category follows `channel`: a mic preset always has `channel: "mic"`, a channel preset has an app channel or `null`. It never changes.
- `origin`: `builtIn` (shipped, read-only), `user`, or `sonar` (imported). The built-in presets and their exact values are [`spec/presets.builtin.json`](../spec/presets.builtin.json); they come first in `GET /presets`, in that order. Built-in channel presets: `flat`, `bass-boost`, `bright`, `loudness`, `footsteps`, `voice-clarity`, `movie-dialog`. Built-in mic presets: `mic-flat` (Flat), `mic-broadcast` (Broadcast: high-pass 90 Hz, body, less boxiness, presence, air), `mic-warm` (Warm: low shelf, softer highs), `mic-clarity` (Clarity: high-pass 100 Hz, less mud, voice clarity).
- For channel presets, `channel` is a hint for the channel the preset is meant for, or `null` for any. Any channel preset can be applied to any of game, chat, media and aux. `GET /presets?channel=game` lists the channel presets for game plus the ones for any channel; `GET /presets?channel=mic` lists the mic presets.
- `POST /presets` with `{ "name": "Night", "channel": "media", "eq": { "bassBoost": -4 } }` creates a preset from Flat plus those changes. With `{ "name": "Mine", "fromChannel": "chat" }` it copies chat's current EQ and links chat to the new preset ("save as"). Give `eq` or `fromChannel`, not both. `"channel": "mic"` or `"fromChannel": "mic"` makes a mic preset; `channel` and `fromChannel` must be of the same category (400 otherwise). A mic preset cannot have `"limiter": true` (400).
- `PATCH /presets/{id}` changes `name`, `channel` (or `clearChannel: true` for any app channel) and/or `eq` (changes to the preset's current values). The category cannot change: a channel preset cannot get `channel: "mic"`, and a mic preset cannot get another channel or `clearChannel` (400). Channels linked to the preset keep their values; their `modified` flag follows.
- `DELETE /presets/{id}` returns the remaining presets. Channels linked to it keep their values and get `presetId: null`.
- Built-in presets cannot be changed or deleted: 409 `conflict`.
- User and imported presets are saved in `presets.json` next to `settings.json`. They are not part of the settings document.

### Sonar import

`POST /presets/import/sonar` imports SteelSeries Sonar EQ configs as presets.

- The server copies `C:\ProgramData\SteelSeries\GG\apps\sonar\db\database.db` (and its `-wal`/`-shm` journal) to a private temp folder, opens the copy read-only, and deletes the folder afterwards. It never opens Sonar's own file for writing.
- By default only your own configs (`is_preset = 0`, Sonar's "Custom" per channel) are imported. `{ "includeBuiltIn": true }` also imports the presets SteelSeries ships (several hundred, mostly per game). `builtInSkipped` counts the ones not requested.
- Roles (`configs.vad`): 1 game, 2 chat, 3 mic, 4 media, 5 aux. Mic configs become **mic presets** (`category: "mic"`, named "Sonar Mic: ..."). These values come from the database contents. They are not the VAD driver role ids, which number the roles differently (Chat 0x1, Game 0x2, ChatCapture 0x3, Stream 0x4, Media 0x5, Aux 0x6).
- Mic configs carry only `parametricEQ` and `globalEnableState` of what we import. Their mic-only processing (`noiseReductionState`, `noiseCancelingState`, `noiseGateState`, `automaticNoiseGateState`, `volumeStabilizerState`, `impactNoiseReductionState`, `acousticEchoCancelingState`) is not imported and is listed in `ignoredFields`. Set the mixer's own [mic processing](#mic-processing) instead.
- Mapping: `parametricEQ.filter1..10` become bands 0..9 (`peakingEQ` peaking, `lowShelving` lowShelf, `highShelving` highShelf, `lowPass`, `highPass`, `notchFilter` notch; `qFactor` becomes `q`). `bassBoostState`, `trebleBoostState` and `voiceClarityState` values (when enabled) become the dB tone controls, `generalGain` the preamp, `globalEnableState` the global switch. `parametricEQ.enabled: false` disables all ten bands, including bands the config does not list.
- Fields we do not support (virtual surround, reverb, smart volume, chat noise reduction, unknown keys) are skipped and listed per preset in `ignoredFields`. Out-of-range values are clamped and listed in `warnings`; an unknown filter type disables that band and is listed in both.
- A re-import replaces the earlier import of the same Sonar config (`replaced: true`), so importing twice does not duplicate.
- Returns `{ source, imported: [ { preset, replaced, ignoredFields, warnings } ], skipped: [ { name, role, reason } ], builtInSkipped }`, in the order of Sonar's role, then user configs before shipped ones, then name. `ignoredFields` entries are field paths (`smartVolume`, `parametricEQ.filter9.slope`, `parametricEQ.filter8.type (bandPass)`); each warning starts with the field path and `": "` (the rest is display text), as is `reason`. Details: [BEHAVIOUR.md 9](BEHAVIOUR.md#9-sonar-import). 404 if Sonar is not installed, 409 if the database cannot be read.

### Settings

`GET /settings` returns `{ path, document }`. Treat `document` as an opaque backup. Its shape is **not** part of the API contract (it is the `settings.json` file format, which implementations share: [BEHAVIOUR.md 10](BEHAVIOUR.md#10-settings-file), [`spec/settings.v4.schema.json`](../spec/settings.v4.schema.json)). To restore it, `PUT` it back unchanged as `{ "document": ... }`. The server fills in missing values and clamps values that are out of range. A missing or `null` `document` is 400 `validation_failed`; a `document` that is not a JSON object, or that the server cannot read (a value of the wrong type), is 400 `bad_request`.

### Windows device names

A channel's display name lives in the mixer only. To show it in Windows Sound settings, Discord and OBS too, the mixer can rename the cable's two Windows endpoints (playback and recording). The privileged write is done by the optional **helper service** (installed in two steps: `scripts/publish-helper.ps1` unelevated, then `scripts/install-helper.ps1` elevated; it runs as SYSTEM and serves only the account that installed it, see the README). Check `capabilities.deviceRename` (or `deviceNames.helperAvailable`): it is `true` only while the helper answers. When it is `false`, `GET /api/v1/version` carries the reason in `deviceRenameError` (the same text as `deviceNames.helperError`: not installed, not reachable, not trusted, or the helper refused this Windows account); show it next to the disabled rename controls. It is `null` while renaming is available.

```http
POST /api/v1/channels/chat/rename-device
{ "name": "Discord" }
```

```json
{
  "line": 2, "target": "chat", "name": "Discord",
  "endpoints": [
    { "id": "{0.0.0.00000000}.{245f...}", "direction": "render", "previousName": "Line 2", "name": "Discord" },
    { "id": "{0.0.1.00000000}.{c521...}", "direction": "capture", "previousName": "Line 2", "name": "Discord" }
  ],
  "deviceNames": { "helperAvailable": true, "helperVersion": "0.1.0", "method": "propertyStore", "helperError": null,
                   "reapplyOnStart": true, "nameMaxLength": 32, "lines": [ ... ] }
}
```

- Windows then shows the cable as `Discord (Virtual Audio Cable)`: the device description plus the driver's interface name.
- Omit `name` to use the channel's display name. `{ "restore": true }` puts back the driver's name (`Line 2`). Restoring a line that was never renamed changes nothing.
- Checks run in this order: an unknown channel id is 404; then the request body is validated (400, below), with or without the helper; only then is the helper asked (503 `helper_unavailable` when it is missing).
- Names: 1 to `deviceNames.nameMaxLength` (32) characters after trimming; letters, digits, single spaces and `-_.,'&+!()[]#@~`. Control, format (bidi, zero-width) and path characters are rejected (400 `validation_failed`). Driver labels such as `Line 3` are reserved.
- The streaming mix's cable (line 6) is renamed with `POST /master/streaming/rename-device`.
- The mixer stores the names (`windowsDeviceNames` in the settings). At start, when `reapplyOnStart` is true and the helper is available, it renames lines again whose Windows name differs, for example after a VAC update reset them.
- The mixer keeps mapping a renamed cable: it reads the line number from the endpoint's wave-filter device path when the description no longer says `Line N`.

`DeviceNames.lines[]`: `{ line, target, playbackName, recordingName, appliedName, upToDate }`. `target` is a channel id or `streaming`. `upToDate` is false when Windows shows something other than `appliedName`.

Errors:
- 503 `helper_unavailable`: the helper is not installed or not running. `detail` says how to install it.
- 429 `rate_limited`: the helper allows 24 endpoint changes per minute (a full rename of all six lines is 12).
- 409 `conflict`: the helper refused the target (not a VAC line endpoint, or gone), or the channel has no cable.
- 502 `helper_failed`: Windows refused the write.

### Health and engine

`Health.status` and `EngineStatus.status` have these values:
- `ok`: every wanted stream is running and every cable is mapped.
- `degraded`: audio flows, but there is a problem (see `problems`).
- `down`: no output stream is running.

`GET /health` always returns HTTP 200 with a body, also when the status is `down`. A UI needs that body to show what is wrong, and a load balancer style check that wants a failing code can test `status` itself. It needs no token. Only an unreachable server gives a non-200 result.

`EngineStream.driftPpm` is the clock-drift correction of a render stream, in parts per million. `fillMs` is the lowest smoothed buffer fill among the sources the stream plays (the target is 25 ms on the Rust monitor, 30 ms on virtual-cable outputs and 20 ms on .NET; a value near 0 means underruns are close) and `driftSettled` says whether every playing source's drift controller has locked (see BEHAVIOUR.md 4.1). All three are `null` for capture streams; `fillMs` and `driftSettled` are also `null` while no source plays or when the engine does not track them.

`targetMs` is the stream's current buffer target: the Rust engine raises a source's target by 5 ms after each underrun (up to 60 ms) and lowers it by 1 ms per 2 clean minutes, so a value above the default means that output has been glitching (BEHAVIOUR.md 4.2). `deviceGlitches` counts what Windows reported at the device since the stream opened: capture packets marked as lost data (the problem is upstream of the mixer: the driver or the app feeding the cable), or render wake-ups that found the output buffer empty. `EngineStatus.recentGlitches` lists the last 32 glitches, oldest first, as `{ at, stream, kind, channel, count }` (`kind`: `underrun`, `drop`, `captureDiscontinuity`, `deviceStarved`; `channel` is the source for underruns and drops), so a UI can show which stream glitched and when. All three are `null` when the engine does not track them (the .NET engine).

## Effect chains

Capability flag: `effectChains` (the Rust implementation, `legato`; the .NET implementation reports `false` and has none of
this). Every channel (game, chat, media, aux, mic) has a chain: an ordered list of stages that runs on the captured audio
**before** the monitoring/streaming split, so both mixes (and, for the mic, the Mic cable and the sidetone) hear it. You decide
the order, add and remove stages, duplicate them, and switch each one or the whole chain on and off. Formulas:
[BEHAVIOUR.md 17](BEHAVIOUR.md#17-effect-chains).

### The catalog

`GET /effects` returns the effect catalog, exactly [`spec/effects.catalog.json`](../spec/effects.catalog.json) `effects`:

```json
[ { "type": "gate", "name": "Noise gate", "category": "dynamics", "description": "...", "hint": "...", "allowedOn": ["mic", "app"], "singleton": false, "latencyMs": 0,
    "params": [ { "key": "thresholdDb", "label": "Threshold", "type": "number", "unit": "dB", "min": -90, "max": 0, "default": -50, "step": 0.5, "scale": "db", "options": null }, "..." ] } ]
```

| type | name | allowedOn | singleton | params (key: range, default) |
|---|---|---|---|---|
| `gain` | Gain | mic, app | | `gainDb` -24..24 dB, 0 |
| `highPass` | High-pass | mic, app | | `frequencyHz` 20..2000, 80; `slope` 12 or 24 dB/oct, 12 |
| `lowPass` | Low-pass | mic, app | | `frequencyHz` 200..20000, 12000; `slope` 12 or 24 dB/oct, 12 |
| `denoiser` | AI noise suppression | mic, app | **yes** | `strength` 0..100 %, 100 (adds 20 ms at 48 kHz). Hint: best on voice; on Chat it cleans up other people's noisy mics, on music it can smear. The mic is denoised as a mono downmix; app channels left and right separately (twice the CPU, about 1 to 2 % of one core per channel) |
| `gate` | Noise gate | mic, app | | `thresholdDb` -90..0, -50; `hysteresisDb` 0..20, 6; `attackMs` 0.1..100, 1; `holdMs` 0..2000, 100; `releaseMs` 1..2000, 150; `rangeDb` -90..0, -60 |
| `expander` | Expander | mic, app | | `thresholdDb` -90..0, -45; `ratio` 1..10, 2; `attackMs` 0.1..100, 2; `releaseMs` 1..2000, 100; `rangeDb` -90..0, -30 |
| `eq` | EQ | mic, app | | `preamp`, `bassBoost`, `trebleBoost`, `voiceClarity` -12..12 dB, 0; `bands` (10 bands, as the [EQ](#eq)); `presetId` |
| `compressor` | Compressor | mic, app | | `mode` simple or manual, simple; `amount` 0..100, 50; `thresholdDb` -60..0, -18; `ratio` 1..20, 3; `attackMs` 0.1..200, 5; `releaseMs` 10..2000, 120; `kneeDb` 0..24, 6; `makeupDb` 0..24, 0 |
| `limiter` | Limiter | mic, app | | `ceilingDb` -20..0, -1; `releaseMs` 1..1000, 50 |
| `deEsser` | De-esser | mic, app | | `frequencyHz` 4000..10000, 6000; `thresholdDb` -60..0, -30; `rangeDb` 0..24, 6 |
| `saturation` | Saturation | mic, app | | `driveDb` 0..36, 6; `toneDb` -12..12, 0; `mix` 0..100 %, 100 |

- `allowedOn`: `mic` is the mic chain, `app` the game, chat, media and aux chains (in catalog v1 every type is allowed on
  both). `singleton`: at most one stage of the type per chain. `latencyMs`: the nominal delay at 48 kHz (only the denoiser has
  any). `hint`: short usage advice to show next to the effect, or `null`.
- Every dynamics stage (gate, expander, compressor, limiter, de-esser) detects on both channels together (the frame's larger
  sample) and applies one gain to both, so stereo app channels keep their image.
- `params[].type`: `number` (a JSON number in `min..max`; `step` is a suggestion for controls, any value in range is accepted;
  `scale` says how a knob should map its travel: `linear`, `log` for frequencies and times, `db` for levels), `enum` (a string
  from `options`), `eqBands` (the EQ's ten bands, below) and `preset` (an EQ preset id or `null`). `min`, `max` and `step` are
  `null` for the non-number types and `options` is `null` except for `enum`.
- New types and new params may appear within v1. A UI should render params generically from the catalog.

### Reading a chain

`GET /channels/{channelId}/chain` (also `state.chains`, game..mic, and the `chain.updated` event):

```json
{ "channelId": "mic", "enabled": true, "latencyMs": 20, "maxStages": 16,
  "stages": [
    { "id": "mic-gain", "type": "gain", "enabled": true, "params": { "gainDb": 0 }, "latencyMs": 0 },
    { "id": "mic-denoiser", "type": "denoiser", "enabled": true, "params": { "strength": 100 }, "latencyMs": 20 },
    { "id": "mic-gate-3fa2c1", "type": "gate", "enabled": true, "params": { "thresholdDb": -45, "hysteresisDb": 6, "attackMs": 1, "holdMs": 100, "releaseMs": 150, "rangeDb": -60 }, "latencyMs": 0 },
    { "id": "mic-eq", "type": "eq", "enabled": true, "params": { "preamp": 0, "bassBoost": 0, "trebleBoost": 0, "voiceClarity": 0, "bands": [ { "enabled": true, "type": "peaking", "frequency": 31, "gain": 0, "q": 1.41 }, "...9 more" ], "presetId": "mic-flat" }, "latencyMs": 0 },
    { "id": "mic-compressor", "type": "compressor", "enabled": true, "params": { "mode": "simple", "amount": 50, "thresholdDb": -18, "ratio": 3, "attackMs": 5, "releaseMs": 120, "kneeDb": 6, "makeupDb": 0 }, "latencyMs": 0 }
  ] }
```

- `params` always holds every param of the type, by key.
- Stage ids are stable strings, unique within the chain (the default stages are `<channel>-<type>` such as `mic-gate` and
  `game-eq`; new stages get `<channel>-<type>-<6 hex>`). Treat them as opaque.
- `enabled` is the chain switch: `false` passes the channel through bit-exact (stage settings are kept). For the mic it is the
  same switch as `micProcessing.enabled`. A stage's `enabled` switches that stage. Both crossfade over 10 ms.
- `stages[].latencyMs` is the delay the stage adds when it runs at the source's current sample rate (the denoiser: 20 ms at
  48 kHz, more at other rates, see [Mic processing](#mic-processing)); `latencyMs` of the chain is the total of the stages that
  run right now (chain on, stage on, source running). Both have 2 decimals.
- Default chains (a new settings file, and what older settings files migrate to, [BEHAVIOUR.md 17.4](BEHAVIOUR.md#174-default-chains-and-migration)):
  mic = gain, highPass, denoiser, gate, eq (`mic-flat`), compressor, limiter, chain **off**; game, chat, media and aux = eq
  (`flat`), limiter (ceiling 0 dB, release 80 ms, the former EQ safety limiter), chain on.

### Changing the structure: PUT

`PUT /channels/{channelId}/chain` replaces the stage list in one atomic step. Reorder, add, remove and duplicate are all the
same request: send the list you want.

```http
PUT /api/v1/channels/mic/chain
{ "enabled": true, "stages": [
    { "id": "mic-gain", "type": "gain", "enabled": true },
    { "id": "mic-denoiser", "type": "denoiser", "enabled": true },
    { "id": "mic-gate", "type": "gate", "enabled": true, "params": { "thresholdDb": -45 } },
    { "type": "deEsser", "enabled": true },
    { "id": "mic-eq", "type": "eq", "enabled": true },
    { "type": "eq", "enabled": true, "params": { "presetId": "mic-broadcast" } },
    { "id": "mic-limiter", "type": "limiter", "enabled": true } ] }
```

- A stage with the `id` of an existing stage of this chain **keeps its state** (all its params); `params` you send are merged
  onto them. A stage without `id` (or `id: null`) is new: it gets a server id and its params are the catalog defaults merged
  with the `params` you send. Duplicating = sending a copy of a stage's `type` and `params` without the `id`.
- Existing stages you leave out are removed. `enabled` (the chain switch) is optional; omitted or `null` keeps it.
- Every request is checked as a whole before anything changes: 400 `validation_failed` (field paths such as `stages[3].type`,
  `stages[2].params.thresholdDb`, `stages`) for an unknown type, an unknown param key, a param of the wrong type or out of
  range, an `id` that is not a stage of this chain or appears twice, a different `type` for an existing id, a missing `type`
  or `enabled`, more than `maxStages` (16) stages; then 409 `stage_not_allowed` for a type not allowed on this channel
  (the catalog's `allowedOn`; every type of catalog v1 is allowed everywhere) or a second stage of a singleton type (`denoiser`); then 409 `conflict` for an eq `presetId` of the other
  category (an unknown preset id is 404). A body that is not the documented shape (not an object, `stages` not an array, an
  unknown property of the body or of a stage) is 400 `bad_request`.
- Returns the new `Chain` and emits `chain.updated` (plus `eq.updated` and/or `mic.processing.updated` when the legacy views
  below change).
- The engine builds the new chain off the audio thread, runs it next to the old one until it is warmed up (the denoiser's
  latency plus 5 ms) and then crossfades from the old to the new chain over 15 ms. Nothing allocates on the audio thread and
  the switch does not click.

### Changing one stage: PATCH

```http
PATCH /api/v1/channels/mic/chain/stages/mic-gate
{ "params": { "thresholdDb": -42, "holdMs": 250 } }
```

- `{ "enabled"?: bool, "params"?: {...} }`, at least one of them (an empty body is 400 `validation_failed`, field `enabled`).
  `params` is partial: what you leave out keeps its value. Validation as for PUT (field paths `params.<key>`).
- Returns the whole `Chain` (as PUT does) and emits `chain.updated`. Parameter changes are smoothed or crossfaded in the
  engine (no rebuild, no click).
- 404 `not_found` for an unknown channel or stage id.

### EQ stage params

- `bands` reads as the ten `EqBand` objects of the [EQ](#eq) (`{ enabled, type, frequency, gain, q }`). A write may send
  either that shape (an array of up to ten band objects, matched by position) or entries with an `index` (0..9) and only the
  fields to change, like `PATCH /channels/{id}/eq`; band fields left out keep their values.
- `presetId` is the preset the stage was last set from (or `null`). Writing a preset id copies that preset's values into the
  stage and links it (409 `conflict` for a preset of the other category: mic stages take mic presets, app channels channel
  presets; 404 for an unknown id); other params in the same request apply on top. Writing `null` unlinks. The `limiter` of a
  preset is not part of an eq stage (the limiter is its own stage); see the legacy mapping below.

### Legacy endpoints on chains

`/channels/mic/processing` (and `.../reset`) and `/channels/{id}/eq`, `.../eq/preset`, `.../eq/response` keep working, so a UI
that predates chains still runs. They read from and write to the **first stage of the matching type**:

| Legacy | Stage |
|---|---|
| `micProcessing.enabled` | the mic chain's `enabled` |
| `micProcessing.inputGain` (`gainDb`) | first `gain` stage |
| `micProcessing.highPass` (`frequencyHz`) | first `highPass` stage (its `slope` is kept) |
| `micProcessing.noiseSuppression` (`strength`) | the `denoiser` stage |
| `micProcessing.gate` | first `gate` stage |
| `micProcessing.compressor` | first `compressor` stage |
| `micProcessing.limiter` | first `limiter` stage of the mic chain |
| `ChannelEq.eq` of any channel (`/channels/{id}/eq`), `presetId`, `modified` | first `eq` stage of that channel (`eq.enabled` = the stage switch) |
| `ChannelEq.eq.limiter` of game..aux | the first `limiter` stage of that channel is present and on (always `false` for the mic) |

- **Reads never fail.** When the stage does not exist, the legacy view shows that stage with its defaults and `enabled: false`
  (an EQ: flat values, `enabled: false`, `presetId: null`). `micProcessing.order` lists the legacy stages in the order their
  first stages appear in the mic chain, followed by the missing ones. `micProcessing.latencyMs` is the mic chain's
  `latencyMs`.
- **Writes need the stage.** A legacy write that changes a value of a stage the chain does not have is 409 `stage_missing`:
  `PATCH /channels/mic/processing` with, say, `gate` when the mic chain has no gate; `PATCH` or `PUT .../eq/preset` on a channel
  without an eq stage; `"limiter": true` on a channel without a limiter stage (`false` then changes nothing). Validation (400)
  comes first. `POST /presets` with `fromChannel` copies the first eq stage (409 `stage_missing` without one).
- Applying a preset through `PUT /channels/{id}/eq/preset` sets the eq stage's values, links it, sets its switch to the
  preset's `enabled`, and (game..aux) switches the first limiter stage to the preset's `limiter` when there is one.
- `POST /channels/mic/processing/reset` puts the **whole mic chain** back to the default stage list and values (the chain switch
  is kept): stages you added are removed. It emits `chain.updated`, `mic.processing.updated` and, when the mic EQ changed,
  `eq.updated`.
- Legacy writes validate with the legacy ranges (`limits.micProcessing`, `limits.eq`); values set through the chain API may lie
  outside them (for example a 1 kHz high-pass) and the legacy views report them as they are.
- A change through either API emits the matching events of both: `chain.updated` and the affected `eq.updated` /
  `mic.processing.updated`.

### Meters

The `meters` event carries `stages`: per channel id (game..mic), per stage id, the live values of every stage of every chain:

```json
"stages": { "mic": { "mic-gate": { "in": 0.41, "out": 0.41, "active": true, "gainReductionDb": 0, "gateOpen": true },
                     "mic-denoiser": { "in": 0.41, "out": 0.38, "active": true, "voiceProbability": 0.93 } },
            "game": { "game-eq": { "in": 0.9, "out": 0.9, "active": true }, "game-limiter": { "in": 0.9, "out": 0.9, "active": true, "gainReductionDb": 0 } } }
```

- `in`, `out`: the peak level entering and leaving the stage in the period, on the meter scale (0..1, 3 decimals). `active`:
  the stage processed audio in the period (chain and stage on, audio flowing).
- `gainReductionDb` (gate, expander, compressor, limiter, deEsser): the largest gain reduction in the period, 1 decimal.
  `gateOpen` (gate, expander): the gate state, `true` while the stage is off. `voiceProbability` (denoiser): 0..1, `null` when it
  did not run.
- Every stage of every chain is listed in every frame (zeros and `active: false` when nothing flows, as with `--fixture-devices`).
  Right after a structure change a frame or two may still show zeros for the new stages.
- The `micProcessing` meters keep their meaning: `input` = after the first gain stage (the chain input if there is none),
  `output` = end of the mic chain, gate, compressor and limiter values from the first stage of each type, `voiceProbability`
  from the denoiser.

### Settings

Chains are saved in the settings document (version 5, `chains`; [BEHAVIOUR.md 10](BEHAVIOUR.md#10-settings-file)). Files of
version 4 or older migrate to the equivalent default chains (their EQ and mic processing values move into the stages), with
the one-time backup `settings.json.bak-v<old>`.

## Events (WebSocket)

Connect to `ws://127.0.0.1:<port>/api/v1/events` with the API token (see [Authentication](#authentication)): subprotocols `audiomixer.bearer, <token>` in a browser, or the `Authorization` header elsewhere. Add `?meters=false` if you do not want meter frames. The server sends text frames, each one a single JSON object:

```json
{ "type": "channel.updated", "version": 42, "data": { ...Channel... } }
```

| type | data | version |
|---|---|---|
| `snapshot` | `State` | the current version. Always the first frame. |
| `channel.updated` | `Channel` | +1. Replace the channel with the same `id`. |
| `master.updated` | `Master` | +1 |
| `chatmix.updated` | `ChatMix` (includes `left` and `right`) | +1 |
| `devices.changed` | `Devices` | +1 |
| `sessions.changed` | `AppSession[]` | +1 |
| `engine.status` | `EngineStatus` | +1. Sent at most about once per second. |
| `eq.updated` | `ChannelEq` | +1. Replace the `eq` entry with the same `channel` (also `mic`). |
| `presets.changed` | `Preset[]` | +1. Replace `presets` (both categories). |
| `mic.processing.updated` | `MicProcessing` | +1. Replace `micProcessing`. Also sent when the denoiser's `active`/`status` changes (for example, the mic stopped). |
| `devices.renamed` | `DeviceNames` | +1. Windows cable names or the rename helper status changed. A rename also sends `channel.updated` / `master.updated` with the new `virtualDevice` names. |
| `chain.updated` | `{ channelId, chain: Chain }` | +1. Capability `effectChains`. Replace the `chains` entry with the same `channelId`. |
| `meters` | `Meters` | the current version, unchanged. Not part of the state. |

Rules:

1. The first frame is always `snapshot`. The snapshot and the events after it never have a gap between them.
2. Each delta replaces one whole section. The server never sends a field-level patch. One change can cause several deltas. For example, moving ChatMix sends `channel.updated` for Game and/or Chat, then `chatmix.updated`, and each delta adds 1 to the version.
3. If a delta's `version` is not your last version + 1, you missed something. Reconnect, which gives you a new snapshot, or call `GET /state`.
4. Meter values are 0..1 on a dB scale from `limits.meterFloorDb` (-60 dBFS) to 0 dBFS. The server sends `limits.meterRateHz` (25) frames per second while you are subscribed, also during silence (all levels 0), so bars can decay to zero and a missing frame means the connection or the server is stuck. Channel meters show the pre-fader input level (`mic` is the raw mic, before processing). `monitoring`, `streaming` and `micOut` show the post-fader output level. `sends.<channel>.monitoring` and `.streaming` are what each channel puts into each mix, after its EQ and its own faders (before the master): draw a channel strip's meter from `sends.<channel>.monitoring`, so it follows the fader. `clip.<channel>` is true when the channel reached 0 dBFS before its faders in that period (input or EQ); hold it lit for a moment. Both are null when the server does not measure them: fall back to the input level. `micProcessing` holds the mic chain meters:
   - `active`: the chain processed audio in this period.
   - `input`, `output`: levels after the input gain and at the end of the chain (0..1, same scale).
   - `gateOpen`: the gate state (true when the gate or the chain is off).
   - `gateReductionDb`, `compressorReductionDb`, `limiterReductionDb`: the largest gain reduction in the period, in dB (0 = none).
   - `voiceProbability`: RNNoise's voice-activity estimate 0..1, or `null` when the denoiser did not run.

   With `effectChains`, `stages` holds the meters of every chain stage (see [Effect chains: meters](#meters)).
5. The server ignores messages that the client sends.
6. Close codes:
   - `1013` (try again later): your client read events too slowly. Reconnect.
   - `1001`: the server is stopping.

Example meter frame:

```json
{ "type": "meters", "version": 42, "data": { "game": 0.71, "chat": 0, "media": 0.402, "aux": 0, "mic": 0.233, "micOut": 0.31, "monitoring": 0.69, "streaming": 0.66,
  "micProcessing": { "active": true, "input": 0.233, "output": 0.31, "gateOpen": true, "gateReductionDb": 0, "compressorReductionDb": 4.2, "limiterReductionDb": 0, "voiceProbability": 0.94 } } }
```

## Data types

The OpenAPI document is the source of truth for each property. In short:

- `State`: `{ version, channels: Channel[5], master: Master, chatMix: ChatMix, devices: Devices, sessions: AppSession[], engine: EngineStatus, eq: ChannelEq[5] (game, chat, media, aux, mic), presets: Preset[], micProcessing: MicProcessing, deviceNames: DeviceNames, chains?: Chain[5] }` (`chains` only with `effectChains`)
- `Effect`: `{ type, name, category, description, allowedOn: ("mic"|"app")[], singleton, latencyMs, params: EffectParam[] }`; `EffectParam`: `{ key, label, type: number|enum|eqBands|preset, unit, min, max, default, step, scale: linear|log|db, options }`
- `Chain`: `{ channelId, enabled, stages: ChainStage[], latencyMs, maxStages }`; `ChainStage`: `{ id, type, enabled, params, latencyMs }`
- `ChannelEq`: `{ channel, presetId, presetName, modified, eq: EqParameters }`
- `EqParameters`: `{ enabled, preamp, bassBoost, trebleBoost, voiceClarity, limiter, bands: EqBand[10] }`
- `EqBand`: `{ enabled, type, frequency, gain, q }`
- `Preset`: `{ id, name, builtIn, origin: builtIn|user|sonar, channel, eq: EqParameters, category: channel|mic }`
- `MicProcessing`: `{ enabled, order, latencyMs, inputGain, highPass, noiseSuppression, gate, compressor, limiter }` (see [Mic processing](#mic-processing))
- `DeviceNames`: `{ helperAvailable, helperVersion, method, helperError, reapplyOnStart, nameMaxLength, lines: DeviceNameLine[] }`
- `Channel`: `{ id, name, defaultName, kind: playback|microphone, routable, main: Fader|null, monitoring: Fader, streaming: Fader, effective: { monitoringDb, streamingDb }, virtualDevice }`
- `Fader`: `{ volume, muted, gainDb }`
- `Master`: `{ monitoring: MasterMix, streaming: MasterMix }`
- `MasterMix`: `{ id, name, defaultName, renameable, fader, outputDevice: Device|null, virtualDevice: VirtualDevice|null }`
- `ChatMix`: `{ balance, left, right, leftLevel, rightLevel, gameLevel, chatLevel }`
- `Devices`: `{ outputs: Device[], inputs: Device[], selectedOutputId, selectedInputId }`
- `Device`: `{ id, name, isWindowsDefault, selected }`
- `AppSession`: `{ pid, processName, displayName, active, route, channel, pinnedDevice, playingOn: { name, channel }[] }`
- `EngineStatus`: `{ backend, status, problems: string[], streams: EngineStream[] }`
- `VersionInfo`: `{ api, app, capabilities, limits }`

## Errors

Every error has the content type `application/problem+json` ([RFC 7807](https://www.rfc-editor.org/rfc/rfc7807)):

```json
{
  "type": "about:blank", "title": "Validation failed", "status": 400,
  "detail": "One or more fields are invalid.", "instance": "/api/v1/channels/game",
  "code": "validation_failed",
  "errors": { "monitoring.volume": ["Must be between 0 and 100."] }
}
```

Use `code` in your code. It is stable. Do not depend on `title` or `detail`, which can change. This table is every code the server sends (the `code` enum of the `ProblemDetails` schema); a new code is a contract change.

The two 400 codes follow one rule ([BEHAVIOUR.md 13](BEHAVIOUR.md#13-request-bodies-and-problem-codes)): `bad_request` when the request cannot be read as the documented shape, `validation_failed` when it can but a value is not allowed.

| code | status | when |
|---|---|---|
| `validation_failed` | 400 | The shape is right, but a value is not allowed: out of range, a required field missing or `null`, an empty name, a known enum value that is not allowed there (`mic` as a ChatMix side or route), a disallowed combination, or a name that breaks the name rules (also a name derived from the display name). Always has `errors`, mapping each field path to its messages. |
| `bad_request` | 400 | The request cannot be read: an empty or `null` body where one is required, malformed JSON, a non-object body, a wrong JSON type (including a number sent as a string), an unknown, wrong-case or repeated property, an unknown or wrong-case enum value in the body or the query (`?channel=stream`), a malformed path or query value (`/sessions/abc`, `?points=abc`), or `/events` without a WebSocket upgrade. No `errors`. |
| `unauthorized` | 401 | The API token is missing or wrong. See [Authentication](#authentication). |
| `forbidden` | 403 | The Host or Origin check failed. |
| `not_found` | 404 | Unknown channel, session, device or route. |
| `method_not_allowed` | 405 | The HTTP method is not supported on that path. |
| `conflict` | 409 | The request is valid, but the current state does not allow it (for example, the cable is not mapped). |
| `stage_not_allowed` | 409 | Effect chains: a stage type the catalog does not allow on that channel (`allowedOn`), or a second stage of a singleton type (a second `denoiser`). |
| `stage_missing` | 409 | Effect chains: a legacy EQ or mic processing write needs a stage the channel's chain no longer has (for example `PATCH /channels/game/eq` after the eq stage was removed). |
| `unsupported_media_type` | 415 | The body is not JSON. |
| `rate_limited` | 429 | Too many device renames; wait a minute. |
| `helper_failed` | 502 | The rename helper could not apply the change. |
| `unavailable` | 503 | A Windows API failed (routing). |
| `helper_unavailable` | 503 | The device-rename helper service is not installed or not running. |
| `internal_error` | 500 | A bug. |

The server never sends 400 for an unknown id in the path (404 `not_found`) or for a valid request the current state does not allow (409 `conflict`).

## Building a frontend

0. Get the API token. The app's own page receives it in `<meta name="audiomixer-token">`; any other client is given it with `--token`. Send it with every call, see [Authentication](#authentication).
1. Call `GET /api/v1/version`. Read `capabilities` to decide which features to show. Read `limits` for slider ranges, the name length and the id lists. Do not hardcode them.
2. Open the WebSocket `/api/v1/events`. Store `snapshot.data` as your state. Apply each delta by replacing its section, and check the version each time. Render from the state.
3. For commands, call the REST endpoints. You can update the UI immediately (optimistic update). The matching event arrives quickly and is the final value. A response also returns the updated resource.
4. Slider drags: send at most one request at a time for each control, and when it finishes, send the latest value.
5. Show errors from the problem's `detail`. For `validation_failed`, also show `errors`.
6. When the socket closes, reconnect with a delay. The new snapshot replaces your state.

With the TypeScript client (`clients/ts`):

```ts
import { createMixerApi, MixerEvents } from "@audiomixer/client";

const api = createMixerApi();                  // page origin and the token from the page's meta tag by default
// outside the app's page: createMixerApi({ baseUrl: "http://127.0.0.1:47800", token })
const { data: info } = await api.GET("/api/v1/version");

const events = new MixerEvents().start();      // snapshot + deltas + gap detection + reconnect (sends the token as subprotocols)
events.onState((state) => render(state));
events.on("meters", (e) => drawMeters(e.data));

await api.PATCH("/api/v1/channels/{channelId}", {
  params: { path: { channelId: "game" } },
  body: { monitoring: { volume: 60 } },
});
```

Plain JavaScript works too. The app's own UI (`ui/`, see the README) is a complete example: `ui/src/lib/store.ts` keeps the state from the event stream, `ui/src/lib/sync.ts` applies the version rules, and `ui/src/lib/commands.ts` holds every command it sends.

For UI development next to a running mixer, start a second instance with `--no-audio --port 47801 --settings <scratch.json>`. It reads the real devices and sessions but opens no audio streams. It also does not write to your real settings. Pass `--token <value>` to know its token.

`--no-audio` implies `--fake-routing` (which can also be passed on its own): app routing is simulated. `PUT`/`DELETE /sessions/{pid}/route` and `POST /sessions/reset-routes` work and the sessions report the route (`route`, `channel`) as usual, but routes live in memory for that launch only. Windows per-app device preferences are never read or written, so every app starts unrouted and real apps keep playing where they were. `GET /version` returns `routingSimulated: true` in this mode (the app's UI shows a "Routing simulated" note); it is `false` when routes really change Windows.

`--no-audio` and `--fake-routing` (and `--fixture-devices`) also imply `--no-rename-helper`, so a dev instance never contacts the rename helper service and cannot rename real Windows devices. `GET /version` then returns `capabilities.deviceRename: false` and `deviceRenameError` such as "disabled for dev instance (--no-audio); pass --allow-rename-helper to use the real helper". `--allow-rename-helper` opts back in for deliberately testing the real helper.

## Extension points

These features do not exist yet. Their capability flags are `false`, and they have no endpoints. When a feature is added, its flag becomes `true` and its resources are added, without changing existing shapes (`eq`, `presets`, `micProcessing`, `micEq`, `deviceRename` and `effectChains` were added this way, see [EQ](#eq), [Presets](#presets), [Mic processing](#mic-processing) and [Windows device names](#windows-device-names)):

| capability | planned shape |
|---|---|
| `appIcons` | `AppSession.iconUrl`. |

`deviceRename` exists (see [Windows device names](#windows-device-names)) but is `true` only while the optional helper service answers; `deviceRenameError` on `/version` says why it is `false`.

## Changing the contract

1. Change the types in `src/AudioMixer.App/Api/Contracts.cs` and the routes in `Api/ApiEndpoints.cs`. Event types live in `Api/ApiEvents.cs`. Contract parts that only the Rust implementation serves (effect chains; the .NET app is frozen) live in [`api/openapi.overlay.json`](../api/openapi.overlay.json): the committed `api/openapi.json` is the .NET-generated document merged with it (objects merge recursively, arrays append what they lack), and `api/events.schema.json` is built from the merged document. Rust-only operations carry `x-capability`, and the conformance suite skips them (and their coverage) for an implementation whose capability is `false`.
2. Run `powershell -ExecutionPolicy Bypass -File scripts\regen-api.ps1`. It regenerates `api/openapi.json`, `api/events.schema.json` and `clients/ts/src/schema.d.ts`, then type-checks the TypeScript client.
3. Update this document and add contract tests (`tests/AudioMixer.Tests/Api`) and black-box conformance tests (`conformance/`, see its README; a full run fails while an operation has no test). Commit the regenerated files together with the code.
