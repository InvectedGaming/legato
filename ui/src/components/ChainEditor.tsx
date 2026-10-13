// The effect-chain editor for one channel: the live chain as a row of stage nodes between fixed In and Out caps,
// which can be dragged into a new order, added to with "+", and edited one at a time in the inspector below.
//
// Motion: a dragged node follows the pointer 1:1 from where it was grabbed; the others step aside (transform only,
// 200ms ease-out) and a glowing slot shows where it will land. Every structural change (drop, add, remove, a rollback,
// another client's edit) glides from the old layout to the new one (FLIP, 260ms). Keyboard moves do not animate.
// Reduced motion: nothing glides; the dragged node still follows the pointer (direct manipulation, not decoration).
// Live readouts are written to the DOM from the meter loop, never through a re-render.
import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { IconBulb, IconDots, IconGripVertical, IconPlus } from "@tabler/icons-preact";
import type { ChannelId, Meters } from "@client";
import {
  announce, announcement, catalog, chainKind, chainView, commitChain, defOf, ensureChain, inputLevel, lastRemoval,
  patchStage, rememberRemoval, rollbacks, stageMeter, stageName, undoRemoval,
} from "../lib/chainstore";
import {
  duplicateStage, insertStage, isTemp, keyParam, moveStage, newStage, numParam, numValue, orderingHints, removeStage, setStageEnabled,
  type ChainStage, type EffectDef,
} from "../lib/chains";
import { num } from "../lib/format";
import { bindMeter, onMeterFrame } from "../lib/meters";
import { grFraction } from "../lib/micchain";
import { dragThreshold, edgeSpeed, slotOf, targetIndex, type Box } from "../lib/reorder";
import { notify } from "../lib/notices";
import { channelName, eqs, interactive } from "../lib/store";
import { inkOf } from "./Apps";
import { Switch } from "./Controls";
import { EffectPicker, type PickerRequest } from "./EffectPicker";
import { useResponse } from "./EqCurve";
import { Menu, type MenuItem } from "./Menu";
import { StageInspector, fmtParam } from "./StageInspector";

type Read = (m: Meters) => number;
const reduceMotion = () => globalThis.matchMedia?.("(prefers-reduced-motion: reduce)").matches ?? false;
const MINUS = "−";
const grText = (v: number) => (v > 0.05 ? `${MINUS}${v.toFixed(1)} dB` : "0 dB");
const TEXT_MS = 120;

/** Short names for the node cards (the inspector and the picker use the catalog's full name). */
const SHORT: Record<string, string> = { denoiser: "Denoiser", gate: "Gate" };
const nodeName = (type: string) => SHORT[type] ?? stageName(type);

/** A level-driven element on the shared meter loop; the reader is followed through a ref. */
function useBar(read: Read) {
  const ref = useRef<HTMLSpanElement>(null);
  const src = useRef(read);
  src.current = read;
  useEffect(() => (ref.current ? bindMeter(ref.current, (m) => src.current(m)) : undefined), []);
  return ref;
}

function Wire({ read }: { read: Read }) {
  const ref = useBar(read);
  return (
    <span ref={ref} class="cw" aria-hidden="true">
      <span class="cw-flow" />
    </span>
  );
}

// ---------- node readouts ----------

/** Gain reduction: a bar growing from the right and its value (text throttled, holding the largest). */
function GrReadout({ ch, id, gate }: { ch: string; id: string; gate?: boolean }) {
  const bar = useBar((m) => grFraction(stageMeter(m, ch, id)?.gainReductionDb ?? 0));
  const txt = useRef<HTMLSpanElement>(null);
  const pill = useRef<HTMLSpanElement>(null);
  useEffect(() => {
    let last = 0;
    let held = 0;
    return onMeterFrame((m) => {
      const sm = stageMeter(m, ch, id);
      held = Math.max(held, sm?.gainReductionDb ?? 0);
      if (gate && pill.current) {
        const st = !sm || sm.active === false || sm.gateOpen === undefined ? "idle" : sm.gateOpen ? "open" : "closed";
        if (pill.current.dataset.state !== st) {
          pill.current.dataset.state = st;
          pill.current.textContent = st === "idle" ? "Idle" : st === "open" ? "Open" : "Closed";
        }
      }
      const now = performance.now();
      if (m && now - last < TEXT_MS) return;
      last = now;
      if (txt.current) txt.current.textContent = grText(held);
      held = 0;
    });
  }, [ch, id]);
  const row = (
    <span class={`cgr-row ${gate ? "" : "cgr-big"}`}>
      <span ref={bar} class="cgr" aria-hidden="true" />
      <span ref={txt} class="cgr-value num">0 dB</span>
    </span>
  );
  if (!gate) return row;
  return (
    <span class="cgate">
      <span ref={pill} class="cgate-pill" data-state="idle">Idle</span>
      {row}
    </span>
  );
}

function LevelReadout({ ch, id, label }: { ch: string; id: string; label: string }) {
  const ref = useBar((m) => stageMeter(m, ch, id)?.out ?? 0);
  return (
    <span ref={ref} class="clevel" role="img" aria-label={label}>
      <span class="clevel-fill" />
    </span>
  );
}

function SlopeGlyph({ value, min, max, low }: { value: number; min: number; max: number; low: boolean }) {
  // Schematic only: the knee sits at the cutoff on a log axis over the parameter's own range.
  const t = min > 0 && max > min ? (Math.log(value) - Math.log(min)) / (Math.log(max) - Math.log(min)) : 0.5;
  const k = 14 + Math.max(0, Math.min(1, t)) * 72;
  const d = low
    ? `M0 7 L ${(k - 8).toFixed(1)} 7 C ${(k + 2).toFixed(1)} 7, ${(k + 6).toFixed(1)} 9, ${(k + 16).toFixed(1)} 27`
    : `M${(k - 16).toFixed(1)} 27 C ${(k - 6).toFixed(1)} 9, ${(k - 2).toFixed(1)} 7, ${(k + 8).toFixed(1)} 7 L 100 7`;
  return (
    <svg class="cglyph" viewBox="0 0 100 28" preserveAspectRatio="none" aria-hidden="true">
      <path class="cglyph-line" d={d} />
    </svg>
  );
}

function EqGlyph({ ch }: { ch: ChannelId }) {
  const q = eqs.value.find((e) => e.channel === ch);
  const res = useResponse(ch, q, 48);
  const pts = res?.points ?? [];
  let d = "M0 14 L100 14";
  if (pts.length > 1) {
    const lo = Math.log(pts[0]!.frequency);
    const hi = Math.log(pts[pts.length - 1]!.frequency);
    const span = 12; // display range only: +-12 dB fills the glyph
    d = pts
      .map((p, i) => {
        const x = ((Math.log(p.frequency) - lo) / (hi - lo)) * 100;
        const y = 14 - (Math.max(-span, Math.min(span, p.gainDb)) / span) * 11;
        return `${i ? "L" : "M"}${x.toFixed(1)} ${y.toFixed(1)}`;
      })
      .join(" ");
  }
  return (
    <svg class="cglyph" viewBox="0 0 100 28" preserveAspectRatio="none" aria-hidden="true">
      <path class="cglyph-axis" d="M0 14 L100 14" />
      <path class="cglyph-line" d={d} />
    </svg>
  );
}

/** The "+" on the wire before a node. At module scope so it keeps its element (the picker anchors to it). */
function AddSlot({ at, open, disabled, onOpen }: { at: number; open: boolean; disabled: boolean; onOpen: (at: number, anchor: HTMLElement) => void }) {
  return (
    <button
      type="button"
      class="cn-add-btn cn-add-mid"
      aria-label={`Add an effect before stage ${at + 1}`}
      title="Add an effect here"
      aria-haspopup="menu"
      aria-expanded={open ? "true" : "false"}
      disabled={disabled}
      onClick={(e) => onOpen(at, e.currentTarget as HTMLElement)}
    >
      <IconPlus size={12} stroke={2.25} aria-hidden="true" />
    </button>
  );
}

function Passthrough() {
  return (
    <svg class="cglyph cglyph-pass" viewBox="0 0 100 28" preserveAspectRatio="none" aria-hidden="true">
      <path class="cglyph-axis" d="M0 14 L100 14" />
    </svg>
  );
}

function NodeLive({ ch, stage, firstEq }: { ch: ChannelId; stage: ChainStage; firstEq: boolean }) {
  const name = stageName(stage.type);
  switch (stage.type) {
    case "gate":
    case "expander":
      return <GrReadout ch={ch} id={stage.id} gate />;
    case "compressor":
    case "limiter":
    case "deEsser":
      return <GrReadout ch={ch} id={stage.id} />;
    case "highPass":
    case "lowPass": {
      const p = keyParam(defOf(stage.type));
      if (!p) return <LevelReadout ch={ch} id={stage.id} label={`Level after ${name}`} />;
      const np = numParam(p);
      return <SlopeGlyph value={numValue(stage, p)} min={np.min} max={np.max} low={stage.type === "lowPass"} />;
    }
    case "eq":
      if (firstEq) return <EqGlyph ch={ch} />;
      return <LevelReadout ch={ch} id={stage.id} label={`Level after ${name}`} />;
    default:
      return <LevelReadout ch={ch} id={stage.id} label={`Level after ${name}`} />;
  }
}

function NodeFoot({ ch, stage, firstEq }: { ch: ChannelId; stage: ChainStage; firstEq: boolean }) {
  if (!stage.enabled) return <span class="cname-text">Bypassed</span>;
  if (stage.type === "eq" && firstEq) {
    const q = eqs.value.find((e) => e.channel === ch);
    return <span class="cname-text">{q?.presetName ?? "Custom"}{q?.modified ? " (edited)" : ""}</span>;
  }
  const p = keyParam(defOf(stage.type));
  if (!p) return <span class="cname-text">On</span>;
  return (
    <>
      <span class="cfoot-label">{p.label}</span>
      <span class="cfoot-val">{fmtParam(p, numValue(stage, p))}</span>
    </>
  );
}

// ---------- the editor ----------

interface Drag {
  pointerId: number;
  pointerType: string;
  key: string;
  from: number;
  to: number;
  /** pointer at press, in rail coordinates */
  sx: number;
  sy: number;
  cx: number;
  cy: number;
  started: boolean;
  slots: Box[];
  els: HTMLElement[];
  card: HTMLElement;
  horizontal: boolean;
  raf: number;
}

/** Soft limit on the cross axis of a row: the card follows, with more resistance the further it goes. */
const rubber = (d: number, dim = 40) => (d * dim * 0.55) / (dim + 0.55 * Math.abs(d));

export function ChainEditor({ ch }: { ch: ChannelId }) {
  const view = chainView(ch);
  const cat = catalog.value;
  const live = interactive.value;
  const kind = chainKind(ch);
  const [selKey, setSelKey] = useState<string | null>(null);
  const [picker, setPicker] = useState<PickerRequest | null>(null);
  const rail = useRef<HTMLOListElement>(null);
  const scroller = useRef<HTMLDivElement>(null);
  const drag = useRef<Drag | null>(null);
  const dropEl = useRef<HTMLDivElement>(null);
  const swallowClick = useRef(false);

  // Stable keys: a stage keeps its key when the server swaps our local id for its own (same place, same type).
  const keyOf = useRef(new Map<string, string>());
  const prevStages = useRef<{ id: string; type: string; key: string }[]>([]);
  const stages = view?.stages ?? [];
  const keys = stages.map((s, i) => {
    const known = keyOf.current.get(s.id);
    if (known) return known;
    const prev = prevStages.current[i];
    const k = prev && isTemp(prev.id) && !isTemp(s.id) && prev.type === s.type ? prev.key : s.id;
    keyOf.current.set(s.id, k);
    return k;
  });
  const keyList = keys.join("|");

  // FLIP bookkeeping
  const lastRects = useRef(new Map<string, DOMRect>());
  const flipFrom = useRef<Map<string, DOMRect> | null>(null);
  const noFlip = useRef(false);
  const prevKeys = useRef<string>("");
  const newKeys = useRef(new Set<string>());
  const focusAfter = useRef<string | null>(null);

  useEffect(() => void ensureChain(ch), [ch]);
  // a different channel: forget layout memory so nothing glides across channels
  useEffect(() => {
    lastRects.current.clear();
    prevKeys.current = "";
    setSelKey(null);
  }, [ch]);

  // Which keys are new this render (enter motion), before layout runs.
  if (keyList !== prevKeys.current && prevKeys.current) {
    const before = new Set(prevKeys.current.split("|"));
    newKeys.current = new Set(keys.filter((k) => !before.has(k)));
  } else if (keyList !== prevKeys.current) {
    newKeys.current = new Set();
  }

  useLayoutEffect(() => {
    const ol = rail.current;
    if (!ol) return;
    if (drag.current?.started) {
      // Something changed the chain under a drag (another client, a rollback): the slots are stale, so let go.
      if (keyList !== prevKeys.current) cancelDrag();
      else return;
    }
    const items = [...ol.querySelectorAll<HTMLElement>(":scope > li[data-key]")];
    const changed = keyList !== prevKeys.current;
    const first = flipFrom.current ?? lastRects.current;
    flipFrom.current = null;
    const animate = changed && prevKeys.current !== "" && !noFlip.current && !reduceMotion();
    noFlip.current = false;
    const now = new Map<string, DOMRect>();
    for (const el of items) {
      el.style.transition = "";
      el.style.transform = "";
      now.set(el.dataset.key!, el.getBoundingClientRect());
    }
    if (animate) {
      for (const el of items) {
        const a = first.get(el.dataset.key!);
        const b = now.get(el.dataset.key!)!;
        if (!a) continue;
        const dx = a.left - b.left;
        const dy = a.top - b.top;
        if (Math.abs(dx) < 0.5 && Math.abs(dy) < 0.5) continue;
        el.style.transition = "none";
        el.style.transform = `translate(${dx}px, ${dy}px)`;
      }
      void ol.offsetWidth; // commit the inverted positions before playing
      for (const el of items) {
        if (!el.style.transform) continue;
        el.style.transition = `transform var(--dur-move) var(--ease-out)`;
        el.style.transform = "";
      }
    }
    lastRects.current = now;
    prevKeys.current = keyList;
    prevStages.current = stages.map((s, i) => ({ id: s.id, type: s.type, key: keys[i]! }));
    if (focusAfter.current) {
      const k = focusAfter.current;
      focusAfter.current = null;
      ol.querySelector<HTMLElement>(`li[data-key="${CSS.escape(k)}"] .cn-handle`)?.focus({ preventScroll: false });
    }
  });

  // A failed edit was put back: let it glide back like any other change (the default), nothing extra to do.
  void rollbacks.value;

  // Connection lost mid-drag: put the node back and say so.
  useEffect(() => {
    if (!live && drag.current?.started) cancelDrag(true);
  }, [live]);

  // Undo with Ctrl+Z (or Cmd+Z) anywhere in the editor.
  const onRootKey = (e: KeyboardEvent) => {
    if ((e.ctrlKey || e.metaKey) && !e.shiftKey && e.key.toLowerCase() === "z" && lastRemoval.value) {
      const t = e.target as HTMLElement;
      if (t.closest("input, textarea, select")) return;
      e.preventDefault();
      undoRemoval();
    }
  };

  if (!view) {
    return <p class="empty">{cat === null && !live ? "Not connected." : `Loading the ${channelName(ch)} effects…`}</p>;
  }

  const maxStages = view.maxStages;
  const firstEqId = stages.find((s) => s.type === "eq")?.id ?? null;
  const hints = orderingHints(stages);
  const selIndexRaw = selKey ? keys.indexOf(selKey) : -1;
  const selIndex = selIndexRaw >= 0 ? selIndexRaw : stages.length ? 0 : -1;
  const sel = selIndex >= 0 ? stages[selIndex]! : null;
  const inLevel: Read = (m) => inputLevel(m, ch);
  const chainOn = view.enabled;

  // ---------- edits ----------

  const commit = (next: ChainStage[], what: string) => commitChain(ch, view.enabled, next, what);

  const moveTo = (from: number, to: number, how: "drag" | "key" | "menu") => {
    const s = stages[from];
    if (!s) return;
    const name = stageName(s.type);
    if (to < 0 || to >= stages.length) {
      announce(to < 0 ? `${name} is already first.` : `${name} is already last.`);
      return;
    }
    if (how === "key") {
      noFlip.current = true;
      focusAfter.current = keys[from]!;
    }
    void commit(moveStage(stages, from, to), `Move ${name}`);
    announce(`${name} moved to position ${to + 1} of ${stages.length}.`);
  };

  const remove = (i: number) => {
    const s = stages[i];
    if (!s) return;
    const name = stageName(s.type);
    const { stages: next, removed } = removeStage(stages, s.id);
    if (!removed) return;
    // Focus and selection go to the neighbour that takes its place (or the one before, or the add button).
    const neighbour = keys[i + 1] ?? keys[i - 1] ?? null;
    if (selKey === keys[i] || selIndexRaw < 0) setSelKey(neighbour);
    focusAfter.current = neighbour;
    if (!neighbour) requestAnimationFrame(() => rail.current?.querySelector<HTMLElement>(".cn-add-end .cn-add-btn")?.focus());
    void commit(next, `Remove ${name}`);
    const id = notify({ tone: "info", title: `${name} removed`, body: "Ctrl+Z also brings it back.", action: { label: "Undo", run: undoRemoval }, ms: 8000 });
    rememberRemoval(ch, removed, id);
    announce(`${name} removed. Press Control Z to undo.`);
  };

  const duplicate = (i: number) => {
    const s = stages[i];
    if (!s) return;
    const def = defOf(s.type);
    const name = stageName(s.type);
    if (def?.singleton) {
      notify({ tone: "info", title: `Only one ${name}`, body: "This effect can be in a chain once." });
      return;
    }
    if (stages.length >= maxStages) {
      notify({ tone: "info", title: "The chain is full", body: `${maxStages} stages at most. Remove one first.` });
      return;
    }
    const next = duplicateStage(stages, s.id);
    const copy = next[i + 1]!;
    keyOf.current.set(copy.id, copy.id);
    setSelKey(copy.id);
    focusAfter.current = copy.id;
    void commit(next, `Duplicate ${name}`);
    announce(`${name} duplicated at position ${i + 2}.`);
  };

  const add = (def: EffectDef, at: number) => {
    const s = newStage(def);
    keyOf.current.set(s.id, s.id);
    setSelKey(s.id);
    focusAfter.current = s.id;
    void commit(insertStage(stages, at, s), `Add ${def.name}`);
    announce(`${def.name} added at position ${Math.min(at, stages.length) + 1}.`);
  };

  const toggle = (i: number, on: boolean) => {
    const s = stages[i];
    if (!s) return;
    if (isTemp(s.id)) void commit(setStageEnabled(stages, s.id, on), on ? "Turn on" : "Bypass");
    else void patchStage(ch, s.id, { enabled: on });
  };

  // ---------- drag ----------

  const railBox = () => rail.current!.getBoundingClientRect();
  const itemEls = () => [...rail.current!.querySelectorAll<HTMLElement>(":scope > li.cn-stage")];

  function placeDrop(d: Drag) {
    const el = dropEl.current;
    const s = d.slots[d.to];
    if (!el || !s) return;
    el.style.width = `${s.w}px`;
    el.style.height = `${s.h}px`;
    el.style.transform = `translate(${s.x}px, ${s.y}px)`;
  }

  function update(d: Drag) {
    const r = railBox();
    const px = d.cx - r.left;
    const py = d.cy - r.top;
    let dx = px - d.sx;
    let dy = py - d.sy;
    if (d.horizontal) dy = rubber(dy);
    else dx = rubber(dx);
    const me = d.els[d.from]!;
    me.style.transform = `translate(${dx}px, ${dy}px)`;
    const home = d.slots[d.from]!;
    const to = targetIndex(d.slots, { x: home.x + dx, y: home.y + dy, w: home.w, h: home.h });
    if (to !== d.to) {
      d.to = to;
      d.els.forEach((el, i) => {
        if (i === d.from) return;
        const s = slotOf(i, d.from, to);
        const a = d.slots[i]!;
        const b = d.slots[s]!;
        el.style.transform = s === i ? "" : `translate(${b.x - a.x}px, ${b.y - a.y}px)`;
      });
      placeDrop(d);
    }
  }

  function autoScroll() {
    const d = drag.current;
    if (!d?.started) return;
    const sc = scroller.current;
    let moved = false;
    if (sc && sc.scrollWidth > sc.clientWidth + 1) {
      const r = sc.getBoundingClientRect();
      const v = edgeSpeed(d.cx, r.left, r.right);
      if (v) {
        const before = sc.scrollLeft;
        sc.scrollLeft += v;
        moved = sc.scrollLeft !== before;
      }
    }
    if (!d.horizontal) {
      const v = edgeSpeed(d.cy, 0, innerHeight);
      if (v) {
        const before = scrollY;
        scrollBy(0, v);
        moved = moved || scrollY !== before;
      }
    }
    if (moved) update(d);
    d.raf = requestAnimationFrame(autoScroll);
  }

  function start(d: Drag) {
    d.started = true;
    const r = railBox();
    d.els = itemEls();
    d.slots = d.els.map((el) => {
      const b = el.getBoundingClientRect();
      return { x: b.left - r.left, y: b.top - r.top, w: b.width, h: b.height };
    });
    const ys = d.slots.map((s) => s.y);
    d.horizontal = d.slots.length < 2 || Math.max(...ys) - Math.min(...ys) < 4;
    try {
      d.card.setPointerCapture(d.pointerId);
    } catch {
      /* the pointer already went away */
    }
    rail.current!.dataset.dragging = "";
    d.els[d.from]!.dataset.lifted = "";
    placeDrop(d);
    dropEl.current?.setAttribute("data-on", "");
    setPicker(null);
    d.raf = requestAnimationFrame(autoScroll);
    announce(`Moving ${stageName(stages[d.from]!.type)}. Escape cancels.`);
  }

  function endDragDom(d: Drag, glideBack: boolean) {
    cancelAnimationFrame(d.raf);
    const ol = rail.current;
    if (ol) {
      delete ol.dataset.dragging;
      ol.dataset.settling = "";
      setTimeout(() => ol && delete ol.dataset.settling, 300);
    }
    dropEl.current?.removeAttribute("data-on");
    const me = d.els[d.from];
    if (me) delete me.dataset.lifted;
    if (glideBack) {
      for (const el of d.els) {
        el.style.transition = reduceMotion() ? "none" : "transform var(--dur-base) var(--ease-out)";
        el.style.transform = "";
      }
    }
    removeListeners();
    drag.current = null;
  }

  function cancelDrag(lostLink = false) {
    const d = drag.current;
    if (!d) return;
    if (!d.started) {
      removeListeners();
      drag.current = null;
      return;
    }
    endDragDom(d, true);
    if (lostLink) {
      notify({ tone: "error", title: "Move not sent", body: "The connection to the mixer dropped. The chain is unchanged." });
      announce("Connection lost. The move was cancelled.");
    } else announce("Move cancelled.");
  }

  function drop() {
    const d = drag.current;
    if (!d) return;
    if (!d.started) {
      removeListeners();
      drag.current = null;
      return;
    }
    swallowClick.current = true;
    setTimeout(() => (swallowClick.current = false), 0);
    if (!interactive.peek()) {
      cancelDrag(true);
      return;
    }
    if (d.to === d.from) {
      endDragDom(d, true);
      announce(`${stageName(stages[d.from]!.type)} left where it was.`);
      return;
    }
    // FLIP from where things are on screen right now (the dragged node under the pointer, the others aside).
    const rects = new Map<string, DOMRect>();
    for (const el of rail.current!.querySelectorAll<HTMLElement>(":scope > li[data-key]")) rects.set(el.dataset.key!, el.getBoundingClientRect());
    flipFrom.current = rects;
    const { from, to } = d;
    endDragDom(d, false);
    moveTo(from, to, "drag");
  }

  const onMove = (e: PointerEvent) => {
    const d = drag.current;
    if (!d || e.pointerId !== d.pointerId) return;
    d.cx = e.clientX;
    d.cy = e.clientY;
    if (!d.started) {
      const r = railBox();
      if (Math.hypot(e.clientX - r.left - d.sx, e.clientY - r.top - d.sy) < dragThreshold(d.pointerType)) return;
      start(d);
    }
    e.preventDefault();
    update(d);
  };
  const onUp = (e: PointerEvent) => {
    if (drag.current && e.pointerId === drag.current.pointerId) drop();
  };
  const onCancel = (e: PointerEvent) => {
    if (drag.current && e.pointerId === drag.current.pointerId) cancelDrag();
  };
  const onKey = (e: KeyboardEvent) => {
    if (e.key === "Escape" && drag.current?.started) {
      e.preventDefault();
      e.stopPropagation();
      cancelDrag();
    }
  };
  const listeners = useRef({ onMove, onUp, onCancel, onKey });
  listeners.current = { onMove, onUp, onCancel, onKey };
  const bound = useRef({
    move: (e: PointerEvent) => listeners.current.onMove(e),
    up: (e: PointerEvent) => listeners.current.onUp(e),
    cancel: (e: PointerEvent) => listeners.current.onCancel(e),
    key: (e: KeyboardEvent) => listeners.current.onKey(e),
  });
  function addListeners() {
    const b = bound.current;
    addEventListener("pointermove", b.move, { passive: false });
    addEventListener("pointerup", b.up);
    addEventListener("pointercancel", b.cancel);
    addEventListener("keydown", b.key, true);
  }
  function removeListeners() {
    const b = bound.current;
    removeEventListener("pointermove", b.move);
    removeEventListener("pointerup", b.up);
    removeEventListener("pointercancel", b.cancel);
    removeEventListener("keydown", b.key, true);
  }
  useEffect(() => () => {
    if (drag.current) cancelAnimationFrame(drag.current.raf);
    removeListeners();
  }, []);

  const onPointerDown = (e: PointerEvent, i: number) => {
    if (e.button !== 0 || drag.current || !live) return;
    const t = e.target as HTMLElement;
    if (t.closest(".switch, .cn-menu, .cn-add-btn")) return;
    // Touch scrolls the rail from the card; it drags from the grip only (which takes no touch gestures).
    if (e.pointerType !== "mouse" && !t.closest(".cn-grip")) return;
    const r = railBox();
    drag.current = {
      pointerId: e.pointerId,
      pointerType: e.pointerType,
      key: keys[i]!,
      from: i,
      to: i,
      sx: e.clientX - r.left,
      sy: e.clientY - r.top,
      cx: e.clientX,
      cy: e.clientY,
      started: false,
      slots: [],
      els: [],
      card: e.currentTarget as HTMLElement,
      horizontal: true,
      raf: 0,
    };
    addListeners();
  };

  // ---------- render ----------

  const openPicker = (at: number, anchor: HTMLElement) => setPicker((p) => (p && p.anchor === anchor ? null : { at, anchor }));

  const wireInto = (i: number): Read => (m) => {
    if (!chainOn || i === 0) return inLevel(m);
    const prev = stages[i - 1];
    const here = stages[i];
    const pm = prev ? stageMeter(m, ch, prev.id) : null;
    const hm = here ? stageMeter(m, ch, here.id) : null;
    return pm?.out ?? hm?.in ?? inLevel(m);
  };
  const outLevel: Read = (m) => {
    if (!chainOn || stages.length === 0) return inLevel(m);
    const last = stages[stages.length - 1]!;
    return stageMeter(m, ch, last.id)?.out ?? inLevel(m);
  };

  // Two stages of one type read as Compressor 1 and Compressor 2, so they are told apart without hovering.
  const nth = (i: number) => {
    const t = stages[i]!.type;
    const same = stages.filter((x) => x.type === t).length;
    return same > 1 ? ` ${stages.slice(0, i + 1).filter((x) => x.type === t).length}` : "";
  };
  const node = (s: ChainStage, i: number) => {
    const key = keys[i]!;
    const name = nodeName(s.type);
    const def = defOf(s.type);
    const bypass = !s.enabled || !chainOn;
    const firstEq = s.id === firstEqId;
    const items: MenuItem[] = [
      { label: "Edit", onSelect: () => setSelKey(key) },
      { label: s.enabled ? "Bypass" : "Turn on", onSelect: () => toggle(i, !s.enabled), disabled: !live },
      { kind: "separator" },
      { label: "Move earlier", hint: "Alt+←", onSelect: () => moveTo(i, i - 1, "menu"), disabled: !live || i === 0 },
      { label: "Move later", hint: "Alt+→", onSelect: () => moveTo(i, i + 1, "menu"), disabled: !live || i === stages.length - 1 },
      { label: "Duplicate", onSelect: () => duplicate(i), disabled: !live || !!def?.singleton || stages.length >= maxStages },
      { kind: "separator" },
      { label: "Remove", hint: "Del", tone: "danger", onSelect: () => remove(i), disabled: !live },
    ];
    return (
      <li
        key={key}
        data-key={key}
        class={`cn cn-stage ${newKeys.current.has(key) ? "cn-new" : ""}`}
        data-type={s.type}
        data-off={bypass ? "" : undefined}
        data-selected={key === keys[selIndex] ? "" : undefined}
      >
        <Wire read={wireInto(i)} />
        <AddSlot at={i} open={picker?.at === i} disabled={!live} onOpen={openPicker} />
        <div class="cn-card" onPointerDown={(e) => onPointerDown(e, i)}>
          <div class="cn-head">
            <span class="cn-grip" aria-hidden="true" title="Drag to move">
              <IconGripVertical size={14} stroke={1.75} />
            </span>
            <button
              type="button"
              class="cn-handle"
              aria-label={`${stageName(s.type)}, stage ${i + 1} of ${stages.length}${s.enabled ? "" : ", bypassed"}`}
              aria-describedby="chain-keys"
              aria-current={key === keys[selIndex] ? "true" : undefined}
              aria-keyshortcuts="Alt+ArrowLeft Alt+ArrowRight Delete"
              title={stageName(s.type)}
              onClick={() => {
                if (swallowClick.current) return;
                setSelKey(key);
              }}
              onKeyDown={(e) => {
                const back = e.key === "ArrowLeft" || e.key === "ArrowUp";
                const fwd = e.key === "ArrowRight" || e.key === "ArrowDown";
                if (e.altKey && (back || fwd)) {
                  e.preventDefault();
                  if (live) moveTo(i, back ? i - 1 : i + 1, "key");
                } else if ((e.key === "Delete" || e.key === "Backspace") && !e.altKey && !e.ctrlKey && !e.metaKey) {
                  e.preventDefault();
                  if (live) remove(i);
                }
              }}
            >
              <span class="cn-name">{name}{nth(i)}</span>
            </button>
            <Switch size="sm" hideLabel label={`${name} on`} checked={s.enabled} disabled={!live} onChange={(v) => toggle(i, v)} />
          </div>
          <div class="cn-live">{bypass ? <Passthrough /> : <NodeLive ch={ch} stage={s} firstEq={firstEq} />}</div>
          <div class="cn-foot-row">
            <div class="cn-foot num">
              <NodeFoot ch={ch} stage={s} firstEq={firstEq} />
            </div>
            <Menu class="icon-btn cn-menu" label={`${name} options`} trigger={<IconDots size={16} stroke={2} aria-hidden="true" />} items={items} align="end" />
          </div>
        </div>
      </li>
    );
  };

  const latency = view.latencyMs;
  return (
    <div class="fx" onKeyDown={onRootKey} style={{ "--ink": inkOf(ch) }}>
      <div class="mic-bar fx-bar">
        <Switch
          label={`${channelName(ch)} effects`}
          checked={chainOn}
          disabled={!live}
          onChange={(v) => void commitChain(ch, v, stages, v ? "Turn effects on" : "Turn effects off")}
        />
        <span class="mic-bar-note">
          {chainOn ? (
            <>Adds <b class="num">{num(latency, "ms", 1)}</b>{view.pending ? " (saving)" : ""}.</>
          ) : (
            `Off: ${channelName(ch)} passes through untouched. Stages and settings are kept.`
          )}
        </span>
        <span class={`fx-count num ${stages.length >= maxStages ? "is-full" : ""}`} title="Stages in this chain, and the most it can hold">
          {stages.length}/{maxStages}
          <span class="fx-count-word"> stages</span>
        </span>
      </div>

      <p id="chain-keys" class="sr-only">
        Alt plus arrow keys move the stage, Delete removes it, Enter opens its settings. With a mouse, drag the stage; on a touch screen, drag its grip.
      </p>

      <div ref={scroller} class="chain chain-edit" data-chain-off={chainOn ? undefined : ""}>
        <div class="chain-track">
        <ol ref={rail} class="chain-rail" aria-label={`${channelName(ch)} effect chain, in processing order`}>
          <InCap ch={ch} />
          {stages.map((s, i) => node(s, i))}
          <li class="cn cn-add-end" data-key="__add">
            <Wire read={outLevel} />
            <button
              type="button"
              class="cn-add-btn cn-add-card"
              aria-haspopup="menu"
              aria-expanded={picker?.at === stages.length ? "true" : "false"}
              disabled={!live}
              onClick={(e) => openPicker(stages.length, e.currentTarget as HTMLElement)}
            >
              <IconPlus size={16} stroke={2} aria-hidden="true" />
              <span>{stages.length ? "Add effect" : "Add the first effect"}</span>
            </button>
          </li>
          <OutCap read={outLevel} />
        </ol>
        <div ref={dropEl} class="chain-drop" aria-hidden="true" />
        </div>
      </div>

      {hints.length > 0 && (
        <ul class="fx-hints" aria-label="Ordering hints">
          {hints.map((h) => {
            const i = stages.findIndex((s) => s.id === h.stageId);
            return (
              <li key={h.stageId + h.text} class="fx-hint">
                <IconBulb size={15} stroke={1.75} aria-hidden="true" />
                <span>{h.text}</span>
                <button type="button" class="btn btn-quiet btn-sm" disabled={!live} onClick={() => moveTo(i, Math.min(h.suggestIndex, stages.length - 1), "menu")}>
                  {h.action}
                </button>
              </li>
            );
          })}
        </ul>
      )}

      {sel ? (
        <StageInspector
          key={keys[selIndex]}
          ch={ch}
          stage={sel}
          index={selIndex}
          count={stages.length}
          live={live}
          isFirstEq={sel.id === firstEqId}
          hint={null}
          onToggle={(v) => toggle(selIndex, v)}
          onDuplicate={() => duplicate(selIndex)}
          onRemove={() => remove(selIndex)}
          onMove={(to) => moveTo(selIndex, to, "menu")}
        />
      ) : (
        <p class="insp-empty">No effects on {channelName(ch)} yet. Use Add the first effect: the audio passes through the effects from left to right.</p>
      )}

      <EffectPicker
        req={picker}
        catalog={cat}
        stages={stages}
        kind={kind}
        maxStages={maxStages}
        onPick={add}
        onClose={() => setPicker(null)}
      />
    </div>
  );
}

function InCap({ ch }: { ch: ChannelId }) {
  const ref = useBar((m) => inputLevel(m, ch));
  const label = ch === "mic" ? "Mic" : "In";
  return (
    <li class="cn cn-term cn-in" data-key="__in">
      <div class="cn-card">
        <span class="cn-name">{label}</span>
        <span ref={ref} class="cterm-meter" role="img" aria-label={`${channelName(ch)} level as it arrives`}>
          <span class="cterm-fill" />
        </span>
      </div>
    </li>
  );
}

function OutCap({ read }: { read: Read }) {
  const src = useRef(read);
  src.current = read;
  const ref = useBar((m) => src.current(m));
  return (
    <li class="cn cn-term cn-out" data-key="__out">
      <Wire read={(m) => src.current(m)} />
      <div class="cn-card">
        <span class="cn-name">Out</span>
        <span ref={ref} class="cterm-meter" role="img" aria-label="Level at the end of the chain">
          <span class="cterm-fill" />
        </span>
      </div>
    </li>
  );
}

/** The one polite live region for the editor's announcements. */
export function ChainAnnouncer() {
  return (
    <p class="sr-only" aria-live="polite" aria-atomic="true">
      {announcement.value}
    </p>
  );
}
