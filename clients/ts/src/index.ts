// Typed client for the audiomixer v1 API.
//   REST:   createMixerApi()  -> openapi-fetch client typed from api/openapi.json (src/schema.d.ts is generated).
//   Events: MixerEvents       -> WebSocket wrapper with typed events, version-gap detection and reconnect.
// Regenerate types after a contract change: `npm run generate` (in clients/ts).

import createClient, { type Client } from "openapi-fetch";
import type { components, paths } from "./schema";

export type { components, paths } from "./schema";

type S = components["schemas"];
export type State = S["State"];
export type Channel = S["Channel"];
export type ChannelId = S["ChannelId"];
export type Fader = S["Fader"];
export type Master = S["Master"];
export type MasterMix = S["MasterMix"];
export type ChatMix = S["ChatMix"];
export type Devices = S["Devices"];
export type Device = S["Device"];
export type AppSession = S["AppSession"];
export type EngineStatus = S["EngineStatus"];
export type Meters = S["Meters"];
export type MicProcessing = S["MicProcessing"];
export type MicProcessingUpdate = S["MicProcessingUpdate"];
export type MicMeters = S["MicMeters"];
export type SendLevels = S["SendLevels"];
export type GlitchEvent = S["GlitchEvent"];
export type ChannelEq = S["ChannelEq"];
export type EqParameters = S["EqParameters"];
export type EqUpdate = S["EqUpdate"];
export type EqResponse = S["EqResponse"];
export type Preset = S["Preset"];
/** "channel" presets apply to game/chat/media/aux; "mic" presets only to the mic EQ. */
export type PresetCategory = S["PresetCategory"];
export type MicStageId = S["MicStageId"];
export type VersionInfo = S["VersionInfo"];
export type DeviceNames = S["DeviceNames"];
export type DeviceNameLine = S["DeviceNameLine"];
export type DeviceRenameResult = S["DeviceRenameResult"];
export type Problem = S["ProblemDetails"];
export type ServerEvent = S["ServerEvent"];
export type ServerEventType = ServerEvent["type"];
/** The event object for one event type, e.g. EventOf<"channel.updated">. */
export type EventOf<T extends ServerEventType> = Extract<ServerEvent, { type: T }>;

export type MixerApi = Client<paths>;

/**
 * The API token that the mixer injected into the served page (`<meta name="audiomixer-token">`), or undefined outside
 * that page. Non-browser callers pass the token they were given (--token / AUDIOMIXER_TOKEN) explicitly.
 */
export function pageToken(): string | undefined {
  const content = globalThis.document?.querySelector?.('meta[name="audiomixer-token"]')?.getAttribute("content");
  return content || undefined;
}

export interface MixerApiOptions {
  /** Defaults to the page origin (same-origin is required by the server when called from a browser). */
  baseUrl?: string;
  /** Per-launch API token. Defaults to the token injected into the page. Sent as `Authorization: Bearer <token>`. */
  token?: string;
}

/** REST client. Every call except /version and /health needs the token; a missing or wrong one returns 401 (code `unauthorized`). */
export function createMixerApi(options: MixerApiOptions = {}): MixerApi {
  const baseUrl = options.baseUrl ?? globalThis.location?.origin ?? "http://127.0.0.1:47800";
  const token = options.token ?? pageToken();
  return createClient<paths>({ baseUrl, headers: token ? { Authorization: `Bearer ${token}` } : undefined });
}

export { MixerEvents, applyEvent, WS_TOKEN_PROTOCOL } from "./events";
export type { MixerEventsOptions, ConnectionState } from "./events";
