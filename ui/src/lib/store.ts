// Live mixer state. One WebSocket (/api/v1/events) keeps `mixer` current: snapshot, versioned deltas, gap -> resync.
// Each top-level section is exposed as its own computed signal; applyEvent keeps untouched sections by reference,
// so a sessions update does not re-render the EQ, and an engine tick does not re-render the faders.
import { computed, effect, signal } from "@preact/signals";
import { WS_TOKEN_PROTOCOL, type ChannelId, type State, type VersionInfo } from "@client";
import { api, token } from "./api";
import { ingest } from "./sync";
import { pushMeters, resetMeters } from "./meters";
import { renameStatus } from "./rename";

export type LinkStatus =
  | "starting" // nothing loaded yet
  | "live" // socket open, state current
  | "reconnecting" // had a connection, lost it; showing the last state
  | "unreachable" // the app does not answer at all
  | "unauthorized"; // the page has no valid token (opened outside the mixer, or the mixer restarted)

export const info = signal<VersionInfo | null>(null);
export const mixer = signal<State | null>(null);
export const link = signal<LinkStatus>("starting");
export const appAlive = signal<boolean | null>(null);
export const settingsPath = signal<string | null>(null);
export const resyncs = signal(0);

export const caps = computed(() => info.value?.capabilities ?? null);
export const limits = computed(() => info.value?.limits ?? null);
export const channels = computed(() => mixer.value?.channels ?? []);
export const master = computed(() => mixer.value?.master ?? null);
export const chatMix = computed(() => mixer.value?.chatMix ?? null);
export const devices = computed(() => mixer.value?.devices ?? null);
export const sessions = computed(() => mixer.value?.sessions ?? []);
export const engine = computed(() => mixer.value?.engine ?? null);
export const eqs = computed(() => mixer.value?.eq ?? []);
export const presets = computed(() => mixer.value?.presets ?? []);
export const micProcessing = computed(() => mixer.value?.micProcessing ?? null);
export const deviceNames = computed(() => mixer.value?.deviceNames ?? null);
/** Rename in Windows: gated by capabilities.deviceRename, with the reason from deviceRenameError (see lib/rename.ts). */
export const renameState = computed(() =>
  renameStatus({ capability: caps.value?.deviceRename, versionError: info.value?.deviceRenameError, names: mixer.value?.deviceNames }),
);
export const canRenameDevices = computed(() => renameState.value.can);
/** App routing changes nothing in Windows (--fake-routing, or --no-audio). */
export const routingSimulated = computed(() => info.value?.routingSimulated ?? false);
export const interactive = computed(() => link.value === "live");

export function channelName(id: ChannelId | string | null | undefined): string {
  if (!id) return "";
  if (id === "streaming") return master.value?.streaming.name ?? "Streaming";
  if (id === "monitoring") return master.value?.monitoring.name ?? "Monitoring";
  return channels.value.find((c) => c.id === id)?.name ?? id;
}

// ---------- connection ----------

let ws: WebSocket | null = null;
let retry = 0;
let timer: ReturnType<typeof setTimeout> | undefined;
let everOpened = false;

function schedule(ms: number, fn: () => void) {
  clearTimeout(timer);
  timer = setTimeout(fn, ms);
}

async function loadInfo(): Promise<boolean> {
  try {
    const r = await api.GET("/api/v1/version");
    if (!r.data) return false;
    info.value = r.data;
    appAlive.value = true;
    return true;
  } catch {
    appAlive.value = false;
    return false;
  }
}

/** True if the token is accepted (an authenticated call that does not 401). */
async function tokenAccepted(): Promise<boolean> {
  try {
    const r = await api.GET("/api/v1/settings");
    if (r.response.status === 401) return false;
    if (r.data) settingsPath.value = r.data.path;
    return true;
  } catch {
    return true; // unreachable is handled elsewhere
  }
}

async function boot(): Promise<void> {
  if (!(await loadInfo())) {
    link.value = everOpened ? "reconnecting" : "unreachable";
    schedule(Math.min(5000, 1000 * 2 ** retry++), boot);
    return;
  }
  if (!token || !(await tokenAccepted())) {
    link.value = "unauthorized";
    return; // a new token needs a page load from the mixer; nothing to retry
  }
  open();
}

function open(): void {
  const loc = globalThis.location;
  const url = `${loc.protocol === "https:" ? "wss" : "ws"}://${loc.host}/api/v1/events`;
  const sock = new WebSocket(url, [WS_TOKEN_PROTOCOL, token]);
  ws = sock;
  sock.onopen = () => {
    everOpened = true;
    retry = 0;
  };
  sock.onmessage = (m) => {
    if (ws !== sock) return;
    let frame: unknown;
    try {
      frame = JSON.parse(String(m.data));
    } catch {
      return;
    }
    const r = ingest(mixer.value, frame);
    if (r.kind === "state") {
      mixer.value = r.state;
      if (link.value !== "live") link.value = "live";
    } else if (r.kind === "meters") {
      pushMeters(r.meters);
    } else if (r.kind === "gap") {
      // Missed at least one delta: drop this socket; the new one starts with a fresh snapshot.
      resyncs.value++;
      sock.close(4000, "version gap");
    }
  };
  sock.onclose = (ev) => {
    if (ws !== sock) return;
    ws = null;
    resetMeters();
    if (mixer.value) link.value = "reconnecting";
    const immediate = ev.code === 4000;
    // Re-read /version on the way back: capabilities and limits may differ after a restart.
    schedule(immediate ? 0 : Math.min(5000, 800 * 2 ** retry++), boot);
  };
}

export async function start(): Promise<void> {
  if (import.meta.env.DEV) {
    const q = new URLSearchParams(location.search);
    if (q.get("chains") === "mock") {
      const { installChainMock } = await import("../dev/chainmock");
      installChainMock(q);
    }
    const data = q.get("data");
    if (data) {
      const { bootFixture } = await import("../dev/fixtures");
      const { writesBlocked } = await import("./api");
      writesBlocked.value = true;
      await bootFixture(data, q.get("link"));
      return;
    }
  }
  boot();
  // The helper came up or went away since /version was read: re-read it, so capabilities.deviceRename and
  // deviceRenameError follow the live status (the gate uses the capability).
  let asked: boolean | undefined;
  effect(() => {
    const live = mixer.value?.deviceNames.helperAvailable;
    const cap = caps.peek()?.deviceRename;
    if (live === undefined || cap === undefined || live === cap || live === asked) return;
    asked = live; // once per change of the live status, so a lagging /version cannot cause a request per delta
    void loadInfo();
  });
  document.addEventListener("visibilitychange", () => {
    // Coming back to a tab whose socket died while hidden: retry now instead of waiting out the backoff.
    if (document.visibilityState === "visible" && !ws && link.value !== "unauthorized") schedule(0, boot);
  });
}

/** Re-read the Windows sessions and devices now (the server also polls while a socket is open). */
export async function refreshSessions(): Promise<void> {
  await api.GET("/api/v1/sessions");
}
