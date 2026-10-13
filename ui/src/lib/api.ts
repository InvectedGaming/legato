// REST access. Every call goes through the typed openapi-fetch client from clients/ts; failures become notices built
// from the server's problem+json (detail and field errors). Nothing here interprets audio values.
import { createMixerApi, pageToken, type Problem } from "@client";
import { notify } from "./notices";

export const token = pageToken() ?? "";
export const api = createMixerApi({ token });

/** Dev fixtures (src/dev) set this so that nothing is sent to the mixer while fake data is on screen. */
export const writesBlocked = { value: false };

type Result<T> = { data?: T; error?: unknown; response: Response };

/** Turns a problem+json body into one readable line. */
export function describeProblem(p: unknown, status?: number): string {
  if (p && typeof p === "object") {
    const prob = p as Partial<Problem>;
    const fields = prob.errors
      ? Object.entries(prob.errors).map(([k, v]) => `${k}: ${v.join(" ")}`).join("; ")
      : "";
    const head = prob.detail || prob.title || `Request failed${status ? ` (${status})` : ""}`;
    return fields ? `${head} ${fields}` : head;
  }
  return status ? `Request failed (${status}).` : "The mixer did not answer.";
}

/**
 * Runs one request and reports a failure as a notice. Returns the data, or undefined on failure.
 * `what` names the action for the notice title ("Rename Game").
 */
export async function run<T>(what: string, req: () => Promise<Result<T>>): Promise<T | undefined> {
  if (writesBlocked.value) {
    notify({ tone: "info", title: `${what}: not sent`, body: "Fixture data is showing (dev only)." });
    return undefined;
  }
  try {
    const r = await req();
    if (r.error !== undefined || !r.response.ok) {
      notify({ tone: "error", title: `${what} failed`, body: describeProblem(r.error, r.response.status) });
      return undefined;
    }
    return r.data;
  } catch {
    notify({ tone: "error", title: `${what} failed`, body: "The mixer is not reachable." });
    return undefined;
  }
}

/**
 * At most one request in flight per key; while it runs, only the latest value is kept and sent next
 * (docs/API.md, "Slider drags"). Returns a promise that settles when the key goes idle.
 */
export function createLatest() {
  const slots = new Map<string, { next: unknown; has: boolean; idle: Promise<void>; resolve: () => void }>();
  return function sendLatest<V>(key: string, value: V, send: (v: V) => Promise<unknown>): Promise<void> {
    const slot = slots.get(key);
    if (slot) {
      slot.next = value;
      slot.has = true;
      return slot.idle;
    }
    let resolve!: () => void;
    const idle = new Promise<void>((r) => (resolve = r));
    const s = { next: undefined as unknown, has: false, idle, resolve };
    slots.set(key, s);
    const pump = (v: V) => {
      send(v).finally(() => {
        if (s.has) {
          const n = s.next as V;
          s.has = false;
          pump(n);
        } else {
          slots.delete(key);
          s.resolve();
        }
      });
    };
    pump(value);
    return idle;
  };
}

export const sendLatest = createLatest();
