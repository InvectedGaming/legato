import { useEffect, useMemo, useRef, useState } from "preact/hooks";
import type { AppSession, Channel, ChannelId, Meters } from "@client";
import { IconAlertTriangle, IconDots, IconList, IconMicrophone, IconPlayerPlayFilled, IconRefresh, IconTestPipe } from "@tabler/icons-preact";
import { resetApp, routeApp } from "../lib/commands";
import { canRouteApps, routeBlockedReason } from "../lib/gating";
import { latestMeters, onMeterFrame } from "../lib/meters";
import { dropAt, layoutPatch, related, sCurve, type Cable, type DropTarget, type Focus, type PatchLayout, type Point } from "../lib/patch";
import { caps, channelName, channels, devices, interactive, master, refreshSessions, routingSimulated, sessions } from "../lib/store";
import { openPanel } from "../lib/view";
import { inkOf, routeMenuItems } from "./Apps";
import { ChannelIcon } from "./ChannelIcon";
import { Menu } from "./Menu";
import { Meter } from "./Meter";

type MeterKey = Exclude<keyof Meters, "micProcessing" | "stages" | "sends" | "clip">;
const COL_HEAD = 30; // column labels above the canvas
const reduceMotion = () => globalThis.matchMedia?.("(prefers-reduced-motion: reduce)").matches ?? false;

/** Which meter lights a cable, or null when no signal can be on it (muted, app not playing). */
function meterOf(c: Cable, s: Map<number, AppSession>, ch: Map<ChannelId, Channel>, mutedMix: (m: "monitoring" | "streaming") => boolean): MeterKey | null {
  if (c.kind === "app") return s.get(c.pid!)?.active ? (c.channel as MeterKey) : null;
  if (c.kind === "source") return "mic";
  if (c.kind === "bus") return mutedMix(c.mix as "monitoring" | "streaming") ? null : (c.mix as MeterKey);
  const x = ch.get(c.channel!);
  if (!x) return null;
  if (c.mix === "main") return x.main?.muted ? null : "micOut";
  const f = c.mix === "monitoring" ? x.monitoring : x.streaming;
  if (f.muted || (x.main?.muted ?? false)) return null;
  return c.channel as MeterKey;
}

function isMuted(c: Cable, ch: Map<ChannelId, Channel>, mutedMix: (m: "monitoring" | "streaming") => boolean): boolean {
  if (c.kind === "bus") return mutedMix(c.mix as "monitoring" | "streaming");
  if (c.kind !== "send") return false;
  const x = ch.get(c.channel!);
  if (!x) return false;
  if (c.mix === "main") return x.main?.muted ?? false;
  return (c.mix === "monitoring" ? x.monitoring : x.streaming).muted;
}

/**
 * The signal loop: one rAF loop writes `--lvl` (0..1) and `--flow` (dash offset) on one SVG group per meter key. No
 * component renders; nothing runs while the tab is hidden (rAF pauses) or once every level has fallen back to zero.
 * Under prefers-reduced-motion the light still follows the level but nothing travels along the cables.
 */
function useSignalLoop(svg: { current: SVGSVGElement | null }, deps: unknown[]) {
  useEffect(() => {
    const el = svg.current;
    if (!el) return;
    const groups = [...el.querySelectorAll<SVGGElement>("g[data-meter]")];
    const state = new Map<SVGGElement, { lvl: number; flow: number; key: MeterKey }>();
    for (const g of groups) state.set(g, { lvl: 0, flow: 0, key: g.dataset.meter as MeterKey });
    let raf = 0;
    let last = 0;
    const frame = (now: number) => {
      raf = 0;
      const dt = last ? Math.min(0.1, (now - last) / 1000) : 0.016;
      last = now;
      const m = latestMeters();
      const still = reduceMotion();
      let moving = false;
      for (const [g, st] of state) {
        const target = m ? Math.min(1, Math.max(0, Number(m[st.key]) || 0)) : 0;
        // Meter ballistics like the strips: rise at once, fall 1.6 full scales per second.
        const lvl = target >= st.lvl ? target : Math.max(target, st.lvl - 1.6 * dt);
        if (Math.abs(lvl - st.lvl) > 0.002 || (lvl === 0 && st.lvl !== 0)) {
          g.style.setProperty("--lvl", lvl.toFixed(3));
          st.lvl = lvl;
        }
        if (!still && lvl > 0.01) {
          st.flow = (st.flow - (18 + 150 * lvl) * dt) % 1000;
          g.style.setProperty("--flow", st.flow.toFixed(1));
        }
        if (lvl > 0.002) moving = true;
      }
      if (moving && document.visibilityState === "visible") raf = requestAnimationFrame(frame);
      else last = 0;
    };
    const kick = () => {
      if (!raf && document.visibilityState === "visible") raf = requestAnimationFrame(frame);
    };
    const off = onMeterFrame(kick);
    document.addEventListener("visibilitychange", kick);
    kick();
    return () => {
      off();
      document.removeEventListener("visibilitychange", kick);
      if (raf) cancelAnimationFrame(raf);
    };
  }, deps);
}

/** `held`: released on a target; the live cable stays plugged there until the API reports the new route (or fails). */
type Drag = { pid: number; id: number; from: Point; start: Point; moved: boolean; over: DropTarget; held?: boolean };
const HOLD_MAX_MS = 1500; // a held cable gives up and lets the API state show after this long
const LEAVE_MS = 70; // pointer moving between neighbouring nodes: keep the highlight instead of flashing everything back

export function PatchBay() {
  const wrap = useRef<HTMLDivElement>(null);
  const canvas = useRef<HTMLDivElement>(null);
  const svg = useRef<SVGSVGElement>(null);
  const dragPath = useRef<SVGPathElement>(null);
  const [width, setWidth] = useState(1100);
  const [focus, setFocus] = useState<Focus>(null);
  const [drag, setDrag] = useState<Drag | null>(null);
  const dragRef = useRef<Drag | null>(null);
  const heldRef = useRef<Drag | null>(null);
  const [said, setSaid] = useState("");

  const list = sessions.value;
  const chs = channels.value;
  const m = master.value;
  const live = interactive.value;
  const can = canRouteApps(caps.value, live);
  const blocked = routeBlockedReason(caps.value, live);

  useEffect(() => {
    const el = wrap.current;
    if (!el) return;
    const ro = new ResizeObserver(([e]) => setWidth(Math.floor(e!.contentRect.width)));
    ro.observe(el);
    return () => ro.disconnect();
  }, []);

  const l: PatchLayout = useMemo(
    () => layoutPatch({ width, sessions: list, channels: chs.map((c) => ({ id: c.id, routable: c.routable, kind: c.kind })) }),
    [width, list, chs],
  );
  const byPid = useMemo(() => new Map(list.map((s) => [s.pid, s])), [list]);
  const byCh = useMemo(() => new Map(chs.map((c) => [c.id, c])), [chs]);
  const mutedMix = (mix: "monitoring" | "streaming") => (m ? m[mix].fader.muted : false);

  // Cables grouped by the meter that lights them; muted or idle cables carry no signal layer.
  const groups = useMemo(() => {
    const g = new Map<string, Cable[]>();
    for (const c of l.cables) {
      const k = meterOf(c, byPid, byCh, mutedMix) ?? "none";
      g.set(k, [...(g.get(k) ?? []), c]);
    }
    return g;
  }, [l, byPid, byCh, m]);
  const signalKey = [...groups.keys()].join(",") + l.cables.length;
  useSignalLoop(svg, [signalKey]);

  // Hover highlight. Leaving a node clears it after a beat, so sliding from one node or cable to the next does not
  // flash every cable back to full strength in between. Keyboard focus sets and clears it at once.
  const leaveTimer = useRef(0);
  const hoverOn = (e: PointerEvent, f: Focus) => {
    if (e.pointerType === "touch" || dragRef.current) return;
    clearTimeout(leaveTimer.current);
    setFocus(f);
  };
  const hoverOff = () => {
    if (dragRef.current) return;
    clearTimeout(leaveTimer.current);
    leaveTimer.current = window.setTimeout(() => setFocus(null), LEAVE_MS);
  };
  useEffect(() => () => clearTimeout(leaveTimer.current), []);

  const lit = related(l, focus ?? (drag ? { kind: "app", pid: drag.pid } : null));
  const anyFocus = lit.size > 0;
  const state = (k: string) => (anyFocus ? (lit.has(k) ? "on" : "off") : undefined);

  // ---------- dragging a cable ----------
  const local = (e: PointerEvent): Point => {
    const r = canvas.current!.getBoundingClientRect();
    return { x: e.clientX - r.left, y: e.clientY - r.top - COL_HEAD };
  };
  const begin = (e: PointerEvent, pid: number) => {
    if (!can || e.button !== 0 || dragRef.current) return; // one cable at a time: a second finger is ignored
    const a = l.apps.find((x) => x.pid === pid);
    if (!a) return;
    e.preventDefault();
    e.stopPropagation();
    canvas.current!.setPointerCapture(e.pointerId);
    const d: Drag = { pid, id: e.pointerId, from: a.jack, start: local(e), moved: false, over: null };
    dragRef.current = d;
    setDrag(d);
  };
  const move = (e: PointerEvent) => {
    const d = dragRef.current;
    if (!d || d.id !== e.pointerId) return;
    const p = local(e);
    if (!d.moved && Math.hypot(p.x - d.start.x, p.y - d.start.y) < 4) return;
    d.moved = true;
    const over = dropAt(l, p.x, p.y);
    const tip = over?.kind === "channel" ? l.channels.find((c) => c.id === over.id)!.input : over?.kind === "default" ? l.defaultNode!.input : p;
    dragPath.current?.setAttribute("d", sCurve(d.from, tip));
    if (JSON.stringify(over) !== JSON.stringify(d.over)) {
      d.over = over;
      setDrag({ ...d });
    }
  };
  const end = (e: PointerEvent, cancel = false) => {
    const d = dragRef.current;
    if (!d || d.id !== e.pointerId) return;
    dragRef.current = null;
    const s = byPid.get(d.pid);
    if (cancel || !d.moved || !d.over || !s) {
      // Nothing changes: the cable springs back to where it was plugged (or into its jack), then goes away.
      retract(d);
      return;
    }
    const already = d.over.kind === "channel" ? s.route === "channel" && s.channel === d.over.id : s.route === "default";
    if (already) {
      setDrag(null);
      return;
    }
    // Keep the cable plugged into the target until the API answers, so release, request and the real cable gliding
    // into place read as one motion. A failed request retracts it to where it was.
    const held: Drag = { ...d, held: true };
    heldRef.current = held;
    setDrag(held);
    let req: Promise<unknown>;
    if (d.over.kind === "channel") {
      setSaid(`Routing ${s.displayName} to ${channelName(d.over.id)}.`);
      req = routeApp(d.pid, d.over.id);
    } else {
      setSaid(`Sending ${s.displayName} back to the Windows default.`);
      req = resetApp(d.pid);
    }
    req.then((ok) => {
      if (ok === undefined && heldRef.current === held) {
        heldRef.current = null;
        retract(held);
      }
    });
    setTimeout(() => {
      if (heldRef.current === held) heldRef.current = null;
      setDrag((x) => (x === held ? null : x));
    }, HOLD_MAX_MS);
  };
  // A held cable lets go as soon as the session reports the route it was dropped on.
  useEffect(() => {
    if (!drag?.held || !drag.over) return;
    const s = byPid.get(drag.pid);
    const done = !s || (drag.over.kind === "channel" ? s.route === "channel" && s.channel === drag.over.id : s.route !== "channel");
    if (done) {
      heldRef.current = null;
      setDrag(null);
    }
  }, [drag, byPid]);
  const retract = (d: Drag) => {
    const a = l.cables.find((c) => c.pid === d.pid);
    const p = dragPath.current;
    if (!p || !d.moved || reduceMotion()) {
      setDrag(null);
      return;
    }
    p.style.transition = "d 180ms var(--ease-out)";
    p.style.setProperty("d", `path("${sCurve(d.from, a ? a.to : d.from)}")`);
    setTimeout(() => setDrag((x) => (x === d || x?.pid === d.pid ? null : x)), 190);
  };
  useEffect(() => {
    if (!drag) return;
    const esc = (e: KeyboardEvent) => {
      if (e.key !== "Escape" || !dragRef.current) return;
      const d = dragRef.current;
      dragRef.current = null;
      retract(d);
    };
    addEventListener("keydown", esc);
    return () => removeEventListener("keydown", esc);
  }, [!!drag]);

  const dragging = !!drag?.moved && !drag.held; // a cable is in the hand (not held on a target waiting for the API)
  const overKey = drag?.over ? (drag.over.kind === "channel" ? drag.over.id : "default") : null;
  const inDevice = devices.value?.inputs.find((x) => x.id === devices.value?.selectedInputId)?.name;
  const micCh = chs.find((c) => c.kind === "microphone");

  const cableEls = (c: Cable) => {
    const muted = isMuted(c, byCh, mutedMix);
    const signal = meterOf(c, byPid, byCh, mutedMix) !== null;
    const ink = c.kind === "bus" ? "var(--ink-master)" : inkOf(c.ink);
    return (
      <g key={c.key} class={`cable cable-${c.kind}${c.mix === "streaming" && c.kind === "bus" ? " is-stream" : ""}`} data-k={c.key} data-hl={state(c.key)} data-muted={muted ? "" : undefined} data-drag={drag?.pid === c.pid ? "" : undefined} style={{ "--ink": ink }}>
        <path class="cable-halo" style={{ d: `path("${c.d}")` }} />
        <path class="cable-body" style={{ d: `path("${c.d}")` }} />
        {c.kind === "bus" && c.mix === "streaming" && <path class="cable-gap" style={{ d: `path("${c.d}")` }} />}
        {signal && <path class="cable-glow" style={{ d: `path("${c.d}")` }} />}
        {signal && <path class="cable-signal" style={{ d: `path("${c.d}")` }} />}
        {c.kind === "app" && <circle class="cable-plug" cx={c.to.x} cy={c.to.y} r={4.5} />}
      </g>
    );
  };

  const hit = (c: Cable) => {
    const f: Focus =
      c.kind === "app" ? { kind: "app", pid: c.pid! } : c.kind === "bus" ? { kind: "output", id: c.mix as "monitoring" | "streaming" } : { kind: "channel", id: c.channel! };
    return (
      <path
        key={`hit-${c.key}`}
        class={`cable-hit ${c.kind === "app" && can ? "is-grab" : ""}`}
        d={c.d}
        onPointerEnter={(e) => hoverOn(e as PointerEvent, f)}
        onPointerLeave={hoverOff}
        onPointerDown={c.kind === "app" ? (e) => begin(e as unknown as PointerEvent, c.pid!) : undefined}
      />
    );
  };

  const total = list.length;
  const routed = list.filter((s) => s.route === "channel").length;

  return (
    <section class="patch" aria-labelledby="patch-title">
      <header class="patch-head">
        <div class="patch-titles">
          <h1 id="patch-title" class="view-title">Routing</h1>
          <p class="patch-sub">
            Drag an app's cable onto a channel to route it, or onto Windows default to let it go. Channel sends and outputs are fixed.
          </p>
        </div>
        <div class="patch-actions">
          <span class="patch-count">
            {total === 0 ? "No apps playing" : `${routed} of ${total} ${total === 1 ? "app" : "apps"} on a channel`}
          </span>
          <button type="button" class="btn btn-quiet" disabled={!live} onClick={() => refreshSessions()}>
            <IconRefresh size={16} stroke={1.5} aria-hidden="true" />
            Refresh
          </button>
          <button type="button" class="btn" onClick={() => openPanel("apps")}>
            <IconList size={16} stroke={1.5} aria-hidden="true" />
            Apps list
          </button>
        </div>
      </header>
      {routingSimulated.value && (
        <p class="patch-note is-simulated">
          <IconTestPipe size={16} stroke={1.5} aria-hidden="true" />
          <span>
            <b>Routing is simulated.</b> Cables move here only; Windows keeps every app on its current device.
          </span>
        </p>
      )}
      {blocked && caps.value?.appRouting !== undefined && !live && (
        <p class="patch-note is-paused">
          <IconAlertTriangle size={16} stroke={1.5} aria-hidden="true" />
          <span>{blocked}</span>
        </p>
      )}
      <p class="sr-only">
        Each app has a route menu: Tab to it and press Enter to pick a channel. The same list is in the Apps tab of the mixer view.
      </p>
      <span class="sr-only" role="status" aria-live="polite">{said}</span>

      <div class="patch-scroll" ref={wrap} tabIndex={0} role="region" aria-label="Patch bay">
        <div
          ref={canvas}
          class="patch-canvas"
          data-dragging={dragging ? "" : undefined}
          style={{ width: `${l.width}px`, height: `${l.height + COL_HEAD}px` }}
          onPointerMove={(e) => move(e as unknown as PointerEvent)}
          onPointerUp={(e) => end(e as unknown as PointerEvent)}
          onPointerCancel={(e) => end(e as unknown as PointerEvent, true)}
        >
          <div class="patch-cols" aria-hidden="true">
            <span style={{ left: `${l.cols.src.x}px` }}>Sources</span>
            <span style={{ left: `${l.cols.ch.x}px` }}>Channels</span>
            <span style={{ left: `${l.cols.out.x}px` }}>Outputs</span>
          </div>
          <div class="patch-layer" style={{ top: `${COL_HEAD}px`, height: `${l.height}px` }}>
            <svg ref={svg} class="patch-cables" width={l.width} height={l.height} aria-hidden="true" data-focus={anyFocus ? "" : undefined}>
              {[...groups].map(([k, cs]) =>
                k === "none" ? (
                  <g key="none">{cs.map(cableEls)}</g>
                ) : (
                  <g key={k} data-meter={k}>{cs.map(cableEls)}</g>
                ),
              )}
              {drag?.moved && (
                <g class="cable cable-app cable-live" style={{ "--ink": drag.over?.kind === "channel" ? inkOf(drag.over.id) : "var(--accent)" }}>
                  <path ref={dragPath} class="cable-body" d={sCurve(drag.from, drag.from)} />
                </g>
              )}
              <g class="cable-hits">{l.cables.map(hit)}</g>
            </svg>

            {l.cables
              .filter((c) => c.kind === "bus")
              .map((c) => (
                <span key={`tag-${c.key}`} class={`bus-tag ${c.mix === "streaming" ? "is-stream" : ""}`} aria-hidden="true" style={{ left: `${c.from.x}px`, top: `${Math.min(c.from.y, c.to.y) - 24}px` }}>
                  {c.mix === "streaming" ? "Stream bus" : "Monitor bus"}
                </span>
              ))}
            {l.apps.length === 0 && (
              <div class="pnode pnode-empty" style={{ left: `${l.cols.src.x}px`, top: "8px", width: `${l.cols.src.w}px` }}>
                <b>No apps are playing audio.</b>
                <span>Start a game, a browser tab or a player; it shows up here within a couple of seconds.</span>
              </div>
            )}

            {l.apps.map((a) => {
              const s = byPid.get(a.pid)!;
              const where =
                s.route === "channel" && s.channel ? channelName(s.channel) : s.route === "otherDevice" ? `Pinned to ${s.pinnedDevice ?? "another device"}` : "Windows default";
              return (
                <div
                  key={a.pid}
                  class="pnode pnode-app"
                  data-route={s.route}
                  data-hl={state(`node-app-${a.pid}`)}
                  data-drag={drag?.pid === a.pid ? "" : undefined}
                  style={{ "--ink": s.route === "channel" ? inkOf(s.channel) : "var(--text-3)", transform: `translate(${a.x}px, ${a.y}px)`, width: `${a.w}px`, height: `${a.h}px` }}
                  title={`${s.displayName} (${s.processName}, pid ${s.pid}): ${where}`}
                  onPointerEnter={(e) => hoverOn(e as PointerEvent, { kind: "app", pid: a.pid })}
                  onPointerLeave={hoverOff}
                  onPointerDown={(e) => (e as PointerEvent).pointerType !== "touch" && !(e.target as HTMLElement).closest("button") && begin(e as unknown as PointerEvent, a.pid)}
                >
                  <span class="pnode-text">
                    <span class="pnode-name">
                      {s.active && <IconPlayerPlayFilled class="pnode-playing" size={9} aria-label="playing" />}
                      <span class="ell">{s.displayName}</span>
                    </span>
                    <span class="pnode-sub"><span class="ell">{where}</span></span>
                  </span>
                  {can ? (
                    <span
                      onFocusIn={() => {
                        clearTimeout(leaveTimer.current);
                        setFocus({ kind: "app", pid: a.pid });
                      }}
                      onFocusOut={() => setFocus(null)}
                    >
                      <Menu class="icon-btn pnode-menu" label={`Route ${s.displayName}`} trigger={<IconDots size={16} stroke={2} aria-hidden="true" />} items={routeMenuItems(s)} align="end" />
                    </span>
                  ) : null}
                  <span
                    class="jack jack-out"
                    data-on={s.route === "channel" ? "" : undefined}
                    aria-hidden="true"
                    style={{ top: `${a.h / 2}px` }}
                    onPointerDown={(e) => begin(e as unknown as PointerEvent, a.pid)}
                  />
                </div>
              );
            })}

            {l.mic && micCh && (
              <div class="pnode pnode-src" data-hl={state("node-mic")} style={{ "--ink": inkOf(micCh.id), transform: `translate(${l.mic.x}px, ${l.mic.y}px)`, width: `${l.mic.w}px`, height: `${l.mic.h}px` }}>
                <IconMicrophone class="pnode-icon" size={18} stroke={1.5} aria-hidden="true" />
                <span class="pnode-text">
                  <span class="pnode-name">Microphone</span>
                  <span class="pnode-sub"><span class="ell">{inDevice ?? "No microphone selected"}</span></span>
                </span>
                <span class="jack jack-out" data-on={inDevice ? "" : undefined} aria-hidden="true" style={{ top: `${l.mic.h / 2}px` }} />
              </div>
            )}

            {l.channels.map((c) => {
              const ch = byCh.get(c.id)!;
              const n = list.filter((s) => s.route === "channel" && s.channel === c.id).length;
              const v = ch.virtualDevice;
              return (
                <div
                  key={c.id}
                  class="pnode pnode-ch"
                  data-hl={state(`ch-${c.id}`)}
                  data-target={dragging ? (c.routable ? "valid" : "invalid") : undefined}
                  data-over={overKey === c.id ? "" : undefined}
                  style={{ "--ink": inkOf(c.id), transform: `translate(${c.x}px, ${c.y}px)`, width: `${c.w}px`, height: `${c.h}px` }}
                  onPointerEnter={(e) => hoverOn(e as PointerEvent, { kind: "channel", id: c.id })}
                  onPointerLeave={hoverOff}
                >
                  <span class="jack jack-in" data-on={c.routable ? (n > 0 ? "" : undefined) : inDevice ? "" : undefined} aria-hidden="true" style={{ top: `${c.input.y - c.y}px` }} />
                  <span class="pnode-ch-head">
                    <span class="pnode-name pnode-ch-name" title={ch.name}><span class="ell">{ch.name}</span></span>
                    {c.routable && <span class="pnode-count num">{n === 1 ? "1 app" : `${n} apps`}</span>}
                  </span>
                  <span class={`pnode-sub ${v.mapped ? "" : "is-warn"}`}>
                    {v.mapped ? <ChannelIcon id={c.id} size={13} /> : <IconAlertTriangle size={12} stroke={2} aria-hidden="true" />}
                    <span class="ell">{v.mapped ? (v.line ? `Line ${v.line}` : v.appEndpoint ?? "") : v.line ? `Line ${v.line} missing` : "No cable"}</span>
                  </span>
                  <Meter horizontal source={c.id as MeterKey} label={`${ch.name} input level`} class="pnode-meter" />
                  {c.sends.map((s) => {
                    const muted = s.mix === "main" ? ch.main?.muted ?? false : (s.mix === "monitoring" ? ch.monitoring : ch.streaming).muted;
                    const label = s.mix === "main" ? "To apps" : s.mix === "monitoring" ? (c.id === "mic" ? "Sidetone" : "Monitor") : "Stream";
                    return (
                      <span key={s.mix} class="send" data-muted={muted ? "" : undefined} style={{ top: `${s.at.y - c.y}px` }}>
                        <span class="send-label">
                          {label}
                          {muted && <span class="send-muted"> muted</span>}
                        </span>
                        <span class="jack jack-send" data-on={muted ? undefined : ""} aria-hidden="true" />
                      </span>
                    );
                  })}
                </div>
              );
            })}

            {l.defaultNode && (
              <div
                class="pnode pnode-default"
                data-target={dragging ? "valid" : undefined}
                data-over={overKey === "default" ? "" : undefined}
                style={{ transform: `translate(${l.defaultNode.x}px, ${l.defaultNode.y}px)`, width: `${l.defaultNode.w}px`, height: `${l.defaultNode.h}px` }}
              >
                <span class="jack jack-in" aria-hidden="true" style={{ top: `${l.defaultNode.h / 2}px` }} />
                <span class="pnode-name">Windows default</span>
                <span class="pnode-sub pnode-sub-wrap">
                  {(() => {
                    const n = list.filter((s) => s.route !== "channel").length;
                    return dragging ? "Drop to send the app back" : n === 0 ? "No apps here" : `${n} ${n === 1 ? "app plays" : "apps play"} outside the mixer`;
                  })()}
                </span>
              </div>
            )}

            {l.outputs.map((o) => {
              const mon = o.id === "monitoring";
              const str = o.id === "streaming";
              const mm = m ? (mon ? m.monitoring : str ? m.streaming : null) : null;
              const muted = mm ? mm.fader.muted : micCh?.main?.muted ?? false;
              const title = mm ? mm.name : "Mic out";
              const sub = mon
                ? mm?.outputDevice?.name ?? "No output device"
                : str
                  ? mm?.virtualDevice?.line
                    ? `Line ${mm.virtualDevice.line}`
                    : mm?.virtualDevice?.appEndpoint ?? "No cable"
                  : micCh?.virtualDevice.line
                    ? `Line ${micCh.virtualDevice.line}, what apps hear`
                    : "What apps hear";
              const meter: MeterKey = mon ? "monitoring" : str ? "streaming" : "micOut";
              return (
                <div
                  key={o.id}
                  class="pnode pnode-out"
                  data-hl={state(`out-${o.id}`)}
                  data-muted={muted ? "" : undefined}
                  style={{ "--ink": o.id === "mic-out" ? "var(--ink-mic)" : "var(--ink-master)", transform: `translate(${o.x}px, ${o.y}px)`, width: `${o.w}px`, height: `${o.h}px` }}
                  onPointerEnter={(e) => hoverOn(e as PointerEvent, { kind: "output", id: o.id })}
                  onPointerLeave={hoverOff}
                >
                  <span class="jack jack-in" data-on={muted ? undefined : ""} aria-hidden="true" style={{ top: `${o.input.y - o.y}px` }} />
                  <span class="pnode-ch-head">
                    <span class="pnode-name" title={title}><span class="ell">{title}</span></span>
                    {muted && <span class="pnode-mute">Muted</span>}
                  </span>
                  <span class="pnode-sub" title={sub}><span class="ell">{sub}</span></span>
                  <Meter horizontal source={meter} label={`${title} output level`} class="pnode-meter" />
                </div>
              );
            })}
          </div>
        </div>
      </div>
    </section>
  );
}
