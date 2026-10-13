import { pageToken } from "./index";
import type { EventOf, ServerEvent, ServerEventType, State } from "./index";

/** Marker subprotocol: the token is sent as the pair [WS_TOKEN_PROTOCOL, token] in Sec-WebSocket-Protocol. */
export const WS_TOKEN_PROTOCOL = "audiomixer.bearer";

export type ConnectionState = "connecting" | "open" | "closed";

export interface MixerEventsOptions {
  /** ws:// or wss:// URL of /api/v1/events. Defaults to the page origin. */
  url?: string;
  /** Per-launch API token. Defaults to the token injected into the page. Sent as WebSocket subprotocols (browsers cannot set headers). */
  token?: string;
  /** Receive meter frames (default true). */
  meters?: boolean;
  /** Delay before reconnecting after a close, in ms (default 1500). */
  reconnectDelayMs?: number;
  /** WebSocket constructor (for Node: pass `ws`'s WebSocket). Defaults to globalThis.WebSocket. */
  WebSocketImpl?: typeof WebSocket;
}

type Handler<T extends ServerEventType> = (event: EventOf<T>) => void;

/**
 * Applies a state event to a State in place-free fashion and returns the new State.
 * Meters are not state and return the input unchanged.
 */
export function applyEvent(state: State, e: ServerEvent): State {
  switch (e.type) {
    case "snapshot":
      return e.data;
    case "channel.updated":
      return { ...state, version: e.version, channels: state.channels.map((c) => (c.id === e.data.id ? e.data : c)) };
    case "master.updated":
      return { ...state, version: e.version, master: e.data };
    case "chatmix.updated":
      return { ...state, version: e.version, chatMix: e.data };
    case "devices.changed":
      return { ...state, version: e.version, devices: e.data };
    case "sessions.changed":
      return { ...state, version: e.version, sessions: e.data };
    case "engine.status":
      return { ...state, version: e.version, engine: e.data };
    case "mic.processing.updated":
      return { ...state, version: e.version, micProcessing: e.data };
    case "eq.updated": // any EQ channel, including mic
      return { ...state, version: e.version, eq: state.eq.map((q) => (q.channel === e.data.channel ? e.data : q)) };
    case "presets.changed": // both categories (channel and mic)
      return { ...state, version: e.version, presets: e.data };
    case "devices.renamed":
      return { ...state, version: e.version, deviceNames: e.data };
    case "chain.updated": // effect chains (capabilities.effectChains)
      return {
        ...state,
        version: e.version,
        chains: (state.chains ?? []).some((c) => c.channelId === e.data.channelId)
          ? (state.chains ?? []).map((c) => (c.channelId === e.data.channelId ? e.data.chain : c))
          : [...(state.chains ?? []), e.data.chain],
      };
    default:
      // A delta type this client does not know still counts towards the version, or the next delta looks like a gap.
      return typeof (e as { version?: unknown }).version === "number" && (e as { type: string }).type !== "meters"
        ? { ...state, version: (e as { version: number }).version }
        : state;
  }
}

/**
 * Typed /api/v1/events client. Keeps `state` current: applies the snapshot and every delta, detects missed updates
 * (version gap) and reconnects to get a fresh snapshot. Unknown event types are ignored (forward compatible).
 */
export class MixerEvents {
  state: State | null = null;
  connection: ConnectionState = "closed";

  private ws: WebSocket | null = null;
  private stopped = true;
  private readonly handlers = new Map<string, Set<(e: ServerEvent) => void>>();
  private readonly stateHandlers = new Set<(s: State) => void>();
  private readonly connHandlers = new Set<(c: ConnectionState) => void>();
  private readonly opts: Required<Omit<MixerEventsOptions, "WebSocketImpl">> & { WebSocketImpl?: typeof WebSocket };

  constructor(options: MixerEventsOptions = {}) {
    const loc = globalThis.location;
    const defaultUrl = loc ? `${loc.protocol === "https:" ? "wss" : "ws"}://${loc.host}/api/v1/events` : "ws://127.0.0.1:47800/api/v1/events";
    this.opts = {
      url: options.url ?? defaultUrl,
      token: options.token ?? pageToken() ?? "",
      meters: options.meters ?? true,
      reconnectDelayMs: options.reconnectDelayMs ?? 1500,
      WebSocketImpl: options.WebSocketImpl,
    };
  }

  /** Subscribe to one event type. Returns an unsubscribe function. */
  on<T extends ServerEventType>(type: T, handler: Handler<T>): () => void {
    let set = this.handlers.get(type);
    if (!set) this.handlers.set(type, (set = new Set()));
    const h = handler as unknown as (e: ServerEvent) => void;
    set.add(h);
    return () => set!.delete(h);
  }

  /** Called with the full, updated state after the snapshot and every state delta. */
  onState(handler: (s: State) => void): () => void {
    this.stateHandlers.add(handler);
    if (this.state) handler(this.state);
    return () => this.stateHandlers.delete(handler);
  }

  onConnection(handler: (c: ConnectionState) => void): () => void {
    this.connHandlers.add(handler);
    return () => this.connHandlers.delete(handler);
  }

  start(): this {
    this.stopped = false;
    this.open();
    return this;
  }

  stop(): void {
    this.stopped = true;
    this.ws?.close(1000);
    this.ws = null;
  }

  private open(): void {
    const Impl = this.opts.WebSocketImpl ?? globalThis.WebSocket;
    const url = this.opts.meters ? this.opts.url : `${this.opts.url}?meters=false`;
    this.setConnection("connecting");
    const ws = this.opts.token ? new Impl(url, [WS_TOKEN_PROTOCOL, this.opts.token]) : new Impl(url);
    this.ws = ws;
    ws.onopen = () => this.setConnection("open");
    ws.onclose = () => {
      if (this.ws !== ws) return;
      this.ws = null;
      this.setConnection("closed");
      if (!this.stopped) setTimeout(() => !this.stopped && this.open(), this.opts.reconnectDelayMs);
    };
    ws.onmessage = (m) => this.receive(JSON.parse(String(m.data)) as ServerEvent);
  }

  private receive(e: ServerEvent): void {
    if (e.type !== "snapshot" && e.type !== "meters") {
      if (!this.state) return;
      // Every state delta increments the version by exactly 1. A gap means we missed something: resync.
      if (e.version !== this.state.version + 1) {
        this.ws?.close(4000, "version gap");
        return;
      }
    }
    if (e.type !== "meters") {
      const next = applyEvent(this.state ?? (e as EventOf<"snapshot">).data, e);
      if (next !== this.state) {
        this.state = next;
        for (const h of this.stateHandlers) h(next);
      }
    }
    for (const h of this.handlers.get(e.type) ?? []) h(e);
  }

  private setConnection(c: ConnectionState): void {
    this.connection = c;
    for (const h of this.connHandlers) h(c);
  }
}
