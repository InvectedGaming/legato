// The /api/v1/events stream: snapshot first, then one delta per changed section with version +1 each and no gaps,
// typed events for every section, and meter frames (docs/API.md "Events (WebSocket)"). Every frame is also checked
// against api/events.schema.json by src/ws.ts.

import { describe, expect, test } from "vitest";
import { describeLaunch, useInstance } from "../src/context.js";
import { Api } from "../src/http.js";
import { launch } from "../src/launch.js";
import { connect, subscribe, type EventStream, type Frame } from "../src/ws.js";
import { FIXTURE } from "../src/fixture.js";

const ctx = useInstance();

/** Reads non-meter frames until `pred` has seen what it wants; asserts every version is the previous + 1. */
async function readDeltas(stream: EventStream, from: number, until: (seen: Frame[]) => boolean, timeoutMs = 5000): Promise<Frame[]> {
  const seen: Frame[] = [];
  const deadline = Date.now() + timeoutMs;
  let last = from;
  while (!until(seen)) {
    const f = await stream.nextState(Math.max(1, deadline - Date.now()));
    expect(f.version, `${f.type} after version ${last}`).toBe(last + 1);
    last = f.version;
    seen.push(f);
  }
  return seen;
}

const has = (type: string) => (seen: Frame[]) => seen.some((f) => f.type === type);

describe("snapshot", () => {
  test("the first frame is the snapshot; it matches GET /state", async () => {
    const rest = (await ctx.api.get("/api/v1/state")).json;
    const { stream, snapshot } = await subscribe(ctx.inst);
    try {
      expect(snapshot.version).toBe(rest.version);
      expect(snapshot.data.version).toBe(rest.version);
      // Sessions are re-read for the snapshot; everything else is the same state.
      expect({ ...snapshot.data, sessions: [] }).toEqual({ ...rest, sessions: [] });
    } finally {
      await stream.close();
    }
  });

  test("a reconnect gets a fresh snapshot at the current version", async () => {
    const a = await subscribe(ctx.inst);
    await ctx.api.patch("/api/v1/channels/game", { monitoring: { volume: 33 } });
    const d = await a.stream.nextOfType("channel.updated");
    await a.stream.close();
    const b = await subscribe(ctx.inst);
    try {
      expect(b.snapshot.version).toBe(d.version);
      expect(b.snapshot.data.channels[0].monitoring.volume).toBe(33);
    } finally {
      await b.stream.close();
    }
  });

  test("the server ignores messages the client sends", async () => {
    const { stream } = await subscribe(ctx.inst);
    try {
      stream.ws.send(JSON.stringify({ type: "channel.updated", version: 999, data: {} }));
      stream.ws.send("not json");
      await new Promise((r) => setTimeout(r, 300));
      expect(stream.closed).toBeNull();
      await ctx.api.patch("/api/v1/channels/aux", { monitoring: { volume: 12 } });
      expect((await stream.nextOfType("channel.updated")).data.id).toBe("aux");
    } finally {
      await stream.close();
    }
  });
});

describe("deltas", () => {
  test("a REST change produces one delta with version +1, equal to the response's X-State-Version", async () => {
    const { stream, snapshot } = await subscribe(ctx.inst);
    try {
      const r = await ctx.api.patch("/api/v1/channels/chat", { monitoring: { volume: 25 } });
      const [e] = await readDeltas(stream, snapshot.version, (s) => s.length === 1);
      expect(e.type).toBe("channel.updated");
      expect(e.version).toBe(r.stateVersion);
      expect(e.data.id).toBe("chat");
      expect(e.data.monitoring.volume).toBe(25);
      expect(e.data).toEqual(r.json); // a delta replaces the whole section
    } finally {
      await stream.close();
    }
  });

  test("one change can cause several deltas, with consecutive versions (full Game ducks Chat)", async () => {
    const { stream, snapshot } = await subscribe(ctx.inst);
    try {
      const r = await ctx.api.put("/api/v1/chatmix", { balance: -1 });
      const seen = await readDeltas(stream, snapshot.version, has("chatmix.updated"));
      expect(seen.map((f) => f.type)).toContain("channel.updated");
      expect(seen.find((f) => f.type === "channel.updated")!.data.id).toBe("chat");
      expect(seen.at(-1)!.version).toBeLessThanOrEqual(r.stateVersion);
      const cm = seen.find((f) => f.type === "chatmix.updated")!;
      expect(cm.data).toEqual(r.json);
    } finally {
      await stream.close();
    }
  });

  test("a pair change sends chatmix.updated with left and right", async () => {
    const { stream, snapshot } = await subscribe(ctx.inst);
    try {
      expect(snapshot.data.chatMix.left).toBe("game");
      await ctx.api.put("/api/v1/chatmix", { left: "chat", right: "media", balance: 0.5 });
      const seen = await readDeltas(stream, snapshot.version, has("chatmix.updated"));
      const cm = seen.find((f) => f.type === "chatmix.updated")!;
      expect([cm.data.left, cm.data.right]).toEqual(["chat", "media"]);
    } finally {
      await stream.close();
    }
  });

  test("a no-op change sends no delta and keeps the version", async () => {
    const { stream, snapshot } = await subscribe(ctx.inst);
    try {
      const r = await ctx.api.patch("/api/v1/channels/game", { monitoring: { volume: 100 } }); // already 100
      expect(r.stateVersion).toBe(snapshot.version);
      expect((await stream.collect(400)).filter((f) => f.type !== "meters" && f.type !== "engine.status")).toEqual([]);
    } finally {
      await stream.close();
    }
  });

  test("typed events for every section: master, devices, sessions, eq, presets, mic processing, device names", async () => {
    const { stream, snapshot } = await subscribe(ctx.inst);
    try {
      let v = snapshot.version;
      const step = async (action: () => Promise<unknown>, type: string) => {
        await action();
        const seen = await readDeltas(stream, v, has(type));
        v = seen.at(-1)!.version;
        return seen.find((f) => f.type === type)!;
      };
      expect((await step(() => ctx.api.patch("/api/v1/master", { monitoring: { volume: 60 } }), "master.updated")).data.monitoring.fader.volume).toBe(60);
      expect((await step(() => ctx.api.put("/api/v1/devices/input", { id: FIXTURE.solocast }), "devices.changed")).data.selectedInputId).toBe(FIXTURE.solocast);
      const routed = await step(() => ctx.api.put(`/api/v1/sessions/${FIXTURE.gamePid}/route`, { channel: "aux" }), "sessions.changed");
      expect(routed.data.find((s: any) => s.pid === FIXTURE.gamePid).channel).toBe("aux");
      const eq = await step(() => ctx.api.patch("/api/v1/channels/chat/eq", { voiceClarity: 3 }), "eq.updated");
      expect([eq.data.channel, eq.data.modified]).toEqual(["chat", true]);
      const micEq = await step(() => ctx.api.patch("/api/v1/channels/mic/eq", { bassBoost: -3 }), "eq.updated");
      expect(micEq.data.channel).toBe("mic");
      const pc = await step(() => ctx.api.post("/api/v1/presets", { name: "Mine", eq: {} }), "presets.changed");
      expect(pc.data.some((p: any) => p.name === "Mine")).toBe(true);
      expect(pc.data.some((p: any) => p.category === "mic")).toBe(true); // both categories
      const mp = await step(() => ctx.api.patch("/api/v1/channels/mic/processing", { limiter: { ceilingDb: -3 } }), "mic.processing.updated");
      expect(mp.data.limiter.ceilingDb).toBe(-3);
      const dn = await step(() => ctx.api.patch("/api/v1/device-names", { reapplyOnStart: false }), "devices.renamed");
      expect(dn.data.reapplyOnStart).toBe(false);
    } finally {
      await stream.close();
    }
  });

  test("save-as changes the preset list and the channel's link: two deltas, consecutive versions", async () => {
    const { stream, snapshot } = await subscribe(ctx.inst);
    try {
      await ctx.api.post("/api/v1/presets", { name: "Chat now", fromChannel: "chat" });
      const seen = await readDeltas(stream, snapshot.version, (s) => has("eq.updated")(s) && has("presets.changed")(s));
      expect(seen.map((f) => f.type).sort()).toEqual(["eq.updated", "presets.changed"]);
    } finally {
      await stream.close();
    }
  });

  test("two clients see the same delta sequence", async () => {
    const a = await subscribe(ctx.inst);
    const b = await subscribe(ctx.inst);
    try {
      expect(b.snapshot.version).toBe(a.snapshot.version);
      for (let i = 0; i < 10; i++) await ctx.api.patch("/api/v1/channels/media", { monitoring: { volume: 50 + i } });
      const sa = await readDeltas(a.stream, a.snapshot.version, (s) => s.filter((f) => f.type === "channel.updated").length >= 10);
      const sb = await readDeltas(b.stream, b.snapshot.version, (s) => s.length >= sa.length);
      expect(sb.map((f) => [f.type, f.version])).toEqual(sa.map((f) => [f.type, f.version]));
    } finally {
      await a.stream.close();
      await b.stream.close();
    }
  });

  test("a burst of concurrent changes stays gap-free, and the final state matches GET /state", async () => {
    const { stream, snapshot } = await subscribe(ctx.inst);
    try {
      const ids = ["game", "chat", "media", "aux"];
      await Promise.all(ids.flatMap((id, i) => [1, 2, 3].map((k) => ctx.api.patch(`/api/v1/channels/${id}`, { streaming: { volume: 10 * k + i } }))));
      const final = (await ctx.api.get("/api/v1/state")).json;
      await readDeltas(stream, snapshot.version, (s) => s.length > 0 && s.at(-1)!.version >= final.version, 8000);
    } finally {
      await stream.close();
    }
  });
});

describe("meters", () => {
  test("[fixture] meter frames: schema-valid, at most meterRateHz per second, version = the state version", async () => {
    const limits = (await ctx.api.get("/api/v1/version")).json.limits;
    const s = await connect(ctx.inst);
    try {
      const snap = await s.next();
      expect(snap.type).toBe("snapshot");
      const frames = (await s.collect(2000)).filter((f) => f.type === "meters");
      expect(frames.length).toBeGreaterThan(5); // the fixture plays a steady signal
      expect(frames.length).toBeLessThanOrEqual(limits.meterRateHz * 2 + 2);
      // No burst: in any 1 s window at most meterRateHz (+1 for timer jitter) frames.
      for (let i = 0; i < frames.length; i++) {
        const inWindow = frames.filter((f) => f.at >= frames[i].at && f.at < frames[i].at + 1000).length;
        expect(inWindow).toBeLessThanOrEqual(limits.meterRateHz + 1);
      }
      for (const f of frames) expect(f.version).toBe(snap.version);
      const m = frames.at(-1)!.data;
      for (const k of ["game", "chat", "media", "aux", "mic", "micOut", "monitoring", "streaming"]) {
        expect(m[k], k).toBeGreaterThanOrEqual(0);
        expect(m[k], k).toBeLessThanOrEqual(1);
      }
      expect(m.game).toBeCloseTo(FIXTURE.meterHalf, 2); // -6 dBFS on the -60..0 dB scale
      expect(m.chat).toBe(0);
      expect(typeof m.micProcessing.active).toBe("boolean");
    } finally {
      await s.close();
    }
  });

  test("[fixture] post-fader sends follow the channel fader; clip is pre-fader (null when not measured)", async () => {
    // BEHAVIOUR.md 3: a channel strip's meter is its post-fader send into the monitoring mix. An implementation that does
    // not measure sends reports null (the .NET engine); one that does must report the fixture's Game signal (peak 0.5)
    // times the channel's effective gain.
    await ctx.api.patch("/api/v1/channels/game", { monitoring: { volume: 30, muted: false }, streaming: { volume: 80, muted: false } });
    const state = (await ctx.api.get("/api/v1/state")).json;
    const game = state.channels.find((c: any) => c.id === "game");
    const level = (db: number) => Math.min(1, Math.max(0, (20 * Math.log10(0.5) + db + 60) / 60));
    const s = await connect(ctx.inst);
    try {
      await s.next();
      await s.nextOfType("meters", 3000); // may predate the fader change
      const m = (await s.nextOfType("meters", 3000)).data;
      if (m.sends === null) {
        expect(m.clip).toBeNull();
        return;
      }
      for (const id of ["game", "chat", "media", "aux", "mic"]) {
        expect(m.sends[id].monitoring, id).toBeGreaterThanOrEqual(0);
        expect(m.sends[id].streaming, id).toBeLessThanOrEqual(1);
        expect(m.clip[id], id).toBe(false);
      }
      expect(m.sends.game.monitoring).toBeCloseTo(level(game.effective.monitoringDb), 2);
      expect(m.sends.game.streaming).toBeCloseTo(level(game.effective.streamingDb), 2);
      expect(m.sends.game.monitoring).toBeLessThan(m.game); // post-fader, below the pre-fader input at volume 30
      expect(m.sends.chat.monitoring).toBe(0);
    } finally {
      await s.close();
    }
  });

  test("meter frames do not change the version; deltas still do", async () => {
    const s = await connect(ctx.inst);
    try {
      const snap = await s.next();
      await ctx.api.patch("/api/v1/channels/game", { monitoring: { volume: 44 } });
      const d = await s.nextOfType("channel.updated");
      expect(d.version).toBe(snap.version + 1);
      const m = await s.nextOfType("meters", 3000);
      expect(m.version).toBe(d.version);
    } finally {
      await s.close();
    }
  });

  test("?meters=false: no meter frames", async () => {
    const { stream } = await subscribe(ctx.inst, { query: "?meters=false" });
    try {
      expect((await stream.collect(600)).filter((f) => f.type === "meters")).toEqual([]);
    } finally {
      await stream.close();
    }
  });
});

describeLaunch("meters in silence", () => {
  test("[fixture] --fixture-silent: all-zero meter frames keep coming at the meter rate while subscribed", async () => {
    // The UI decays its bars and checks liveness on meter frames, so silence is not a reason to stop sending them.
    const inst = await launch({ extraArgs: ["--fixture-silent"] });
    try {
      const limits = (await new Api(inst).ok("GET", "/api/v1/version")).limits;
      const s = await connect(inst);
      try {
        expect((await s.next()).type).toBe("snapshot");
        await s.collect(300); // settle past connection setup
        const frames = (await s.collect(1000)).filter((f) => f.type === "meters");
        // 25 Hz nominal: at least 60 % of it in one second, whatever the timer jitter.
        expect(frames.length).toBeGreaterThanOrEqual(Math.floor(limits.meterRateHz * 0.6));
        expect(frames.length).toBeLessThanOrEqual(limits.meterRateHz + 1);
        for (const f of frames) {
          for (const k of ["game", "chat", "media", "aux", "mic", "micOut", "monitoring", "streaming"]) expect(f.data[k], k).toBe(0);
        }
      } finally {
        await s.close();
      }
      // A client without meters gets none, silence or not.
      const { stream } = await subscribe(inst, { query: "?meters=false" });
      try {
        expect((await stream.collect(400)).filter((f) => f.type === "meters")).toEqual([]);
      } finally {
        await stream.close();
      }
    } finally {
      await inst.stop();
    }
  }, 60000);
});
