import { useEffect, useRef, useState } from "preact/hooks";
import type { ChannelEq, ChannelId, EqResponse, components } from "@client";
import { eqResponse, patchEqLatest } from "../lib/commands";
import { clamp, db, hz } from "../lib/format";
import { limits } from "../lib/store";

type Ranges = components["schemas"]["EqRanges"];
const W = 1000;
const H = 300;
const PAD_B = 22; // room for frequency labels
const GRID_HZ = [20, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 20000];
const GAIN_TYPES = new Set(["peaking", "lowShelf", "highShelf"]);

/** Fetches the magnitude response from the server whenever the EQ changes (latest request wins). */
export function useResponse(channel: ChannelId, q: ChannelEq | undefined, points: number) {
  const [res, setRes] = useState<EqResponse | null>(null);
  const seq = useRef(0);
  const inflight = useRef(false);
  const again = useRef(false);
  useEffect(() => {
    let alive = true;
    const pull = async () => {
      if (inflight.current) {
        again.current = true;
        return;
      }
      inflight.current = true;
      const my = ++seq.current;
      try {
        const r = await eqResponse(channel, points);
        if (alive && my === seq.current && r.data) setRes(r.data);
      } catch {
        /* keep the last curve */
      } finally {
        inflight.current = false;
        if (again.current && alive) {
          again.current = false;
          pull();
        }
      }
    };
    pull();
    return () => {
      alive = false;
    };
  }, [channel, q]);
  return res?.channel === channel ? res : null;
}

/**
 * The EQ curve as the server computes it, plus one handle per band at the band's own frequency and gain.
 * Drag a handle to move the band (x = frequency, y = gain for peaking/shelf types); arrow keys do the same.
 */
export function EqCurve({ channel, q, selected, onSelect, disabled }: {
  channel: ChannelId;
  q: ChannelEq;
  selected: number;
  onSelect: (i: number) => void;
  disabled: boolean;
}) {
  const r = limits.value!.eq as Ranges;
  const res = useResponse(channel, q, Math.min(200, r.responsePointsMax));
  const svg = useRef<SVGSVGElement>(null);
  const [drag, setDrag] = useState<{ i: number; f: number; g: number } | null>(null);

  const lo = Math.log(r.frequencyMin);
  const hi = Math.log(r.frequencyMax);
  const maxAbs = Math.max(
    r.gainMax,
    ...(res?.points.map((p) => Math.abs(p.gainDb)) ?? []),
  );
  const span = clamp(Math.ceil(maxAbs / 6) * 6, 12, 36); // display range only
  const x = (f: number) => ((Math.log(f) - lo) / (hi - lo)) * W;
  const y = (g: number) => (H - PAD_B) / 2 - (clamp(g, -span, span) / span) * ((H - PAD_B) / 2 - 8);
  const fromX = (px: number) => Math.exp(lo + (clamp(px, 0, W) / W) * (hi - lo));
  const fromY = (py: number) => -((py - (H - PAD_B) / 2) / ((H - PAD_B) / 2 - 8)) * span;

  const path = res?.points.length
    ? res.points.map((p, i) => `${i ? "L" : "M"}${x(p.frequency).toFixed(1)} ${y(p.gainDb).toFixed(1)}`).join(" ")
    : "";
  const fillPath = path ? `${path} L${W} ${y(0)} L0 ${y(0)} Z` : "";

  const send = (i: number, f: number, g: number, gainType: boolean) => {
    const frequency = Math.round(clamp(f, r.frequencyMin, r.frequencyMax));
    const gain = Math.round(clamp(g, r.gainMin, r.gainMax) * 2) / 2;
    patchEqLatest(channel, `band${i}`, { bands: [{ index: i, frequency, ...(gainType ? { gain } : {}) }] });
    return { frequency, gain };
  };

  const toLocal = (e: PointerEvent) => {
    const rect = svg.current!.getBoundingClientRect();
    return { px: ((e.clientX - rect.left) / rect.width) * W, py: ((e.clientY - rect.top) / rect.height) * H };
  };

  return (
    <div class="eq-curve" data-off={q.eq.enabled ? undefined : ""}>
      <svg ref={svg} viewBox={`0 0 ${W} ${H}`} preserveAspectRatio="none" role="group" aria-label={`EQ curve, ${q.eq.bands.length} bands`}>
        <g class="eq-grid" aria-hidden="true">
          {GRID_HZ.filter((f) => f >= r.frequencyMin && f <= r.frequencyMax).map((f) => (
            <line key={f} x1={x(f)} x2={x(f)} y1={0} y2={H - PAD_B} />
          ))}
          {[-span, -span / 2, span / 2, span].map((g) => (
            <line key={g} x1={0} x2={W} y1={y(g)} y2={y(g)} />
          ))}
          <line class="eq-zero" x1={0} x2={W} y1={y(0)} y2={y(0)} />
        </g>
        {fillPath && <path class="eq-area" d={fillPath} aria-hidden="true" />}
        {path && <path class="eq-line" d={path} aria-hidden="true" vector-effect="non-scaling-stroke" />}
      </svg>
      <div class="eq-axis" aria-hidden="true">
        {GRID_HZ.filter((f) => f > r.frequencyMin && f < r.frequencyMax).map((f) => (
          <span key={f} style={{ left: `${(x(f) / W) * 100}%` }}>{f >= 1000 ? `${f / 1000}k` : f}</span>
        ))}
        <span class="eq-axis-db" style={{ top: `${(y(span) / H) * 100}%` }}>+{span}</span>
        <span class="eq-axis-db" style={{ top: `${(y(-span) / H) * 100}%` }}>{"−"}{span}</span>
      </div>
      {q.eq.bands.map((b, i) => {
        const gainType = GAIN_TYPES.has(b.type);
        const f = drag?.i === i ? drag.f : b.frequency;
        const g = drag?.i === i ? drag.g : gainType ? b.gain : 0;
        return (
          <button
            key={i}
            type="button"
            class="eq-handle num"
            data-selected={selected === i ? "" : undefined}
            data-off={b.enabled ? undefined : ""}
            style={{ left: `${(x(f) / W) * 100}%`, top: `${(y(g) / H) * 100}%` }}
            disabled={disabled}
            aria-label={`Band ${i + 1}, ${b.type}, ${hz(b.frequency)}${gainType ? `, ${db(b.gain)}` : ""}${b.enabled ? "" : ", off"}. Arrow keys move it.`}
            onFocus={() => onSelect(i)}
            onPointerDown={(e) => {
              if (disabled || e.button !== 0) return;
              (e.currentTarget as HTMLElement).setPointerCapture(e.pointerId);
              onSelect(i);
              setDrag({ i, f: b.frequency, g: gainType ? b.gain : 0 });
            }}
            onPointerMove={(e) => {
              if (drag?.i !== i) return;
              const { px, py } = toLocal(e);
              const sent = send(i, fromX(px), gainType ? fromY(py) : 0, gainType);
              setDrag({ i, f: sent.frequency, g: gainType ? sent.gain : 0 });
            }}
            onPointerUp={() => setTimeout(() => setDrag(null), 250)}
            onPointerCancel={() => setDrag(null)}
            onKeyDown={(e) => {
              const k = e.key;
              const fine = e.shiftKey;
              if (k === "ArrowLeft" || k === "ArrowRight") {
                e.preventDefault();
                const factor = Math.pow(fine ? 1.01 : 1.06, k === "ArrowRight" ? 1 : -1);
                send(i, b.frequency * factor, b.gain, gainType);
              } else if ((k === "ArrowUp" || k === "ArrowDown") && gainType) {
                e.preventDefault();
                send(i, b.frequency, b.gain + (k === "ArrowUp" ? 1 : -1) * (fine ? 0.5 : 1), true);
              }
            }}
          >
            {i + 1}
          </button>
        );
      })}
      {!res && <span class="sr-only" role="status">Loading the EQ curve</span>}
    </div>
  );
}
