// WebSocket client for /api/v1/events. Every frame is checked against api/events.schema.json as it arrives.

import WebSocket from "ws";
import { checkEvent } from "./spec.js";
import type { Instance } from "./launch.js";

export interface Frame {
  type: string;
  version: number;
  data: any;
  /** Arrival time (ms, performance.now()). */
  at: number;
}

export interface ConnectOptions {
  query?: string;
  /** "subprotocol" (default: audiomixer.bearer + token), "header" (Authorization), or "none". */
  auth?: "subprotocol" | "header" | "none";
  /** Overrides the subprotocol list. */
  protocols?: string[];
  token?: string;
  origin?: string;
  headers?: Record<string, string>;
}

export class EventStream {
  readonly frames: Frame[] = [];
  readonly violations: string[] = [];
  private waiters: (() => void)[] = [];
  private cursor = 0;
  closed: { code: number; reason: string } | null = null;

  constructor(readonly ws: WebSocket) {
    ws.on("message", (data, isBinary) => {
      const text = isBinary ? "<binary>" : data.toString();
      let parsed: any;
      try {
        parsed = JSON.parse(text);
      } catch {
        this.violations.push("frame is not JSON: " + text.slice(0, 200));
        return this.wake();
      }
      const errs = checkEvent(parsed);
      if (errs.length) this.violations.push(`frame does not match events.schema.json (${parsed?.type}): ${errs.join("; ")}`);
      this.frames.push({ ...parsed, at: performance.now() });
      this.wake();
    });
    ws.on("close", (code, reason) => {
      this.closed = { code, reason: reason.toString() };
      this.wake();
    });
  }

  get protocol() {
    return this.ws.protocol;
  }

  private wake() {
    const w = this.waiters;
    this.waiters = [];
    w.forEach((f) => f());
  }

  private assertClean() {
    if (this.violations.length) throw new Error(this.violations.join("\n"));
  }

  /** Next frame (any type, meters included), in order. */
  async next(timeoutMs = 5000): Promise<Frame> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      this.assertClean();
      if (this.cursor < this.frames.length) return this.frames[this.cursor++];
      if (this.closed) throw new Error(`socket closed (${this.closed.code} ${this.closed.reason}) while waiting for a frame`);
      const left = deadline - Date.now();
      if (left <= 0) throw new Error(`no frame within ${timeoutMs} ms`);
      await new Promise<void>((r) => {
        const t = setTimeout(r, left);
        this.waiters.push(() => {
          clearTimeout(t);
          r();
        });
      });
    }
  }

  /** Next frame that is not a meters frame. */
  async nextState(timeoutMs = 5000): Promise<Frame> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const f = await this.next(Math.max(1, deadline - Date.now()));
      if (f.type !== "meters") return f;
    }
  }

  /** Skips frames until one of the given type arrives. */
  async nextOfType(type: string, timeoutMs = 5000): Promise<Frame> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const f = await this.next(Math.max(1, deadline - Date.now()));
      if (f.type === type) return f;
    }
  }

  /** Waits and returns every frame that arrives within the window (nothing is an error). */
  async collect(ms: number): Promise<Frame[]> {
    const start = this.frames.length;
    await new Promise((r) => setTimeout(r, ms));
    this.assertClean();
    const got = this.frames.slice(Math.max(start, this.cursor));
    this.cursor = this.frames.length;
    return got;
  }

  /** Non-meter frames received after the snapshot, in order (snapshot excluded). */
  stateFrames(): Frame[] {
    return this.frames.filter((f) => f.type !== "meters" && f.type !== "snapshot");
  }

  async close(): Promise<void> {
    if (this.ws.readyState === WebSocket.CLOSED) return;
    await new Promise<void>((r) => {
      this.ws.once("close", () => r());
      try {
        this.ws.close(1000);
      } catch {
        r();
      }
      setTimeout(r, 2000);
    });
  }
}

export function eventsUrl(inst: Instance, query = ""): string {
  return inst.baseUrl.replace(/^http/, "ws") + "/api/v1/events" + query;
}

/** Opens /api/v1/events. Resolves with the stream once open; rejects with { status } when the handshake is refused. */
export function connect(inst: Instance, o: ConnectOptions = {}): Promise<EventStream> {
  const token = o.token ?? inst.token;
  const auth = o.auth ?? "subprotocol";
  const protocols = o.protocols ?? (auth === "subprotocol" ? ["audiomixer.bearer", token] : []);
  const headers: Record<string, string> = { ...(o.headers ?? {}) };
  if (auth === "header") headers.Authorization = `Bearer ${token}`;
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(eventsUrl(inst, o.query ?? ""), protocols, {
      headers, origin: o.origin, handshakeTimeout: 10000, maxPayload: 64 * 1024 * 1024,
    });
    const stream = new EventStream(ws); // listens from the first frame on
    ws.once("open", () => resolve(stream));
    ws.once("unexpected-response", (_req, res) => {
      const chunks: Buffer[] = [];
      res.on("data", (c: Buffer) => chunks.push(c));
      res.on("end", () => {
        const err = Object.assign(new Error(`handshake refused: HTTP ${res.statusCode}`), {
          status: res.statusCode, headers: res.headers, body: Buffer.concat(chunks).toString("utf8"),
        });
        ws.terminate();
        reject(err);
      });
    });
    ws.once("error", (e) => reject(Object.assign(e, { status: (e as any).status ?? 0 })));
  });
}

/** Connects, reads the snapshot, and returns both. */
export async function subscribe(inst: Instance, o: ConnectOptions = {}): Promise<{ stream: EventStream; snapshot: Frame }> {
  const stream = await connect(inst, { query: "?meters=false", ...o });
  const snapshot = await stream.next();
  if (snapshot.type !== "snapshot") throw new Error(`first frame must be the snapshot, got ${snapshot.type}`);
  return { stream, snapshot };
}
