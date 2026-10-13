// Meter frames (25 Hz) never touch component state. The latest frame is kept here; registered DOM nodes are written
// directly in one requestAnimationFrame loop, which stops itself once every meter has fallen back to zero.
// The only visual processing is display ballistics (a release so bars fall smoothly between frames, and a short
// peak-hold tick). Levels themselves are the server's values (0..1 on its dB scale).
import type { Meters, MicMeters } from "@client";

type LevelKey = Exclude<keyof Meters, "micProcessing">;
type Reader = (m: Meters) => number;

interface Bar {
  el: HTMLElement;
  read: Reader;
  shown: number;
  peak: number;
  peakAt: number;
}

const bars = new Set<Bar>();
const micListeners = new Set<(m: MicMeters | null) => void>();
let latest: Meters | null = null;
let raf = 0;
let last = 0;

const RELEASE_PER_S = 1.6; // bar falls the full scale in ~0.6 s
const PEAK_HOLD_MS = 900;
const reduceMotion = () => globalThis.matchMedia?.("(prefers-reduced-motion: reduce)").matches ?? false;

export function pushMeters(m: Meters): void {
  latest = m;
  for (const l of micListeners) l(m.micProcessing);
  kick();
}

export function resetMeters(): void {
  latest = null;
  for (const l of micListeners) l(null);
  kick();
}

function kick() {
  if (!raf) raf = requestAnimationFrame(frame);
}

function frame(now: number) {
  raf = 0;
  const dt = last ? Math.min(0.1, (now - last) / 1000) : 0.016;
  last = now;
  const instant = reduceMotion();
  let moving = false;
  for (const b of bars) {
    const target = latest ? clamp01(b.read(latest)) : 0;
    const shown = instant || target >= b.shown ? target : Math.max(target, b.shown - RELEASE_PER_S * dt);
    if (target >= b.peak) {
      b.peak = target;
      b.peakAt = now;
    } else if (now - b.peakAt > PEAK_HOLD_MS) {
      b.peak = Math.max(shown, b.peak - RELEASE_PER_S * dt);
    }
    if (shown !== b.shown) {
      b.el.style.setProperty("--level", shown.toFixed(4));
      b.shown = shown;
    }
    b.el.style.setProperty("--peak", b.peak.toFixed(4));
    if (shown > 0.0005 || b.peak > 0.0005) moving = true;
  }
  if (moving) kick();
  else last = 0;
}

const clamp01 = (v: number) => (Number.isFinite(v) ? Math.min(1, Math.max(0, v)) : 0);

/** Binds a meter element to one level. The element reads `--level` and `--peak` (0..1) in CSS. Returns an unbind. */
export function bindMeter(el: HTMLElement, key: LevelKey | Reader): () => void {
  const read: Reader = typeof key === "function" ? key : (m) => m[key];
  const b: Bar = { el, read, shown: 0, peak: 0, peakAt: 0 };
  el.style.setProperty("--level", "0");
  el.style.setProperty("--peak", "0");
  bars.add(b);
  kick();
  return () => bars.delete(b);
}

/** Mic chain meters (gate, gain reduction, voice probability), delivered as they arrive. null = no audio. */
export function onMicMeters(fn: (m: MicMeters | null) => void): () => void {
  micListeners.add(fn);
  fn(latest?.micProcessing ?? null);
  return () => micListeners.delete(fn);
}
