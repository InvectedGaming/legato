import { describe, expect, it } from "vitest";
import type { AppSession, ChannelId } from "@client";
import { APP_H, JACK, MIN_WIDTH, columns, dropAt, layoutPatch, orderApps, placeColumn, related, sCurveY, type PatchInput } from "../src/lib/patch";

const CHANNELS: PatchInput["channels"] = [
  { id: "game", routable: true, kind: "playback" },
  { id: "chat", routable: true, kind: "playback" },
  { id: "media", routable: true, kind: "playback" },
  { id: "aux", routable: true, kind: "playback" },
  { id: "mic", routable: false, kind: "microphone" },
];
const ROUTABLE: ChannelId[] = ["game", "chat", "media", "aux"];

function app(pid: number, name: string, route: AppSession["route"], channel: ChannelId | null = null, active = false): AppSession {
  return { pid, processName: name, displayName: name, active, route, channel, pinnedDevice: route === "otherDevice" ? "Speakers" : null, playingOn: [] };
}

/** 30 apps spread over every lane, like the worst-case fixture. */
function many(n = 30): AppSession[] {
  return Array.from({ length: n }, (_, i) => {
    if (i % 7 === 6) return app(1000 + i, `Pinned ${i}`, "otherDevice");
    if (i % 3 === 2) return app(1000 + i, `Default ${i}`, "default");
    return app(1000 + i, `App ${i}`, "channel", ROUTABLE[i % 4]!, i % 4 === 0);
  });
}

const overlaps = (a: { y: number; h: number }, b: { y: number; h: number }) => a.y < b.y + b.h && b.y < a.y + a.h;

describe("orderApps", () => {
  it("groups apps by channel in channel order, then the Windows default lane, pinned apps last", () => {
    const s = [app(1, "zz", "default"), app(2, "Chat app", "channel", "chat"), app(3, "Pinned", "otherDevice"), app(4, "Game app", "channel", "game"), app(5, "aa", "default")];
    const o = orderApps(s, ROUTABLE).map((x) => x.s.pid);
    expect(o).toEqual([4, 2, 5, 1, 3]);
  });
  it("puts playing apps first inside a lane, then sorts by name, and is stable", () => {
    const s = [app(3, "b", "channel", "game"), app(2, "a", "channel", "game"), app(1, "c", "channel", "game", true)];
    expect(orderApps(s, ROUTABLE).map((x) => x.s.pid)).toEqual([1, 2, 3]);
  });
  it("treats an app routed to a non-routable channel as default (no invented connection)", () => {
    const s = [app(9, "x", "channel", "mic")];
    expect(orderApps(s, ROUTABLE)[0]!.group).toBe("default");
  });
});

describe("placeColumn", () => {
  it("keeps boxes at their wish when they fit", () => {
    expect(placeColumn([50, 200], [40, 40], 10, 0)).toEqual([30, 180]);
  });
  it("never overlaps, keeps order and stays below the top", () => {
    const tops = placeColumn([10, 12, 14, 300], [100, 100, 100, 50], 14, 0);
    expect(tops[0]).toBeGreaterThanOrEqual(0);
    for (let i = 1; i < tops.length; i++) expect(tops[i]!).toBeGreaterThanOrEqual(tops[i - 1]! + (i === 3 ? 100 : 100) + 14 - 1e-9);
  });
  it("centres a crowded block on the mean of its wishes", () => {
    const tops = placeColumn([500, 500], [100, 100], 0, 0);
    // two 100px boxes both wanting centre 500: the block spans 400..600
    expect(tops).toEqual([400, 500]);
  });
});

describe("layoutPatch", () => {
  const l = layoutPatch({ width: 1200, sessions: many(30), channels: CHANNELS });

  it("draws one cable per routed app and none for apps on the Windows default or pinned elsewhere", () => {
    const routed = many(30).filter((s) => s.route === "channel").length;
    expect(l.cables.filter((c) => c.kind === "app")).toHaveLength(routed);
    const unrouted = many(30).filter((s) => s.route !== "channel").map((s) => `app-${s.pid}`);
    for (const k of unrouted) expect(l.cables.some((c) => c.key === k)).toBe(false);
  });

  it("never lets two app cables cross (ordered lanes)", () => {
    const app = l.cables.filter((c) => c.kind === "app");
    for (let t = 0; t <= 1; t += 0.05) {
      const ys = app.map((c) => ({ y0: c.from.y, y: sCurveY(c.from, c.to, t) })).sort((a, b) => a.y0 - b.y0);
      for (let i = 1; i < ys.length; i++) expect(ys[i]!.y).toBeGreaterThanOrEqual(ys[i - 1]!.y - 1e-6);
    }
  });

  it("keeps nodes in every column from overlapping", () => {
    const col = [l.apps, [...l.channels, ...(l.defaultNode ? [l.defaultNode] : [])], l.outputs];
    for (const nodes of col) {
      for (let i = 0; i < nodes.length; i++) for (let j = i + 1; j < nodes.length; j++) expect(overlaps(nodes[i]!, nodes[j]!)).toBe(false);
    }
    expect(l.mic && l.apps.some((a) => overlaps(a, l.mic!))).toBe(false);
  });

  it("puts a channel next to its lane so cables run nearly flat", () => {
    for (const c of l.channels.filter((x) => x.routable)) {
      const rows = l.apps.filter((a) => a.group === c.id);
      const centre = (rows[0]!.y + rows[rows.length - 1]!.y + APP_H) / 2;
      expect(Math.abs(c.y + c.h / 2 - centre)).toBeLessThan(c.h * 1.5);
    }
  });

  it("taps every channel into both mix buses, and the mic into mic out; buses are drawn once", () => {
    for (const id of ["game", "chat", "media", "aux", "mic"]) {
      expect(l.cables.some((c) => c.key === `send-${id}-monitoring`)).toBe(true);
      expect(l.cables.some((c) => c.key === `send-${id}-streaming`)).toBe(true);
    }
    expect(l.cables.filter((c) => c.kind === "bus").map((c) => c.key).sort()).toEqual(["bus-monitoring", "bus-streaming"]);
    expect(l.cables.some((c) => c.key === "send-mic-main")).toBe(true);
    expect(l.cables.some((c) => c.key === "src-mic")).toBe(true);
  });

  it("spaces jacks at least one hit target apart", () => {
    for (const c of l.channels) {
      for (let i = 1; i < c.sends.length; i++) expect(c.sends[i]!.at.y - c.sends[i - 1]!.at.y).toBeGreaterThanOrEqual(JACK);
    }
    const ys = l.apps.map((a) => a.jack.y).sort((a, b) => a - b);
    for (let i = 1; i < ys.length; i++) expect(ys[i]! - ys[i - 1]!).toBeGreaterThanOrEqual(JACK);
  });

  it("handles no apps at all and keeps the fixed signal path", () => {
    const e = layoutPatch({ width: 900, sessions: [], channels: CHANNELS });
    expect(e.apps).toHaveLength(0);
    expect(e.cables.filter((c) => c.kind === "app")).toHaveLength(0);
    expect(e.cables.filter((c) => c.kind === "bus")).toHaveLength(2);
    expect(e.height).toBeGreaterThan(0);
  });

  it("keeps a minimum canvas width and widens columns proportionally", () => {
    expect(columns(400).width).toBe(MIN_WIDTH);
    const c = columns(1800);
    expect(c.src.x + c.src.w).toBeLessThan(c.ch.x);
    expect(c.ch.x + c.ch.w).toBeLessThan(c.laneMon);
    expect(c.laneMon).toBeLessThan(c.laneStr);
    expect(c.laneStr).toBeLessThan(c.out.x);
  });
});

describe("dropAt", () => {
  const l = layoutPatch({ width: 1200, sessions: many(12), channels: CHANNELS });
  it("hits a routable channel node and its jack zone", () => {
    const chat = l.channels.find((c) => c.id === "chat")!;
    expect(dropAt(l, chat.x + chat.w / 2, chat.y + chat.h / 2)).toEqual({ kind: "channel", id: "chat" });
    expect(dropAt(l, chat.input.x - 20, chat.input.y)).toEqual({ kind: "channel", id: "chat" });
  });
  it("never offers the mic channel (apps cannot be routed there)", () => {
    const mic = l.channels.find((c) => c.id === "mic")!;
    expect(dropAt(l, mic.x + mic.w / 2, mic.y + mic.h / 2)).toBeNull();
  });
  it("hits the Windows default node, and nothing on empty canvas", () => {
    const d = l.defaultNode!;
    expect(dropAt(l, d.x + 10, d.y + 10)).toEqual({ kind: "default" });
    expect(dropAt(l, 5, l.height + 400)).toBeNull();
  });
});

describe("related", () => {
  const l = layoutPatch({ width: 1200, sessions: many(12), channels: CHANNELS });
  it("lights an app's cable and its channel", () => {
    const a = l.apps.find((x) => x.group === "media")!;
    const k = related(l, { kind: "app", pid: a.pid });
    expect(k.has(`app-${a.pid}`)).toBe(true);
    expect(k.has("ch-media")).toBe(true);
  });
  it("lights a channel's apps, its sends and the buses it feeds", () => {
    const k = related(l, { kind: "channel", id: "game" });
    expect(k.has("send-game-monitoring")).toBe(true);
    expect(k.has("bus-streaming")).toBe(true);
    for (const a of l.apps.filter((x) => x.group === "game")) expect(k.has(`app-${a.pid}`)).toBe(true);
    expect([...k].some((x) => x.startsWith("app-") && l.apps.find((a) => `app-${a.pid}` === x)?.group !== "game")).toBe(false);
  });
  it("lights an output's bus and every channel tapping it", () => {
    const k = related(l, { kind: "output", id: "streaming" });
    expect(k.has("bus-streaming")).toBe(true);
    expect(k.has("send-chat-streaming")).toBe(true);
    expect(k.has("send-chat-monitoring")).toBe(false);
  });
});
