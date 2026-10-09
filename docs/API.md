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
| **Main** | Only the mic has a main fader. It sets what the virtual mic sends to apps such as Discord. Muting it mutes the mic in every mix. |
| **Master** | One master fader for each mix. Only the streaming mix can be renamed. |
| **ChatMix** | `balance` -1..+1 sets the Game/Chat balance in the **monitoring** mix only. Left is Game, right is Chat. -1 = Game 100%, Chat silent (exactly 0). 0 = both 100% (no attenuation). +1 = Chat 100%, Game silent. Between the centre and an end, the side you move away from stays at 100% and the other side fades linearly in amplitude (`1 - |balance|`) to exactly 0. `gameLevel` and `chatLevel` are these amplitudes in percent. |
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
- There is no authentication. Any local process can call the API.

## Endpoints

| Method | Path | Body | Returns | Errors |
|---|---|---|---|---|
| GET | `/version` | | `VersionInfo` | |
| GET | `/health` | | `Health` (always 200; read `status`) | |
| GET | `/state` | | `State` (everything) | |
| GET | `/engine` | | `EngineStatus` | |
| GET | `/channels` | | `Channel[]` | |
| GET | `/channels/{channelId}` | | `Channel` | 404 |
| PATCH | `/channels/{channelId}` | `ChannelUpdate` | `Channel` | 400, 404 |
| GET | `/master` | | `Master` | |
| PATCH | `/master` | `MasterUpdate` | `Master` | 400 |
| GET | `/chatmix` | | `ChatMix` | |
| PUT | `/chatmix` | `{ "balance": -1..1 }` | `ChatMix` | 400 |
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
| WS | `/events` | | event stream | 400 if not a WebSocket upgrade, 403 |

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
returns `{ "balance": 0.5, "gameLevel": 50, "chatLevel": 100 }`.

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

The server reads sessions again every 2 s and on every sessions request.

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

`EngineStream.driftPpm` is the clock-drift correction of a render stream, in parts per million.

## Events (WebSocket)

Connect to `ws://127.0.0.1:<port>/api/v1/events`. Add `?meters=false` if you do not want meter frames. The server sends text frames, each one a single JSON object:

```json
{ "type": "channel.updated", "version": 42, "data": { ...Channel... } }
```

| type | data | version |
|---|---|---|
| `snapshot` | `State` | the current version. Always the first frame. |
| `channel.updated` | `Channel` | +1. Replace the channel with the same `id`. |
| `master.updated` | `Master` | +1 |
| `chatmix.updated` | `ChatMix` | +1 |
| `devices.changed` | `Devices` | +1 |
| `sessions.changed` | `AppSession[]` | +1 |
| `engine.status` | `EngineStatus` | +1. Sent at most about once per second. |
| `meters` | `Meters` | the current version, unchanged. Not part of the state. |

Rules:

1. The first frame is always `snapshot`. The snapshot and the events after it never have a gap between them.
2. Each delta replaces one whole section. The server never sends a field-level patch. One change can cause several deltas. For example, moving ChatMix sends `channel.updated` for Game and/or Chat, then `chatmix.updated`, and each delta adds 1 to the version.
3. If a delta's `version` is not your last version + 1, you missed something. Reconnect, which gives you a new snapshot, or call `GET /state`.
4. Meter values are 0..1 on a dB scale from `limits.meterFloorDb` (-60 dBFS) to 0 dBFS. The server sends at most `limits.meterRateHz` (25) frames per second. It sends one all-zero frame when audio stops, then no frames until audio returns. Channel meters show the pre-fader input level. `monitoring`, `streaming` and `micOut` show the post-fader output level.
5. The server ignores messages that the client sends.
6. Close codes:
   - `1013` (try again later): your client read events too slowly. Reconnect.
   - `1001`: the server is stopping.

Example meter frame:

```json
{ "type": "meters", "version": 42, "data": { "game": 0.71, "chat": 0, "media": 0.402, "aux": 0, "mic": 0.233, "micOut": 0.233, "monitoring": 0.69, "streaming": 0.66 } }
```

## Data types

The OpenAPI document is the source of truth for each property. In short:

- `State`: `{ version, channels: Channel[5], master: Master, chatMix: ChatMix, devices: Devices, sessions: AppSession[], engine: EngineStatus }`
- `Channel`: `{ id, name, defaultName, kind: playback|microphone, routable, main: Fader|null, monitoring: Fader, streaming: Fader, effective: { monitoringDb, streamingDb }, virtualDevice }`
- `Fader`: `{ volume, muted, gainDb }`
- `Master`: `{ monitoring: MasterMix, streaming: MasterMix }`
- `MasterMix`: `{ id, name, defaultName, renameable, fader, outputDevice: Device|null, virtualDevice: VirtualDevice|null }`
- `ChatMix`: `{ balance, gameLevel, chatLevel }`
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
| `forbidden` | 403 | The Host or Origin check failed. |
| `not_found` | 404 | Unknown channel, session, device or route. |
| `method_not_allowed` | 405 | The HTTP method is not supported on that path. |
| `conflict` | 409 | The request is valid, but the current state does not allow it (for example, the cable is not mapped). |
| `unsupported_media_type` | 415 | The body is not JSON. |
| `unavailable` | 503 | A Windows API failed (routing). |
| `internal_error` | 500 | A bug. |

## Building a frontend

1. Call `GET /api/v1/version`. Read `capabilities` to decide which features to show. Read `limits` for slider ranges, the name length and the id lists. Do not hardcode them.
2. Open the WebSocket `/api/v1/events`. Store `snapshot.data` as your state. Apply each delta by replacing its section, and check the version each time. Render from the state.
3. For commands, call the REST endpoints. You can update the UI immediately (optimistic update). The matching event arrives quickly and is the final value. A response also returns the updated resource.
4. Slider drags: send at most one request at a time for each control, and when it finishes, send the latest value.
5. Show errors from the problem's `detail`. For `validation_failed`, also show `errors`.
6. When the socket closes, reconnect with a delay. The new snapshot replaces your state.

With the TypeScript client (`clients/ts`):

```ts
import { createMixerApi, MixerEvents } from "@audiomixer/client";

const api = createMixerApi();                  // page origin by default
const { data: info } = await api.GET("/api/v1/version");

const events = new MixerEvents().start();      // snapshot + deltas + gap detection + reconnect
events.onState((state) => render(state));
events.on("meters", (e) => drawMeters(e.data));

await api.PATCH("/api/v1/channels/{channelId}", {
  params: { path: { channelId: "game" } },
  body: { monitoring: { volume: 60 } },
});
```

Plain JavaScript works too. The test UI in `src/AudioMixer.App/wwwroot/app.js` is a complete example in about 300 lines.

For UI development next to a running mixer, start a second instance with `--no-audio --port 47801 --settings <scratch.json>`. It reads the real devices and sessions but opens no audio streams. It also does not write to your real settings.

## Extension points

These features do not exist yet. Their capability flags are `false`, and they have no endpoints. When a feature is added, its flag becomes `true` and its resources are added, without changing existing shapes:

| capability | planned shape |
|---|---|
| `eq`, `presets` | `GET/PUT /api/v1/channels/{id}/eq`, `GET/POST /api/v1/presets`, `PUT /api/v1/channels/{id}/preset`, plus a `channel.eq.updated` event. |
| `micProcessing` | `GET/PATCH /api/v1/channels/mic/processing` (noise suppression, gate, compressor). |
| `deviceRename` | A separate, explicit service. The mixer itself never renames Windows devices. |
| `appIcons` | `AppSession.iconUrl`. |

## Changing the contract

1. Change the types in `src/AudioMixer.App/Api/Contracts.cs` and the routes in `Api/ApiEndpoints.cs`. Event types live in `Api/ApiEvents.cs`.
2. Run `powershell -ExecutionPolicy Bypass -File scripts\regen-api.ps1`. It regenerates `api/openapi.json`, `api/events.schema.json` and `clients/ts/src/schema.d.ts`, then type-checks the TypeScript client.
3. Update this document and add contract tests (`tests/AudioMixer.Tests/Api`). Commit the regenerated files together with the code.
