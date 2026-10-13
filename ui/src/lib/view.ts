// View-only state (which panel is open, which channel the EQ edits). Remembered per browser as a convenience.
import { effect, signal } from "@preact/signals";
import type { ChannelId } from "@client";

export type PanelTab = "eq" | "mic" | "fx" | "apps" | "system";
export type View = "mixer" | "routing";

function load<T>(key: string, fallback: T, ok: (v: unknown) => boolean): T {
  try {
    const v = JSON.parse(localStorage.getItem(`audiomixer.${key}`) ?? "null");
    return ok(v) ? (v as T) : fallback;
  } catch {
    return fallback;
  }
}
function persist(key: string, v: unknown) {
  try {
    localStorage.setItem(`audiomixer.${key}`, JSON.stringify(v));
  } catch {
    /* storage blocked: keep the in-memory value */
  }
}

const TABS = ["eq", "mic", "fx", "apps", "system"];
export const panelTab = signal<PanelTab>(load("tab", "eq", (v) => TABS.includes(v as string)));
export const eqChannel = signal<ChannelId>(load("eqChannel", "game", (v) => typeof v === "string"));
/** The channel whose effect chain the Effects tab edits. */
export const fxChannel = signal<ChannelId>(load("fxChannel", "mic", (v) => typeof v === "string"));
/** Top-level view: the mixer (strips + work panel) or the routing patch bay. */
export const view = signal<View>(load("view", "mixer", (v) => v === "mixer" || v === "routing"));

effect(() => persist("tab", panelTab.value));
effect(() => persist("eqChannel", eqChannel.value));
effect(() => persist("fxChannel", fxChannel.value));
effect(() => persist("view", view.value));

/** Opens a panel tab and brings the panel into view (it sits below the mixer on narrow windows). */
export function openPanel(tab: PanelTab, channel?: ChannelId): void {
  const switching = view.value !== "mixer";
  view.value = "mixer"; // the work panel lives in the mixer view
  panelTab.value = tab;
  if (channel && tab === "fx") fxChannel.value = channel;
  else if (channel) eqChannel.value = channel;
  // Two frames when the view changes: the panel has to render before it can be scrolled to and focused.
  (switching ? (fn: FrameRequestCallback) => requestAnimationFrame(() => requestAnimationFrame(fn)) : requestAnimationFrame)(() => {
    const el = document.getElementById("work-panel");
    if (!el) return;
    const r = el.getBoundingClientRect();
    if (r.top > window.innerHeight - 80 || r.bottom < 0) el.scrollIntoView({ block: "start", behavior: "smooth" });
    document.getElementById(`tab-${tab}`)?.focus({ preventScroll: true });
  });
}

/** Pid of the app chip being dragged (HTML drag data is not readable during dragover). */
export const draggingPid = signal<number | null>(null);
