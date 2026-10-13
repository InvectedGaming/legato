import { useRef, useState } from "preact/hooks";
import { clamp } from "../lib/format";

const START = -135;
const END = 135;
const R = 34;

function arc(from: number, to: number): string {
  const p = (deg: number) => {
    const a = ((deg - 90) * Math.PI) / 180;
    return `${(50 + R * Math.cos(a)).toFixed(2)} ${(50 + R * Math.sin(a)).toFixed(2)}`;
  };
  const large = to - from > 180 ? 1 : 0;
  return `M ${p(from)} A ${R} ${R} 0 ${large} 1 ${p(to)}`;
}

/**
 * Rotary control (role=slider). Drag up/down (Shift = fine), arrow keys, Page keys, Home/End.
 * Shows the local value while dragging; the caller sends it (coalesced) and the server's value takes over after.
 */
export function Knob({ value, min, max, step = 1, label, valueText, onChange, disabled, size = 112 }: {
  value: number;
  min: number;
  max: number;
  step?: number;
  label: string;
  valueText: (v: number) => string;
  onChange: (v: number) => void;
  disabled?: boolean;
  size?: number;
}) {
  const [local, setLocal] = useState<number | null>(null);
  const drag = useRef<{ id: number; y0: number; v0: number } | null>(null);
  const v = local ?? value;
  const current = useRef(v);
  if (local === null) current.current = value;
  const frac = clamp((v - min) / (max - min || 1), 0, 1);
  const angle = START + frac * (END - START);
  const set = (x: number) => {
    const n = clamp(Math.round(x / step) * step, min, max);
    current.current = n;
    setLocal(n);
    onChange(n);
  };
  return (
    <div class="knob" style={{ width: `${size}px` }} data-disabled={disabled ? "" : undefined}>
      <div
        class="knob-dial"
        role="slider"
        tabIndex={disabled ? -1 : 0}
        aria-label={label}
        aria-valuemin={min}
        aria-valuemax={max}
        aria-valuenow={v}
        aria-valuetext={valueText(v)}
        aria-disabled={disabled || undefined}
        onPointerDown={(e) => {
          if (disabled || e.button !== 0) return;
          (e.currentTarget as HTMLElement).setPointerCapture(e.pointerId);
          (e.currentTarget as HTMLElement).focus({ preventScroll: true });
          drag.current = { id: e.pointerId, y0: e.clientY, v0: v };
          e.preventDefault();
        }}
        onPointerMove={(e) => {
          const d = drag.current;
          if (!d || d.id !== e.pointerId) return;
          set(d.v0 + ((d.y0 - e.clientY) / 160) * (max - min) * (e.shiftKey ? 0.25 : 1));
        }}
        onPointerUp={() => {
          drag.current = null;
          setTimeout(() => setLocal(null), 600);
        }}
        onPointerCancel={() => (drag.current = null)}
        onKeyDown={(e) => {
          if (disabled) return;
          const big = (max - min) / 10;
          const c = current.current;
          const m: Record<string, number> = {
            ArrowUp: c + step, ArrowRight: c + step, ArrowDown: c - step, ArrowLeft: c - step,
            PageUp: c + big, PageDown: c - big, Home: min, End: max,
          };
          if (e.key in m) {
            e.preventDefault();
            set(m[e.key]!);
            setTimeout(() => setLocal(null), 600);
          }
        }}
      >
        <svg viewBox="0 0 100 100" aria-hidden="true">
          <path class="knob-track" d={arc(START, END)} />
          {frac > 0.001 && <path class="knob-value" d={arc(START, angle)} />}
          <g transform={`rotate(${angle} 50 50)`}>
            <line class="knob-pointer" x1="50" y1="24" x2="50" y2="33" />
          </g>
        </svg>
        <span class="knob-readout num">{valueText(v)}</span>
      </div>
      <span class="knob-label">{label}</span>
    </div>
  );
}
