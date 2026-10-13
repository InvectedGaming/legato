// Patch-bay geometry. Pure functions: state in, boxes and cable paths out (canvas pixels). No DOM, no audio math.
//
// Three columns: sources (apps, then the microphone), channels, outputs (monitor mix, stream mix, mic out).
// Cables never become spaghetti because of three rules:
//  1. Apps are sorted into their channel's lane: grouped in channel order, so every app cable runs between ordered
//     endpoints and no two app cables cross (each cable is the same S-curve, so its y at any x is a blend of its two
//     endpoint ys: ordered endpoints stay ordered along the whole length).
//  2. Channel nodes sit at the centre of their app group (pulled apart only as far as they must not overlap), so most
//     cables run almost flat.
//  3. Channel sends do not fly to the outputs one by one: each taps a vertical bus (monitor, stream), drawn once, like
//     a console's mix bus. Those are fixed by design and never draggable.
import type { AppSession, ChannelId } from "@client";

export const APP_H = 40; // app node height
export const APP_PITCH = 46; // app row pitch
export const GROUP_GAP = 14; // extra space between channel groups
export const CH_H = 126; // channel node height: name, line, meter, then one row per send
export const MIC_CH_H = 152; // the mic channel has a third send (out to apps)
export const OUT_H = 92; // output node height
export const SRC_H = 56; // microphone source node height
export const NODE_GAP = 14; // minimum gap between nodes in a column
export const JACK = 24; // jack hit target (px), the visible jack is drawn smaller
export const TOP = 8;

export type Group = ChannelId | "default";
export type SendMix = "monitoring" | "streaming" | "main";

export interface Box {
  x: number;
  y: number;
  w: number;
  h: number;
}
export interface Point {
  x: number;
  y: number;
}

export interface AppNode extends Box {
  pid: number;
  group: Group;
  jack: Point; // output jack (right edge)
}
export interface ChannelNode extends Box {
  id: ChannelId;
  routable: boolean;
  input: Point; // input jack (left edge)
  sends: { mix: SendMix; at: Point }[]; // output jacks (right edge)
}
export interface OutputNode extends Box {
  id: "monitoring" | "streaming" | "mic-out";
  input: Point;
}
export interface Cable {
  key: string;
  kind: "app" | "source" | "send" | "bus";
  /** Channel whose colour and level the cable carries ("monitoring"/"streaming" for buses). */
  ink: string;
  d: string;
  from: Point;
  to: Point;
  pid?: number;
  channel?: ChannelId;
  mix?: SendMix;
}

export interface PatchInput {
  width: number;
  sessions: AppSession[];
  /** All channels in display order. */
  channels: { id: ChannelId; routable: boolean; kind: "playback" | "microphone" }[];
}

export interface PatchLayout {
  width: number;
  height: number;
  cols: { src: Box; ch: Box; out: Box; laneMon: number; laneStr: number };
  apps: AppNode[];
  mic: (Box & { jack: Point }) | null;
  defaultNode: (Box & { input: Point }) | null;
  channels: ChannelNode[];
  outputs: OutputNode[];
  cables: Cable[];
}

const clampN = (v: number, lo: number, hi: number) => Math.min(hi, Math.max(lo, v));

/** Group of an app: its channel when routed to a routable channel, else the Windows default lane. */
export function groupOf(s: AppSession, routable: ReadonlySet<string>): Group {
  return s.route === "channel" && s.channel && routable.has(s.channel) ? s.channel : "default";
}

/**
 * Sources order: one lane per routable channel in channel order, then everything on the Windows default or pinned
 * elsewhere. Inside a lane: playing apps first, then by name, then pid (stable, so rows do not jump around).
 */
export function orderApps(sessions: AppSession[], routableIds: ChannelId[]): { s: AppSession; group: Group }[] {
  const set = new Set<string>(routableIds);
  const rank = (g: Group) => (g === "default" ? routableIds.length : routableIds.indexOf(g));
  return sessions
    .map((s) => ({ s, group: groupOf(s, set) }))
    .sort(
      (a, b) =>
        rank(a.group) - rank(b.group) ||
        // pinned-elsewhere apps after the ones on the Windows default
        Number(a.s.route === "otherDevice") - Number(b.s.route === "otherDevice") ||
        Number(b.s.active) - Number(a.s.active) ||
        a.s.displayName.localeCompare(b.s.displayName) ||
        a.s.pid - b.s.pid,
    );
}

/**
 * Places boxes of the given heights in one column, in order, as close as possible to their desired centres, never
 * overlapping (gap between neighbours) and never above `top`. Overlapping neighbours are merged into a block that sits
 * at the mean of its members' wishes (least-squares placement, the classic 1-D label layout).
 */
export function placeColumn(desired: number[], heights: number[], gap: number, top = 0): number[] {
  type Block = { first: number; last: number; top: number; height: number; wish: number; n: number };
  const blocks: Block[] = [];
  for (let i = 0; i < desired.length; i++) {
    const h = heights[i]!;
    let b: Block = { first: i, last: i, top: desired[i]! - h / 2, height: h, wish: desired[i]! - h / 2, n: 1 };
    // `wish` is the sum of the block-top each member would like; the block sits at its mean.
    for (;;) {
      const prev = blocks[blocks.length - 1];
      if (!prev || prev.top + prev.height + gap <= b.top) break;
      blocks.pop();
      // b's members want the block top at (their wish) - (prev.height + gap) relative to the merged top.
      const merged: Block = {
        first: prev.first,
        last: b.last,
        height: prev.height + gap + b.height,
        wish: prev.wish + (b.wish - (prev.height + gap) * b.n),
        n: prev.n + b.n,
        top: 0,
      };
      merged.top = merged.wish / merged.n;
      b = merged;
    }
    blocks.push(b);
  }
  // Nothing above `top`: push the first blocks down (and everything after them that they now overlap).
  const tops: number[] = new Array(desired.length);
  let floor = top;
  for (const b of blocks) {
    let y = Math.max(b.top, floor);
    for (let i = b.first; i <= b.last; i++) {
      tops[i] = y;
      y += heights[i]! + gap;
    }
    floor = y;
  }
  return tops;
}

/** The one cable shape: leaves and enters horizontally (like a plug), bends in the middle. */
export function sCurve(a: Point, b: Point): string {
  const dx = Math.max(24, (b.x - a.x) * 0.5);
  return `M${r(a.x)} ${r(a.y)} C${r(a.x + dx)} ${r(a.y)} ${r(b.x - dx)} ${r(b.y)} ${r(b.x)} ${r(b.y)}`;
}

/** y of an sCurve cable at parameter t (0..1). Same x(t) for every cable with the same endpoints in x. */
export function sCurveY(a: Point, b: Point, t: number): number {
  const u = 1 - t;
  return a.y * (u * u * u + 3 * u * u * t) + b.y * (3 * u * t * t + t * t * t);
}

/** Orthogonal path with rounded corners: horizontal from a to lane x, vertical to b.y, horizontal to b. */
export function busPath(a: Point, laneX: number, b: Point, radius = 10): string {
  const dy = b.y - a.y;
  if (Math.abs(dy) < 0.5) return `M${r(a.x)} ${r(a.y)} H${r(b.x)}`;
  const s = Math.sign(dy);
  const rr = Math.min(radius, Math.abs(dy) / 2, Math.abs(laneX - a.x), Math.abs(b.x - laneX));
  return [
    `M${r(a.x)} ${r(a.y)}`,
    `H${r(laneX - rr)}`,
    `Q${r(laneX)} ${r(a.y)} ${r(laneX)} ${r(a.y + s * rr)}`,
    `V${r(b.y - s * rr)}`,
    `Q${r(laneX)} ${r(b.y)} ${r(laneX + rr)} ${r(b.y)}`,
    `H${r(b.x)}`,
  ].join(" ");
}

/** A send tap: horizontal from the jack into the bus lane, turning along it (towards the output) with a round join. */
export function tapPath(a: Point, laneX: number, towardsY: number, radius = 8): string {
  const s = Math.sign(towardsY - a.y);
  if (s === 0) return `M${r(a.x)} ${r(a.y)} H${r(laneX)}`;
  return `M${r(a.x)} ${r(a.y)} H${r(laneX - radius)} Q${r(laneX)} ${r(a.y)} ${r(laneX)} ${r(a.y + s * radius)}`;
}

const r = (v: number) => Math.round(v * 10) / 10;

/** Column widths for a canvas width; below the minimum the canvas keeps its minimum and scrolls sideways. */
export const MIN_WIDTH = 760;
export function columns(width: number) {
  const w = Math.max(MIN_WIDTH, width);
  const extra = w - MIN_WIDTH;
  const srcW = Math.round(clampN(200 + extra * 0.22, 200, 320));
  const chW = Math.round(clampN(176 + extra * 0.1, 176, 236));
  const outW = Math.round(clampN(184 + extra * 0.12, 184, 260));
  const free = w - srcW - chW - outW;
  // Gutters stop growing past a comfortable cable length; a very wide window centres the canvas instead of
  // stretching every cable across it.
  const g1 = Math.round(Math.min(free * 0.5, 340)); // app cables
  const g2 = Math.round(Math.min(free - g1, 360)); // buses
  const src = { x: 0, w: srcW };
  const ch = { x: srcW + g1, w: chW };
  const out = { x: srcW + g1 + chW + g2, w: outW };
  return {
    width: srcW + g1 + chW + g2 + outW,
    src,
    ch,
    out,
    laneMon: ch.x + chW + Math.round(g2 * 0.34),
    laneStr: ch.x + chW + Math.round(g2 * 0.66),
  };
}

const SEND_ORDER: SendMix[] = ["main", "monitoring", "streaming"];

export function layoutPatch(p: PatchInput): PatchLayout {
  const cols = columns(p.width);
  const routableIds = p.channels.filter((c) => c.routable).map((c) => c.id);
  const mics = p.channels.filter((c) => c.kind === "microphone");
  const ordered = orderApps(p.sessions, routableIds);

  // ---- sources: app rows, grouped, then the microphone ----
  const apps: AppNode[] = [];
  let y = TOP;
  let prev: Group | null = null;
  for (const { s, group } of ordered) {
    if (prev !== null && group !== prev) y += GROUP_GAP;
    apps.push({
      pid: s.pid,
      group,
      x: cols.src.x,
      y,
      w: cols.src.w,
      h: APP_H,
      jack: { x: cols.src.x + cols.src.w, y: y + APP_H / 2 },
    });
    y += APP_PITCH;
    prev = group;
  }
  const appsBottom = apps.length ? y - (APP_PITCH - APP_H) : TOP;
  let mic =
    mics.length > 0
      ? (() => {
          const my = (apps.length ? appsBottom + GROUP_GAP + NODE_GAP : TOP + CH_H + NODE_GAP) + 0;
          return { x: cols.src.x, y: my, w: cols.src.w, h: SRC_H, jack: { x: cols.src.x + cols.src.w, y: my + SRC_H / 2 } };
        })()
      : null;

  // ---- channels: centred on their lane ----
  const centreOf = (g: Group) => {
    const rows = apps.filter((a) => a.group === g);
    if (!rows.length) return null;
    return (rows[0]!.y + rows[rows.length - 1]!.y + APP_H) / 2;
  };
  type Slot = { kind: "ch"; id: ChannelId; routable: boolean; h: number } | { kind: "default"; h: number };
  const slots: Slot[] = [];
  for (const c of p.channels) {
    if (c.kind === "microphone") continue;
    slots.push({ kind: "ch", id: c.id, routable: c.routable, h: CH_H });
  }
  slots.push({ kind: "default", h: OUT_H - 16 });
  for (const c of mics) slots.push({ kind: "ch", id: c.id, routable: c.routable, h: MIC_CH_H });

  const wishes: number[] = [];
  let fallback = TOP;
  for (const sl of slots) {
    let want: number | null = null;
    if (sl.kind === "default") want = centreOf("default");
    else if (mics.some((m) => m.id === sl.id)) want = mic ? mic.y + SRC_H / 2 : null;
    else want = centreOf(sl.id);
    // Empty lanes queue up behind the previous node.
    const w = want ?? fallback + sl.h / 2;
    wishes.push(w);
    fallback = Math.max(fallback, w + sl.h / 2 + NODE_GAP);
  }
  const chTops = placeColumn(wishes, slots.map((s) => s.h), NODE_GAP, TOP);

  const channels: ChannelNode[] = [];
  let defaultNode: PatchLayout["defaultNode"] = null;
  slots.forEach((sl, i) => {
    const top = chTops[i]!;
    if (sl.kind === "default") {
      defaultNode = { x: cols.ch.x, y: top, w: cols.ch.w, h: sl.h, input: { x: cols.ch.x, y: top + sl.h / 2 } };
      return;
    }
    const isMic = mics.some((m) => m.id === sl.id);
    const mixes = SEND_ORDER.filter((m) => (m === "main" ? isMic : true));
    // Sends sit in the lower part of the node, one jack per mix, spaced for 24px targets.
    const pitch = 26;
    const first = top + sl.h - 14 - (mixes.length - 1) * pitch;
    channels.push({
      id: sl.id,
      routable: sl.routable,
      x: cols.ch.x,
      y: top,
      w: cols.ch.w,
      h: sl.h,
      input: { x: cols.ch.x, y: top + (isMic ? sl.h / 2 : 30) },
      sends: mixes.map((mix, k) => ({ mix, at: { x: cols.ch.x + cols.ch.w, y: first + k * pitch } })),
    });
  });

  // The microphone source slides down to face its channel (the channel column may have pushed the mic channel below
  // it), so its cable runs flat instead of diagonally across the column.
  const micCh = channels.find((c) => mics.some((m) => m.id === c.id));
  if (mic && micCh) {
    const y = Math.max(mic.y, micCh.input.y - SRC_H / 2);
    mic = { ...mic, y, jack: { x: mic.jack.x, y: y + SRC_H / 2 } };
  }

  // ---- outputs: at the centre of their taps ----
  const tapsOf = (mix: SendMix) => channels.flatMap((c) => c.sends.filter((s) => s.mix === mix).map((s) => s.at.y));
  const mean = (v: number[]) => (v.length ? v.reduce((a, b) => a + b, 0) / v.length : TOP);
  const outIds: OutputNode["id"][] = ["monitoring", "streaming", ...(mics.length ? (["mic-out"] as const) : [])];
  const outWish = outIds.map((id) => (id === "monitoring" ? mean(tapsOf("monitoring")) : id === "streaming" ? mean(tapsOf("streaming")) : mean(tapsOf("main"))));
  const outTops = placeColumn(outWish, outIds.map(() => OUT_H), NODE_GAP, TOP);
  const outputs: OutputNode[] = outIds.map((id, i) => ({
    id,
    x: cols.out.x,
    y: outTops[i]!,
    w: cols.out.w,
    h: OUT_H,
    input: { x: cols.out.x, y: outTops[i]! + 30 },
  }));

  // ---- cables ----
  const cables: Cable[] = [];
  const chById = new Map(channels.map((c) => [c.id, c]));
  for (const a of apps) {
    if (a.group === "default") continue; // on the Windows default: nothing plugged into the mixer
    const c = chById.get(a.group);
    if (!c) continue;
    cables.push({ key: `app-${a.pid}`, kind: "app", ink: a.group, pid: a.pid, channel: a.group, from: a.jack, to: c.input, d: sCurve(a.jack, c.input) });
  }
  if (mic) {
    for (const m of mics) {
      const c = chById.get(m.id);
      if (c) cables.push({ key: `src-${m.id}`, kind: "source", ink: m.id, channel: m.id, from: mic.jack, to: c.input, d: sCurve(mic.jack, c.input) });
    }
  }
  const outBy = new Map(outputs.map((o) => [o.id, o]));
  const lanes: Record<"monitoring" | "streaming", number> = { monitoring: cols.laneMon, streaming: cols.laneStr };
  for (const mix of ["monitoring", "streaming"] as const) {
    const o = outBy.get(mix)!;
    const taps = channels.flatMap((c) => c.sends.filter((s) => s.mix === mix).map((s) => ({ c, at: s.at })));
    if (!taps.length) continue;
    const lane = lanes[mix];
    for (const t of taps) {
      cables.push({ key: `send-${t.c.id}-${mix}`, kind: "send", ink: t.c.id, channel: t.c.id, mix, from: t.at, to: { x: lane, y: o.input.y }, d: tapPath(t.at, lane, o.input.y) });
    }
    // The bus: one vertical trunk spanning every tap, drawn from both far ends towards the output (so the signal
    // travels into it), then into the output's jack.
    const ys = taps.map((t) => t.at.y);
    const lo = Math.min(...ys);
    const hi = Math.max(...ys);
    const oy = o.input.y;
    const parts: string[] = [];
    if (lo < oy) parts.push(`M${r(lane)} ${r(lo)} V${r(oy)}`);
    if (hi > oy) parts.push(`M${r(lane)} ${r(hi)} V${r(oy)}`);
    if (!parts.length) parts.push(`M${r(lane)} ${r(oy)}`);
    const d = `${parts.join(" ")} H${r(o.input.x)}`;
    cables.push({ key: `bus-${mix}`, kind: "bus", ink: mix, mix, from: { x: lane, y: lo }, to: o.input, d });
  }
  const micOut = outBy.get("mic-out");
  if (micOut) {
    for (const m of mics) {
      const c = chById.get(m.id);
      const s = c?.sends.find((x) => x.mix === "main");
      if (c && s) cables.push({ key: `send-${m.id}-main`, kind: "send", ink: m.id, channel: m.id, mix: "main", from: s.at, to: micOut.input, d: busPath(s.at, Math.max(cols.laneStr + 18, (cols.laneStr + micOut.x) / 2), micOut.input) });
    }
  }

  const bottoms = [
    ...apps.map((a) => a.y + a.h),
    mic ? mic.y + mic.h : 0,
    ...channels.map((c) => c.y + c.h),
    defaultNode ? (defaultNode as Box).y + (defaultNode as Box).h : 0,
    ...outputs.map((o) => o.y + o.h),
  ];
  return {
    width: cols.width,
    height: Math.max(...bottoms) + TOP,
    cols: { src: { ...cols.src, y: 0, h: 0 }, ch: { ...cols.ch, y: 0, h: 0 }, out: { ...cols.out, y: 0, h: 0 }, laneMon: cols.laneMon, laneStr: cols.laneStr },
    apps,
    mic,
    defaultNode,
    channels,
    outputs,
    cables,
  };
}

export type DropTarget = { kind: "channel"; id: ChannelId } | { kind: "default" } | null;

/**
 * Where a dragged app cable would land at canvas point (x, y): a routable channel node (or a generous zone around its
 * input jack), or the Windows default node. The left half of the canvas never counts, so a short accidental drag on
 * the source column snaps back.
 */
export function dropAt(l: PatchLayout, x: number, y: number, slop = JACK): DropTarget {
  const inside = (b: Box, pad: number) => x >= b.x - pad && x <= b.x + b.w + pad && y >= b.y - pad && y <= b.y + b.h + pad;
  for (const c of l.channels) {
    if (!c.routable) continue;
    if (inside(c, 6)) return { kind: "channel", id: c.id };
    if (Math.hypot(x - c.input.x, y - c.input.y) <= slop * 1.5) return { kind: "channel", id: c.id };
  }
  if (l.defaultNode && inside(l.defaultNode, 6)) return { kind: "default" };
  return null;
}

/** Which cables and nodes light up when one thing is hovered or focused. */
export type Focus = { kind: "app"; pid: number } | { kind: "channel"; id: ChannelId } | { kind: "output"; id: OutputNode["id"] } | null;

export function related(l: PatchLayout, f: Focus): Set<string> {
  const keys = new Set<string>();
  if (!f) return keys;
  if (f.kind === "app") {
    keys.add(`app-${f.pid}`);
    const a = l.apps.find((x) => x.pid === f.pid);
    if (a && a.group !== "default") keys.add(`ch-${a.group}`);
    keys.add(`node-app-${f.pid}`);
    return keys;
  }
  if (f.kind === "channel") {
    keys.add(`ch-${f.id}`);
    for (const c of l.cables) {
      if (c.channel === f.id && c.kind !== "bus") {
        keys.add(c.key);
        if (c.pid !== undefined) keys.add(`node-app-${c.pid}`);
        if (c.kind === "source") keys.add("node-mic");
        if (c.mix) {
          keys.add(c.mix === "main" ? "out-mic-out" : `out-${c.mix}`);
          if (c.mix !== "main") keys.add(`bus-${c.mix}`);
        }
      }
    }
    return keys;
  }
  keys.add(`out-${f.id}`);
  const mix: SendMix = f.id === "mic-out" ? "main" : f.id;
  if (mix !== "main") keys.add(`bus-${mix}`);
  for (const c of l.cables) {
    if (c.kind === "send" && c.mix === mix) {
      keys.add(c.key);
      if (c.channel) keys.add(`ch-${c.channel}`);
    }
  }
  return keys;
}
