# audiomixer API v1

This is the contract between the audiomixer backend and any frontend. A frontend renders the state that the server sends and sends commands. It does no audio math: dB values, meter levels, ChatMix levels, drift and health come from the server.

- Machine-readable spec: [`api/openapi.json`](../api/openapi.json) (OpenAPI 3.0). The server also serves it at `GET /api/v1/openapi.json`.
- WebSocket messages: [`api/events.schema.json`](../api/events.schema.json) (JSON Schema 2020-12). The server also serves it at `GET /api/v1/events.schema.json`.
- Typed TypeScript client: [`clients/ts`](../clients/ts).

Tests generate both spec files from the code and fail if the committed copies differ. See [Changing the contract](#changing-the-contract).

## Contents

- [Concepts](#concepts)
- [Conventions](#conventions)
- [Security](#security)
- [Authentication](#authentication)
- [Endpoints](#endpoints)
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
| **Mic processing** | A chain of effects on the mic, in a fixed order: input gain, high-pass, AI noise suppression, noise gate, compressor, limiter. It runs before the mic main fader, so the Mic cable, sidetone and the streaming mix all get the processed mic. There is a global on/off switch and one switch per stage. |
| **Main** | Only the mic has a main fader. It sets what the virtual mic sends to apps such as Discord. Muting it mutes the mic in every mix. |
| **Master** | One master fader for each mix. Only the streaming mix can be renamed. |
| **ChatMix** | A balance between two channels, the **pair** (`left` and `right`), in the **monitoring** mix only. The default pair is Game (left) and Chat (right). `balance` -1..+1: -1 = left channel 100%, right silent (exactly 0). 0 = both 100% (no attenuation). +1 = right 100%, left silent. Between the centre and an end, the side you move away from stays at 100% and the other side fades linearly in amplitude (`1 - |balance|`) to exactly 0. `leftLevel` and `rightLevel` are these amplitudes in percent. Channels outside the pair are not affected. |
| **Effective gain** | `channel.effective` is the total gain from a channel to each mix output. It includes mute, ChatMix, the mic main fader and the master fader. `null` means silent. |
| **Devices** | Real Windows devices: monitoring outputs and microphones. Virtual-cable endpoints are never listed, because using them would cause feedback loops. |
| **Sessions** | Apps that have audio sessions. You can route an app to a playback channel. Windows stores this setting for each app, and it stays after the mixer closes. |
| **Version** | A state version number. It only goes up. Each state delta event adds exactly 1. Use it to detect missed updates. |

## Conventions

- Base path: `/api/v1`. Breaking changes require `/api/v2`. Within v1, the server can add optional request fields, response fields, enum values, endpoints and event types. **Clients must ignore unknown response fields and unknown event types.**
- JSON in camelCase. Enums are lower-camelCase strings (`game`, `otherDevice`). The server never uses integers for enums. Every documented response property is always present. Optional values are `null`, not left out.
- **Unknown request properties are rejected** with 400. This catches typos such as `volum`.
- `GET` reads data. `PATCH` updates part of a resource: properties you leave out (or set to `null`) do not change, and all changes in one request apply together. `PUT` replaces one value or selection. `POST` runs an action. `DELETE` removes a route.
- Every successful mutation returns the updated resource with status **200**.
- Every `/api/v1` response has the header `X-State-Version` with the state version after the request.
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
- Other static files (`app.js`, `style.css`) never contain the token.

**What this does not do.** It does not protect against a hostile process running as the same Windows user: that process can fetch `/` and read the token, as it could read the app's memory. The token stops web pages and other cross-origin or blind local callers, and it makes the API unusable without a deliberate step.

**Tooling and dev.** A tool that is not served by the app needs the token. Start the app with `--token <value>` (or `AUDIOMIXER_TOKEN`) so that you know it. The value must be 16 to 200 characters from `A-Z a-z 0-9 - _`; anything else stops the app at start-up. The log shows only the first four characters and the length, never the full token. Without an override the log says the token is random for this launch.

```http
GET /api/v1/state
Authorization: Bearer <token>
```

## Endpoints

| Method | Path | Body | Returns | Errors |
|---|---|---|---|---|
| GET | `/version` | | `VersionInfo`. No token needed. | |
| GET | `/health` | | `Health` (always 200, even when the engine is down; read `status`). No token needed. | |
| GET | `/state` | | `State` (everything) | |
| GET | `/engine` | | `EngineStatus` | |
| GET | `/channels` | | `Channel[]` | |
| GET | `/channels/{channelId}` | | `Channel` | 404 |
| PATCH | `/channels/{channelId}` | `ChannelUpdate` | `Channel` | 400, 404 |
| GET | `/channels/mic/processing` | | `MicProcessing` | |
| PATCH | `/channels/mic/processing` | `MicProcessingUpdate` | `MicProcessing` | 400 |
| POST | `/channels/mic/processing/reset` | | `MicProcessing` (every stage back to defaults; the global switch is kept) | |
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
| DELETE | `/sessions/{pid}/route` | | `AppSession` | 404, 503 |
| POST | `/sessions/reset-routes` | | `AppSession[]` | 503 |
| GET | `/settings` | | `SettingsInfo` | |
| PUT | `/settings` | `{ "document": { ... } }` | `SettingsInfo` | 400 |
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

Capability flag: `micProcessing`. The mic is processed in this fixed order (`order` in the response):

1. `inputGain`: trim, `gainDb` -20..+20.
2. `highPass`: 12 dB/octave Butterworth high-pass, `frequencyHz` 20..300 (80 removes rumble and handling noise).
3. `noiseSuppression`: AI noise suppression with [RNNoise](https://gitlab.xiph.org/xiph/rnnoise). `strength` 0..100 blends the denoised and the original (time-aligned) signal. It works at 48 kHz only: if the mic runs at another rate, the stage passes audio through and `status` says why. While it is active it adds **20 ms** of latency (10 ms to collect a 480-sample frame, 10 ms model delay). The other stages add none.
4. `gate`: opens when the peak level rises above `thresholdDb`. It closes when the level falls below `thresholdDb - hysteresisDb` and `holdMs` has passed, so a level near the threshold does not make it chatter. `attackMs` is the opening time, `releaseMs` the closing fade, `rangeDb` the attenuation when closed (-90 = mute).
5. `compressor`: `mode: "simple"` uses one knob, `amount` 0..100 (light to heavy). `mode: "manual"` uses `thresholdDb`, `ratio`, `attackMs`, `releaseMs`, `kneeDb` and `makeupDb`. `effective` always shows the parameters in use. Manual values may be sent in simple mode; they are stored for later.
6. `limiter`: the output never exceeds `ceilingDb` (no look-ahead, so no latency). It keeps the mic from clipping into the Mic cable.

After the chain come the mic main fader (Mic cable), the sidetone fader (monitoring) and the mic streaming fader.

```http
PATCH /api/v1/channels/mic/processing
{ "enabled": true, "gate": { "thresholdDb": -45 }, "compressor": { "mode": "simple", "amount": 60 } }
```

returns the whole chain:

```json
{
  "enabled": true,
  "order": ["inputGain", "highPass", "noiseSuppression", "gate", "compressor", "limiter"],
  "latencyMs": 20,
  "inputGain": { "enabled": true, "gainDb": 0 },
  "highPass": { "enabled": true, "frequencyHz": 80 },
  "noiseSuppression": { "enabled": true, "strength": 100, "engine": "rnnoise", "available": true, "active": true, "status": null, "latencyMs": 20 },
  "gate": { "enabled": true, "thresholdDb": -45, "hysteresisDb": 6, "attackMs": 1, "holdMs": 100, "releaseMs": 150, "rangeDb": -60 },
  "compressor": { "enabled": true, "mode": "simple", "amount": 60, "thresholdDb": -18, "ratio": 3, "attackMs": 5, "releaseMs": 120, "kneeDb": 6, "makeupDb": 0,
                  "effective": { "thresholdDb": -25, "ratio": 4.2, "attackMs": 5, "releaseMs": 150, "kneeDb": 6, "makeupDb": 9.52 } },
  "limiter": { "enabled": true, "ceilingDb": -1, "releaseMs": 50 }
}
```

- `enabled` is the global switch. `false` bypasses the whole chain: the mic is bit-for-bit untouched. Stage settings are kept.
- Each stage has its own `enabled`. Switching a stage or the whole chain on or off crossfades over 10 ms, and parameter changes are smoothed, so changes never click.
- The ranges are in `limits.micProcessing` from `GET /version`. A value outside its range returns 400 `validation_failed` with the field path (for example `gate.thresholdDb`). An empty body returns 400 too.
- `noiseSuppression.available` is false if the RNNoise library could not be loaded. `active` is true only when the denoiser runs now (chain and stage on, library loaded, the mic running at 48 kHz). Otherwise `status` gives the reason as display text.
- `latencyMs` is the delay the chain adds right now.
- The settings are saved with the other settings (`mic.processing` in the settings document). Settings files from before this feature get the defaults with processing **off**, so the mic sounds the same until the user turns it on.
- Live values (input and output level, gate open or closed, gain reduction) are in the `meters` event, under `micProcessing`.

### Master

```http
PATCH /api/v1/master
{ "monitoring": { "volume": 80 }, "streaming": { "name": "OBS", "muted": false } }
```

Renaming `monitoring` returns 400.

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

### Settings

`GET /settings` returns `{ path, document }`. Treat `document` as an opaque backup. Its shape is **not** part of the contract. To restore it, `PUT` it back unchanged as `{ "document": ... }`. The server fills in missing values and clamps values that are out of range. A document it cannot parse returns 400.

### Health and engine

`Health.status` and `EngineStatus.status` have these values:
- `ok`: every wanted stream is running and every cable is mapped.
- `degraded`: audio flows, but there is a problem (see `problems`).
- `down`: no output stream is running.

`GET /health` always returns HTTP 200 with a body, also when the status is `down`. A UI needs that body to show what is wrong, and a load balancer style check that wants a failing code can test `status` itself. It needs no token. Only an unreachable server gives a non-200 result.

`EngineStream.driftPpm` is the clock-drift correction of a render stream, in parts per million.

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
| `mic.processing.updated` | `MicProcessing` | +1. Replace `micProcessing`. Also sent when the denoiser's `active`/`status` changes (for example, the mic stopped). |
| `meters` | `Meters` | the current version, unchanged. Not part of the state. |

Rules:

1. The first frame is always `snapshot`. The snapshot and the events after it never have a gap between them.
2. Each delta replaces one whole section. The server never sends a field-level patch. One change can cause several deltas. For example, moving ChatMix sends `channel.updated` for Game and/or Chat, then `chatmix.updated`, and each delta adds 1 to the version.
3. If a delta's `version` is not your last version + 1, you missed something. Reconnect, which gives you a new snapshot, or call `GET /state`.
4. Meter values are 0..1 on a dB scale from `limits.meterFloorDb` (-60 dBFS) to 0 dBFS. The server sends at most `limits.meterRateHz` (25) frames per second. It sends one all-zero frame when audio stops, then no frames until audio returns. Channel meters show the pre-fader input level (`mic` is the raw mic, before processing). `monitoring`, `streaming` and `micOut` show the post-fader output level. `micProcessing` holds the mic chain meters:
   - `active`: the chain processed audio in this period.
   - `input`, `output`: levels after the input gain and at the end of the chain (0..1, same scale).
   - `gateOpen`: the gate state (true when the gate or the chain is off).
   - `gateReductionDb`, `compressorReductionDb`, `limiterReductionDb`: the largest gain reduction in the period, in dB (0 = none).
   - `voiceProbability`: RNNoise's voice-activity estimate 0..1, or `null` when the denoiser did not run.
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

- `State`: `{ version, channels: Channel[5], master: Master, chatMix: ChatMix, devices: Devices, sessions: AppSession[], engine: EngineStatus, micProcessing: MicProcessing }`
- `MicProcessing`: `{ enabled, order, latencyMs, inputGain, highPass, noiseSuppression, gate, compressor, limiter }` (see [Mic processing](#mic-processing))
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

Use `code` in your code. It is stable. Do not depend on `title` or `detail`, which can change.

| code | status | when |
|---|---|---|
| `validation_failed` | 400 | A field is out of range or missing, or a combination is not allowed. `errors` maps each field path to its messages. |
| `bad_request` | 400 | Malformed JSON, a wrong type, an unknown property, an unknown enum value, or a malformed path value. |
| `unauthorized` | 401 | The API token is missing or wrong. See [Authentication](#authentication). |
| `forbidden` | 403 | The Host or Origin check failed. |
| `not_found` | 404 | Unknown channel, session, device or route. |
| `method_not_allowed` | 405 | The HTTP method is not supported on that path. |
| `conflict` | 409 | The request is valid, but the current state does not allow it (for example, the cable is not mapped). |
| `unsupported_media_type` | 415 | The body is not JSON. |
| `unavailable` | 503 | A Windows API failed (routing). |
| `internal_error` | 500 | A bug. |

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

Plain JavaScript works too. The test UI in `src/AudioMixer.App/wwwroot/app.js` is a complete example in about 300 lines.

For UI development next to a running mixer, start a second instance with `--no-audio --port 47801 --settings <scratch.json>`. It reads the real devices and sessions but opens no audio streams. It also does not write to your real settings. Pass `--token <value>` to know its token.

## Extension points

These features do not exist yet. Their capability flags are `false`, and they have no endpoints. When a feature is added, its flag becomes `true` and its resources are added, without changing existing shapes (`micProcessing` was added this way, see [Mic processing](#mic-processing)):

| capability | planned shape |
|---|---|
| `eq`, `presets` | `GET/PUT /api/v1/channels/{id}/eq`, `GET/POST /api/v1/presets`, `PUT /api/v1/channels/{id}/preset`, plus a `channel.eq.updated` event. |
| `deviceRename` | A separate, explicit service. The mixer itself never renames Windows devices. |
| `appIcons` | `AppSession.iconUrl`. |

## Changing the contract

1. Change the types in `src/AudioMixer.App/Api/Contracts.cs` and the routes in `Api/ApiEndpoints.cs`. Event types live in `Api/ApiEvents.cs`.
2. Run `powershell -ExecutionPolicy Bypass -File scripts\regen-api.ps1`. It regenerates `api/openapi.json`, `api/events.schema.json` and `clients/ts/src/schema.d.ts`, then type-checks the TypeScript client.
3. Update this document and add contract tests (`tests/AudioMixer.Tests/Api`). Commit the regenerated files together with the code.
