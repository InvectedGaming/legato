// Meter frames (25 Hz) never touch component state. The latest frame is kept here; registered DOM nodes are written
// directly in one requestAnimationFrame loop, which stops itself once every meter has fallen back to zero.
// The only visual processing is display ballistics (a release so bars fall smoothly between frames, and a short
// peak-hold tick). Levels themselves are the server's values (0..1 on its dB scale).
import type { Meters, MicMeters } from "@client";

type LevelKey = Exclude<keyof Meters, "micProcessing" | "stages" | "sends" | "clip">;
type Reader = (m: Meters) => number;
type ClipReader = (m: Meters) => boolean;
type ChannelKey = "game" | "chat" | "media" | "aux" | "mic";

/** A channel strip's level: the post-fader send into the monitoring mix (after the channel's effect chain and its
 *  monitoring fader), as on a hardware desk. Servers that do not measure sends (`sends` null) fall back to the pre-fader input. */
export function stripLevel(m: Meters, id: ChannelKey): number {
  return m.sends?.[id]?.monitoring ?? m[id];
}

/** Pre-fader clip: the channel reached 0 dBFS before its faders (input or effect chain). False when the server does not say. */
export function stripClip(m: Meters, id: ChannelKey): boolean {
  return m.clip?.[id] ?? false;
}

interface Bar {
  el: HTMLElement;
  read: Reader;
  shown: number;
  peak: number;
  peakAt: number;
  /** last --peak written (string compare: skip identical writes) */
  pk: string;
  /** optional clip indicator: lit (data-clip) for CLIP_HOLD_MS after the last clipped frame */
  clip?: ClipReader;
  clipAt: number;
  clipLit: boolean;
}

const bars = new Set<Bar>();
const micListeners = new Set<(m: MicMeters | null) => void>();
let latest: Meters | null = null;
let raf = 0;
let last = 0;

const RELEASE_PER_S = 1.6; // bar falls the full scale in ~0.6 s
const PEAK_HOLD_MS = 900;
const CLIP_HOLD_MS = 1500;
const reduceMotion = () => globalThis.matchMedia?.("(prefers-reduced-motion: reduce)").matches ?? false;

const frameListeners = new Set<(m: Meters | null) => void>();

let decorate: ((m: Meters) => Meters) | null = null;
/** Dev only: lets a mock add fields (per-stage meters) to every frame. */
export function setMeterDecorator(fn: ((m: Meters) => Meters) | null): void {
  decorate = fn;
}

export function pushMeters(raw: Meters): void {
  const m = decorate ? decorate(raw) : raw;
  latest = m;
  for (const l of micListeners) l(m.micProcessing);
  for (const l of frameListeners) l(m);
  kick();
}

export function resetMeters(): void {
  latest = null;
  for (const l of micListeners) l(null);
  for (const l of frameListeners) l(null);
  kick();
}

/** The latest meter frame (null = no audio / no socket). */
export const latestMeters = (): Meters | null => latest;

/** Called on every meter frame (25 Hz) and on reset. For views with their own animation loop (the patch bay). */
export function onMeterFrame(fn: (m: Meters | null) => void): () => void {
  frameListeners.add(fn);
  return () => frameListeners.delete(fn);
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
    if (Math.abs(shown - b.shown) > 0.0005 || (shown === 0 && b.shown !== 0)) {
      b.el.style.setProperty("--level", shown.toFixed(4));
      b.shown = shown;
    }
    const pk = b.peak.toFixed(3);
    if (pk !== b.pk) {
      // only when it moved: a style write per meter per frame adds up
      b.el.style.setProperty("--peak", pk);
      b.pk = pk;
    }
    if (b.clip) {
      if (latest && b.clip(latest)) b.clipAt = now;
      const lit = b.clipAt > 0 && now - b.clipAt < CLIP_HOLD_MS;
      if (lit !== b.clipLit) {
        b.clipLit = lit;
        if (lit) b.el.dataset.clip = "";
        else delete b.el.dataset.clip;
      }
      if (lit) moving = true;
    }
    if (shown > 0.0005 || b.peak > 0.0005) moving = true;
  }
  if (moving) kick();
  else last = 0;
}

const clamp01 = (v: number) => (Number.isFinite(v) ? Math.min(1, Math.max(0, v)) : 0);

/** Binds a meter element to one level. The element reads `--level` and `--peak` (0..1) in CSS, and gets `data-clip` while
 *  the optional clip reader fired in the last CLIP_HOLD_MS. Returns an unbind. */
export function bindMeter(el: HTMLElement, key: LevelKey | Reader, clip?: ClipReader): () => void {
  const read: Reader = typeof key === "function" ? key : (m) => m[key];
  const b: Bar = { el, read, shown: 0, peak: 0, peakAt: 0, pk: "0", clip, clipAt: 0, clipLit: false };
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
