import { describe, expect, it } from "vitest";
import type { State } from "@client";
import { ingest } from "../src/lib/sync";
import { createLatest, describeProblem } from "../src/lib/api";

const fader = { volume: 100, muted: false, gainDb: 0 };
const channel = (id: "game" | "chat") => ({
  id, name: id, defaultName: id, kind: "playback", routable: true, main: null,
  monitoring: fader, streaming: fader, effective: { monitoringDb: 0, streamingDb: 0 },
  virtualDevice: { line: 1, playbackEndpoint: null, recordingEndpoint: null, appEndpoint: null, mapped: true },
});

function state(version = 10): State {
  return {
    version,
    channels: [channel("game"), channel("chat")],
    master: {} as State["master"],
    chatMix: { balance: 0, left: "game", right: "chat", leftLevel: 100, rightLevel: 100, gameLevel: 100, chatLevel: 100 },
    devices: { outputs: [], inputs: [], selectedOutputId: null, selectedInputId: null },
    sessions: [],
    engine: { backend: "vac", status: "ok", problems: [], streams: [], recentGlitches: [] },
    eq: [],
    presets: [],
    micProcessing: {} as State["micProcessing"],
    deviceNames: {} as State["deviceNames"],
  } as State;
}

describe("ingest", () => {
  it("takes the snapshot as the new state", () => {
    const s = state(42);
    const r = ingest(null, { type: "snapshot", version: 42, data: s });
    expect(r).toEqual({ kind: "state", state: s });
  });

  it("ignores deltas before the first snapshot", () => {
    expect(ingest(null, { type: "chatmix.updated", version: 1, data: {} }).kind).toBe("ignored");
  });

  it("applies the next delta and replaces only its section", () => {
    const s = state(10);
    const chatMix = { ...s.chatMix, balance: 0.5, rightLevel: 100, leftLevel: 50 };
    const r = ingest(s, { type: "chatmix.updated", version: 11, data: chatMix });
    expect(r.kind).toBe("state");
    if (r.kind !== "state") return;
    expect(r.state.version).toBe(11);
    expect(r.state.chatMix).toEqual(chatMix);
    expect(r.state.channels).toBe(s.channels); // untouched sections keep their identity (no needless re-render)
    expect(s.version).toBe(10); // input not mutated
  });

  it("replaces one channel by id", () => {
    const s = state(10);
    const game = { ...channel("game"), name: "Games" };
    const r = ingest(s, { type: "channel.updated", version: 11, data: game });
    if (r.kind !== "state") throw new Error(r.kind);
    expect(r.state.channels[0]!.name).toBe("Games");
    expect(r.state.channels[1]).toBe(s.channels[1]);
  });

  it("reports a gap when a version is skipped", () => {
    expect(ingest(state(10), { type: "sessions.changed", version: 12, data: [] })).toEqual({ kind: "gap", expected: 11, got: 12 });
  });

  it("ignores duplicates and stale frames", () => {
    expect(ingest(state(10), { type: "sessions.changed", version: 10, data: [] }).kind).toBe("ignored");
    expect(ingest(state(10), { type: "sessions.changed", version: 3, data: [] }).kind).toBe("ignored");
  });

  it("passes meters through without touching state", () => {
    const meters = { game: 0.5 };
    expect(ingest(state(10), { type: "meters", version: 10, data: meters })).toEqual({ kind: "meters", meters });
  });

  it("counts an unknown delta type towards the version but changes nothing else", () => {
    const s = state(10);
    const r = ingest(s, { type: "future.thing", version: 11, data: { x: 1 } });
    if (r.kind !== "state") throw new Error(r.kind);
    expect(r.state.version).toBe(11);
    expect(r.state.channels).toBe(s.channels);
    // ...so the following known delta is not mistaken for a gap
    expect(ingest(r.state, { type: "sessions.changed", version: 12, data: [] }).kind).toBe("state");
  });

  it("ignores frames that are not events", () => {
    expect(ingest(state(), null).kind).toBe("ignored");
    expect(ingest(state(), "hello").kind).toBe("ignored");
    expect(ingest(state(), { type: "channel.updated" }).kind).toBe("ignored");
  });
});

describe("createLatest", () => {
  it("keeps one request in flight per key and sends only the latest value afterwards", async () => {
    const sendLatest = createLatest();
    const sent: number[] = [];
    let release!: () => void;
    const send = (v: number) => {
      sent.push(v);
      return new Promise<void>((r) => (release = r));
    };
    const idle = sendLatest("fader", 1, send);
    sendLatest("fader", 2, send);
    sendLatest("fader", 3, send);
    expect(sent).toEqual([1]);
    release();
    await Promise.resolve();
    await Promise.resolve();
    expect(sent).toEqual([1, 3]);
    release();
    await idle;
    expect(sent).toEqual([1, 3]);
  });

  it("does not hold back other keys", () => {
    const sendLatest = createLatest();
    const sent: string[] = [];
    const send = (v: string) => {
      sent.push(v);
      return new Promise<void>(() => {});
    };
    sendLatest("a", "a1", send);
    sendLatest("b", "b1", send);
    expect(sent).toEqual(["a1", "b1"]);
  });
});

describe("describeProblem", () => {
  it("uses detail and lists field errors", () => {
    expect(
      describeProblem({ detail: "One or more fields are invalid.", errors: { "monitoring.volume": ["Must be between 0 and 100."] } }),
    ).toBe("One or more fields are invalid. monitoring.volume: Must be between 0 and 100.");
  });
  it("falls back to the status", () => {
    expect(describeProblem(undefined, 503)).toBe("Request failed (503).");
  });
});
