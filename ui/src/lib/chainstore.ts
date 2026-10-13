// Effect chains: state and commands. The chain shown is the server's (state.chains, kept current by chain.updated),
// with at most one local edit laid over it while that edit is on its way. Every structural edit (reorder, add, remove,
// duplicate, undo) is applied at once and sent as one PUT of the whole chain; the server's answer or event replaces
// it, a failure puts the chain back as it was and says why (the same confirm/rollback rule as routing an app by drag).
import { computed, effect, signal } from "@preact/signals";
import type { ChannelId, Meters } from "@client";
import { api, createLatest, describeProblem, writesBlocked } from "./api";
import { chainKind, pendingLatency, restoreStage, toPut, type Chain, type ChainPut, type ChainStage, type EffectDef, type Removed, type StageMeter } from "./chains";
import { dismiss, notify } from "./notices";
import { caps, interactive, link, mixer } from "./store";

// ---------- transport ----------

export type ChainResult<T> = { ok: true; data: T } | { ok: false; status: number; problem: unknown };

/** The effect-chain endpoints. Replaced by an in-memory mock in dev (`?chains=mock`, src/dev/chainmock.ts). */
export interface ChainApi {
  catalog(): Promise<ChainResult<EffectDef[]>>;
  get(channelId: string): Promise<ChainResult<Chain>>;
  put(channelId: string, body: ChainPut): Promise<ChainResult<Chain>>;
  patch(channelId: string, stageId: string, body: StagePatch): Promise<ChainResult<Chain>>;
}

export type StagePatch = { enabled?: boolean; params?: Record<string, unknown> };

type Res<T> = { data?: T; error?: unknown; response: Response };
async function call<T>(req: () => Promise<Res<T>>): Promise<ChainResult<T>> {
  try {
    const r = await req();
    if (r.error !== undefined || !r.response.ok || r.data === undefined) return { ok: false, status: r.response.status, problem: r.error };
    return { ok: true, data: r.data };
  } catch {
    return { ok: false, status: 0, problem: undefined };
  }
}

const path = (channelId: string) => ({ params: { path: { channelId: channelId as ChannelId } } });
export const httpChainApi: ChainApi = {
  catalog: () => call(() => api.GET("/api/v1/effects")),
  get: (ch) => call(() => api.GET("/api/v1/channels/{channelId}/chain", path(ch))),
  put: (ch, body) => call(() => api.PUT("/api/v1/channels/{channelId}/chain", { ...path(ch), body })),
  patch: (ch, stageId, body) =>
    call(() => api.PATCH("/api/v1/channels/{channelId}/chain/stages/{stageId}", { params: { path: { channelId: ch as ChannelId, stageId } }, body })),
};

let chainApi: ChainApi = httpChainApi;
/** True while the dev mock serves the chains (it writes even though fixture data is showing). */
export const mockActive = { value: false };
export function useChainApi(api: ChainApi): void {
  chainApi = api;
}

// ---------- state ----------

export const catalog = signal<EffectDef[] | null>(null);
/** Chains read with GET (a server whose /state has no `chains`, or the dev mock). */
export const fetchedChains = signal<Record<string, Chain>>({});
/** The server's answer to our last PUT, until the matching event replaces it. */
const acked = signal<Record<string, Chain>>({});

interface Draft {
  enabled: boolean;
  stages: ChainStage[];
  seq: number;
}
const pending = signal<Record<string, Draft>>({});

/** Whether the server offers editable chains (capability `effectChains`). */
export const chainsEnabled = computed(() => !!caps.value?.effectChains);

// state.chains is a list (game..mic); indexed by channel once per state, so lookups stay cheap.
let indexed: { from: Chain[]; by: Record<string, Chain> } | null = null;
function stateChains(): Record<string, Chain> | null {
  const raw = mixer.value?.chains;
  if (!raw) return null;
  if (indexed?.from !== raw) indexed = { from: raw, by: Object.fromEntries(raw.map((c) => [c.channelId, c])) };
  return indexed.by;
}

/** The server's chain for a channel (state, else a GET), or null while unknown. */
export function serverChain(ch: string): Chain | null {
  return acked.value[ch] ?? stateChains()?.[ch] ?? fetchedChains.value[ch] ?? null;
}

export interface ChainView extends Chain {
  /** An edit is on its way to the server. */
  pending: boolean;
}

/** The chain as the editor shows it: the server's, with the local edit in flight laid over it. */
export function chainView(ch: string): ChainView | null {
  const s = serverChain(ch);
  if (!s) return null;
  const p = pending.value[ch];
  if (!p) return { ...s, pending: false };
  return { ...s, enabled: p.enabled, stages: p.stages, latencyMs: pendingLatency(p.enabled, p.stages), pending: true };
}

export const defOf = (type: string): EffectDef | undefined => catalog.value?.find((d) => d.type === type);

/**
 * Plain-language descriptions for the effects this UI knows (the catalog's own descriptions are written for
 * implementers). Effects added to the catalog later fall back to the catalog's text.
 */
const PLAIN: Record<string, string> = {
  gain: "Turns the level up or down.",
  highPass: "Cuts rumble and low hum below the cutoff.",
  lowPass: "Cuts hiss and harshness above the cutoff.",
  denoiser: "AI noise suppression for voice: takes out fans, keyboards and room noise.",
  gate: "Silences the signal when it drops below the threshold, such as between words.",
  expander: "Turns quiet noise down gently instead of cutting it off.",
  eq: "Ten bands, tone controls and presets to shape the sound.",
  compressor: "Evens out loud and quiet parts, with one knob or manual settings.",
  limiter: "Keeps peaks under the ceiling so nothing clips.",
  deEsser: "Softens sharp S and T sounds.",
  saturation: "Adds warmth and harmonics.",
};
export const describe = (def: EffectDef): string => PLAIN[def.type] ?? def.description;

/** A stage's display name: the catalog name, else its type. */
export const stageName = (type: string): string => defOf(type)?.name ?? type;

// ---------- loading ----------

let catalogLoading = false;
async function loadCatalog(): Promise<void> {
  if (catalogLoading) return;
  catalogLoading = true;
  const r = await chainApi.catalog();
  catalogLoading = false;
  if (r.ok) catalog.value = r.data;
}

const loadingChain = new Set<string>();
/** Reads a channel's chain when /state does not carry it. */
export async function ensureChain(ch: string): Promise<void> {
  if (stateChains()?.[ch] || loadingChain.has(ch)) return;
  loadingChain.add(ch);
  const r = await chainApi.get(ch);
  loadingChain.delete(ch);
  if (r.ok) fetchedChains.value = { ...fetchedChains.value, [ch]: r.data };
}

let started = false;
/** Loads the catalog whenever the server offers chains and the socket is live (again after a reconnect). */
export function startChains(): void {
  if (started) return;
  started = true;
  effect(() => {
    if (chainsEnabled.value && link.value === "live") {
      void loadCatalog();
      // a reconnect may have missed chain changes: re-read the chains that came from GET
      for (const ch of Object.keys(fetchedChains.peek())) {
        void chainApi.get(ch).then((r) => r.ok && (fetchedChains.value = { ...fetchedChains.value, [ch]: r.data }));
      }
    }
  });
  // A server event for a channel supersedes our own PUT answer.
  let last: Record<string, Chain> | null = null;
  effect(() => {
    const now = stateChains();
    if (now && last) {
      const a = acked.peek();
      let changed = false;
      const next = { ...a };
      for (const ch of Object.keys(a)) {
        if (now[ch] !== last[ch]) {
          delete next[ch];
          changed = true;
        }
      }
      if (changed) acked.value = next;
    }
    last = now;
  });
}

/** Tests only: forget answers and edits in flight. */
export function resetChainState(): void {
  acked.value = {};
  pending.value = {};
  fetchedChains.value = {};
}

// ---------- commands ----------

const sendChain = createLatest();
let seq = 0;

/** Bumped each time a failed edit is put back (the editor animates the change back). */
export const rollbacks = signal(0);

function clearPending(ch: string, mySeq: number): boolean {
  const p = pending.value[ch];
  if (!p || p.seq !== mySeq) return false;
  const next = { ...pending.value };
  delete next[ch];
  pending.value = next;
  return true;
}

/**
 * Applies a structural edit now and sends the whole chain. `what` names the edit for a failure notice
 * ("Move Limiter"). Resolves true when the server took it.
 */
export function commitChain(ch: string, enabled: boolean, stages: ChainStage[], what: string): Promise<boolean> {
  const mySeq = ++seq;
  pending.value = { ...pending.value, [ch]: { enabled, stages, seq: mySeq } };
  if (writesBlocked.value && !mockActive.value) {
    notify({ tone: "info", title: `${what}: not sent`, body: "Fixture data is showing (dev only)." });
    clearPending(ch, mySeq);
    rollbacks.value++;
    return Promise.resolve(false);
  }
  return new Promise((resolve) => {
    void sendChain(`chain/${ch}`, mySeq, async () => {
      const cur = pending.peek()[ch];
      if (!cur) return resolve(false);
      const r = await chainApi.put(ch, toPut(cur.enabled, cur.stages));
      if (r.ok) {
        acked.value = { ...acked.value, [ch]: r.data };
        if (!stateChains()?.[ch]) fetchedChains.value = { ...fetchedChains.value, [ch]: r.data };
        clearPending(ch, cur.seq);
        resolve(true);
      } else {
        // Put back only if nothing newer is waiting; a newer edit carries the whole chain anyway.
        if (clearPending(ch, cur.seq)) rollbacks.value++;
        notify({
          tone: "error",
          title: `${what} failed`,
          body: `${r.status === 0 ? "The mixer is not reachable." : describeProblem(r.problem, r.status)} The chain is back as it was.`,
        });
        resolve(false);
      }
    });
  });
}

const sendStage = createLatest();

/** A stage setting (coalesced per control while dragging). */
export function patchStage(ch: string, stageId: string, body: StagePatch, key = "enabled"): Promise<void> {
  if (writesBlocked.value && !mockActive.value) {
    notify({ tone: "info", title: "Effect setting: not sent", body: "Fixture data is showing (dev only)." });
    return Promise.resolve();
  }
  return sendStage(`stage/${ch}/${stageId}/${key}`, body, async (b) => {
    const r = await chainApi.patch(ch, stageId, b);
    if (!r.ok) {
      notify({ tone: "error", title: "Effect setting failed", body: r.status === 0 ? "The mixer is not reachable." : describeProblem(r.problem, r.status) });
      return;
    }
    // A GET-backed chain has no event to update it: take the answer (the whole chain).
    if (!stateChains()?.[ch]) fetchedChains.value = { ...fetchedChains.peek(), [ch]: r.data };
  });
}

/** The chain switch (whole chain on or off). */
export function setChainEnabled(ch: string, on: boolean): Promise<boolean> {
  const v = chainView(ch);
  if (!v) return Promise.resolve(false);
  return commitChain(ch, on, v.stages, on ? "Turn the chain on" : "Turn the chain off");
}

// ---------- undo (the last removal) ----------

interface Undo {
  ch: string;
  removed: Removed;
  notice: number;
}
export const lastRemoval = signal<Undo | null>(null);

export function rememberRemoval(ch: string, removed: Removed, notice: number): void {
  lastRemoval.value = { ch, removed, notice };
}

/** Puts the last removed stage back. Returns the channel it went back to, or null when there is nothing to undo. */
export function takeUndo(): Undo | null {
  const u = lastRemoval.value;
  if (!u) return null;
  lastRemoval.value = null;
  dismiss(u.notice);
  return u;
}

/** Puts the last removed stage back where it was. */
export function undoRemoval(): void {
  const u = takeUndo();
  if (!u) return;
  const v = chainView(u.ch);
  if (!v) return;
  const name = stageName(u.removed.stage.type);
  void commitChain(u.ch, v.enabled, restoreStage(v.stages, u.removed), `Restore ${name}`);
  announce(`${name} restored.`);
}

// ---------- announcements (one polite live region) ----------

export const announcement = signal("");
let annSeq = 0;
/** Says something once, politely. Repeating the same words still re-announces (a zero-width suffix makes it new). */
export function announce(text: string): void {
  annSeq++;
  announcement.value = text + (annSeq % 2 ? "" : "​");
}

// ---------- meters ----------

/** Live values for one stage from a meter frame, or null when the frame has none. */
export function stageMeter(m: Meters | null, ch: string, stageId: string): StageMeter | null {
  return m?.stages?.[ch]?.[stageId] ?? null;
}

/** The channel's raw input level (pre-chain) from a meter frame. */
export function inputLevel(m: Meters | null, ch: string): number {
  if (!m) return 0;
  const v = (m as unknown as Record<string, unknown>)[ch];
  return typeof v === "number" ? v : 0;
}

export { chainKind, interactive };
