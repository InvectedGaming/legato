import { useEffect, useRef, useState } from "preact/hooks";
import type { ComponentChildren } from "preact";
import { IconVolume, IconVolumeOff } from "@tabler/icons-preact";
import { clamp, db } from "../lib/format";

export interface FaderProps {
  /** Visible label under the cap, e.g. "Monitor". */
  label: string;
  /** Accessible name, e.g. "Game, monitor volume". */
  name: string;
  volume: number;
  muted: boolean;
  gainDb: number | null;
  min: number;
  max: number;
  disabled?: boolean;
  onVolume: (v: number) => void;
  onMute: (muted: boolean) => void;
  /** Meter shown beside the track. */
  meter?: ComponentChildren;
  /** Extra line under the value (effective gain). */
  hint?: string;
  hintTitle?: string;
}

/**
 * Vertical fader. Dragging is relative to where it was grabbed (the cap never jumps to the pointer), so a stray click
 * on the track cannot blast a channel to full. Keyboard: arrows ±1, Page ±10, Home/End, M toggles mute.
 * While dragging and until the server echoes the value, the cap shows the local value; everything else
 * (dB readout, mute) is the server's.
 */
export function Fader(p: FaderProps) {
  const [local, setLocal] = useState<number | null>(null);
  const drag = useRef<{ id: number; y0: number; v0: number; h: number } | null>(null);
  const settle = useRef<ReturnType<typeof setTimeout>>();
  const shown = local ?? p.volume;
  // Latest value, also between renders (key repeat can fire faster than a render).
  const current = useRef(shown);
  if (local === null) current.current = p.volume;
  const span = p.max - p.min || 1;
  const pos = clamp((shown - p.min) / span, 0, 1);

  // Drop the local value once the server has caught up (or after a short grace period).
  useEffect(() => {
    if (local !== null && !drag.current && Math.abs(p.volume - local) < 0.5) setLocal(null);
  }, [p.volume, local]);
  useEffect(() => () => clearTimeout(settle.current), []);

  const commit = (v: number) => {
    const next = clamp(Math.round(v), p.min, p.max);
    if (next === current.current && local !== null) return; // nothing new to send
    current.current = next;
    setLocal(next);
    clearTimeout(settle.current);
    settle.current = setTimeout(() => !drag.current && setLocal(null), 1200);
    p.onVolume(next);
  };

  const onPointerDown = (e: PointerEvent) => {
    if (p.disabled || e.button !== 0) return;
    const track = e.currentTarget as HTMLElement;
    track.setPointerCapture(e.pointerId);
    drag.current = { id: e.pointerId, y0: e.clientY, v0: shown, h: track.getBoundingClientRect().height };
    (track.querySelector("[role=slider]") as HTMLElement | null)?.focus({ preventScroll: true });
    track.dataset.dragging = "";
    e.preventDefault();
  };
  const onPointerMove = (e: PointerEvent) => {
    const d = drag.current;
    if (!d || d.id !== e.pointerId) return;
    const fine = e.shiftKey ? 0.25 : 1;
    commit(d.v0 + ((d.y0 - e.clientY) / Math.max(40, d.h - 18)) * span * fine);
  };
  const end = (e: PointerEvent) => {
    if (!drag.current || drag.current.id !== e.pointerId) return;
    drag.current = null;
    delete (e.currentTarget as HTMLElement).dataset.dragging;
  };

  const onKeyDown = (e: KeyboardEvent) => {
    if (p.disabled) return;
    const step = e.shiftKey ? 5 : 1;
    const v = current.current;
    const map: Record<string, number> = {
      ArrowUp: v + step,
      ArrowRight: v + step,
      ArrowDown: v - step,
      ArrowLeft: v - step,
      PageUp: v + 10,
      PageDown: v - 10,
      Home: p.min,
      End: p.max,
    };
    if (e.key in map) {
      e.preventDefault();
      commit(map[e.key]!);
    } else if (e.key === "m" || e.key === "M") {
      e.preventDefault();
      p.onMute(!p.muted);
    }
  };

  const valueText = `${Math.round(shown)} percent, ${p.muted ? "muted" : db(p.gainDb)}`;

  return (
    <div class="fader" data-muted={p.muted ? "" : undefined} data-disabled={p.disabled ? "" : undefined}>
      <span class="fader-label" aria-hidden="true">{p.label}</span>
      <div class="fader-body">
        <div
          class="fader-track"
          onPointerDown={onPointerDown}
          onPointerMove={onPointerMove}
          onPointerUp={end}
          onPointerCancel={end}
          style={{ "--pos": pos.toFixed(4) }}
        >
          <div class="fader-rail">
            <div class="fader-fill" />
          </div>
          <div
            class="fader-cap"
            role="slider"
            tabIndex={p.disabled ? -1 : 0}
            aria-label={p.name}
            aria-orientation="vertical"
            aria-valuemin={p.min}
            aria-valuemax={p.max}
            aria-valuenow={Math.round(shown)}
            aria-valuetext={valueText}
            aria-disabled={p.disabled || undefined}
            aria-keyshortcuts="M"
            onKeyDown={onKeyDown}
          />
        </div>
        {p.meter}
      </div>
      <output class="fader-value num" aria-hidden="true">
        {p.muted ? "Muted" : db(p.gainDb)}
      </output>
      {/* Always present, so faders with and without a hint line up across strips. */}
      <span class={`fader-hint ${/\d/.test(p.hint ?? "") ? "num" : ""}`} title={p.hintTitle} aria-hidden={p.hint ? undefined : "true"}>
        {p.hint ?? " "}
        {p.hint && p.hintTitle && <span class="sr-only"> ({p.hintTitle})</span>}
      </span>
      <button
        type="button"
        class="mute"
        aria-pressed={p.muted}
        aria-label={`Mute ${p.name.replace(/ volume$/, "")}`}
        disabled={p.disabled}
        onClick={() => p.onMute(!p.muted)}
      >
        {p.muted ? <IconVolumeOff size={16} stroke={1.75} aria-hidden="true" /> : <IconVolume size={16} stroke={1.75} aria-hidden="true" />}
        <span>{p.muted ? "Muted" : "Mute"}</span>
      </button>
    </div>
  );
}
