// Pure event reducer for /api/v1/events. It wraps the client's applyEvent with the version rules from docs/API.md:
// the first frame is a snapshot, each delta adds exactly 1 to the version, a gap means "missed something, resync",
// meters are not state, and unknown event types are ignored (forward compatible).
import { applyEvent, type Meters, type ServerEvent, type State } from "@client";

export type Ingest =
  | { kind: "state"; state: State }
  | { kind: "meters"; meters: Meters }
  | { kind: "gap"; expected: number; got: number }
  | { kind: "ignored" };

const KNOWN_DELTAS = new Set<string>([
  "channel.updated",
  "master.updated",
  "chatmix.updated",
  "devices.changed",
  "sessions.changed",
  "engine.status",
  "mic.processing.updated",
  "eq.updated",
  "presets.changed",
  "devices.renamed",
  "chain.updated",
]);

/** `chain.updated {channelId, chain}`: one channel's effect chain, kept in `state.chains` by channel id. */
function applyChain(state: State, version: number, data: unknown): State {
  const d = data as { channelId?: string; chain?: { channelId?: string } } | null;
  const id = d?.channelId ?? d?.chain?.channelId;
  if (!id || !d?.chain) return { ...state, version };
  const prev = (state as State & { chains?: unknown }).chains;
  let chains: unknown;
  if (Array.isArray(prev)) {
    const has = prev.some((c: { channelId?: string }) => c.channelId === id);
    chains = has ? prev.map((c: { channelId?: string }) => (c.channelId === id ? d.chain : c)) : [...prev, d.chain];
  } else {
    chains = { ...((prev as Record<string, unknown>) ?? {}), [id]: d.chain };
  }
  return { ...state, version, chains } as State;
}

/** Decide what one event frame does to the current state. Never mutates `state`. */
export function ingest(state: State | null, raw: unknown): Ingest {
  if (!raw || typeof raw !== "object") return { kind: "ignored" };
  const e = raw as ServerEvent & { type: string; version?: unknown };
  if (e.type === "snapshot") return { kind: "state", state: e.data };
  if (e.type === "meters") return { kind: "meters", meters: e.data };
  if (!state) return { kind: "ignored" }; // deltas before the snapshot cannot be placed
  if (typeof e.version !== "number") return { kind: "ignored" };

  const expected = state.version + 1;
  if (e.version <= state.version) return { kind: "ignored" }; // duplicate or not a delta
  if (e.version > expected) return { kind: "gap", expected, got: e.version };

  // version === expected
  if (!KNOWN_DELTAS.has(e.type)) {
    // A delta type this UI does not know yet still counts towards the version, or the next known delta looks like a gap.
    return { kind: "state", state: { ...state, version: e.version } };
  }
  if ((e.type as string) === "chain.updated") return { kind: "state", state: applyChain(state, e.version as number, (e as { data?: unknown }).data) };
  return { kind: "state", state: applyEvent(state, e) };
}
