// Effect chains: the pure part. Types for the /api/v1 effect-chain contract, the edits the editor makes to a chain
// (move, insert, remove, restore, duplicate), what the add-effect picker offers, the ordering hints and the slider
// scale mapping. No audio math: latencies, defaults, ranges and allowed placements all come from the server's catalog
// and chain; the functions here only rearrange them.

export type EffectScale = "linear" | "log" | "db";
export type ChainKind = "mic" | "app";

export interface EffectParam {
  key: string;
  label: string;
  unit: string;
  min: number;
  max: number;
  default: number;
  step: number;
  scale: EffectScale;
}

export interface EffectDef {
  type: string;
  name: string;
  category: string;
  description: string;
  allowedOn: ChainKind[];
  singleton: boolean;
  latencyMs: number;
  params: EffectParam[];
}

export interface ChainStage {
  id: string;
  type: string;
  enabled: boolean;
  params: Record<string, number>;
  latencyMs: number;
}

export interface Chain {
  channelId: string;
  enabled: boolean;
  stages: ChainStage[];
  latencyMs: number;
  maxStages: number;
}

/** PUT /channels/{id}/chain: a full replace. A stage without an id is new; the server assigns one. */
export interface ChainPut {
  enabled?: boolean;
  stages: { id?: string; type: string; enabled: boolean; params?: Record<string, number> }[];
}

/** Live values per stage (meters frame). Every field is optional: a stage reports what it has. */
export interface StageMeter {
  in?: number;
  out?: number;
  gainReductionDb?: number;
  gateOpen?: boolean;
  active?: boolean;
}

/** Stages created in the editor carry a local id until the server answers with its own. */
export const TEMP_PREFIX = "new:";
export const isTemp = (id: string): boolean => id.startsWith(TEMP_PREFIX);
let tempSeq = 0;
export const tempId = (): string => `${TEMP_PREFIX}${++tempSeq}`;

export const chainKind = (channelId: string): ChainKind => (channelId === "mic" ? "mic" : "app");

// ---------- edits (pure: each returns a new array, the input is never touched) ----------

/** Moves the stage at `from` to index `to` (indices in the stage list, end caps excluded). Out of range: unchanged. */
export function moveStage(stages: readonly ChainStage[], from: number, to: number): ChainStage[] {
  const n = stages.length;
  if (from < 0 || from >= n || to < 0 || to >= n || from === to) return stages.slice();
  const next = stages.slice();
  const [s] = next.splice(from, 1);
  next.splice(to, 0, s!);
  return next;
}

/** A new stage of `def`, on, at its catalog defaults. */
export function newStage(def: EffectDef, id = tempId()): ChainStage {
  const params: Record<string, number> = {};
  for (const p of def.params) params[p.key] = p.default;
  return { id, type: def.type, enabled: true, params, latencyMs: def.latencyMs };
}

/** Inserts `stage` at index `at` (clamped: anything past the end appends). */
export function insertStage(stages: readonly ChainStage[], at: number, stage: ChainStage): ChainStage[] {
  const next = stages.slice();
  next.splice(Math.max(0, Math.min(at, next.length)), 0, stage);
  return next;
}

export interface Removed {
  stage: ChainStage;
  index: number;
}

/** Removes one stage; `removed` is what undo needs to put it back. Unknown id: unchanged, removed null. */
export function removeStage(stages: readonly ChainStage[], id: string): { stages: ChainStage[]; removed: Removed | null } {
  const index = stages.findIndex((s) => s.id === id);
  if (index < 0) return { stages: stages.slice(), removed: null };
  const next = stages.slice();
  const [stage] = next.splice(index, 1);
  return { stages: next, removed: { stage: stage!, index } };
}

/**
 * Undo of a remove: the stage goes back where it was (or at the end if the chain got shorter), with its type, switch
 * and settings. It gets a new local id: the server assigns ids, and the old one no longer exists there.
 */
export function restoreStage(stages: readonly ChainStage[], r: Removed): ChainStage[] {
  return insertStage(stages, r.index, { ...r.stage, params: { ...r.stage.params }, id: tempId() });
}

/** A copy of a stage (same type, switch and settings) right after it. */
export function duplicateStage(stages: readonly ChainStage[], id: string): ChainStage[] {
  const i = stages.findIndex((s) => s.id === id);
  if (i < 0) return stages.slice();
  const s = stages[i]!;
  return insertStage(stages, i + 1, { ...s, params: { ...s.params }, id: tempId() });
}

/** Sets one stage's switch. */
export function setStageEnabled(stages: readonly ChainStage[], id: string, enabled: boolean): ChainStage[] {
  return stages.map((s) => (s.id === id ? { ...s, enabled } : s));
}

/** The PUT body for a chain as the editor shows it. Local ids are left out so the server assigns real ones. */
export function toPut(enabled: boolean, stages: readonly ChainStage[]): ChainPut {
  return {
    enabled,
    stages: stages.map((s) => ({ ...(isTemp(s.id) ? {} : { id: s.id }), type: s.type, enabled: s.enabled, params: { ...s.params } })),
  };
}

/**
 * The latency shown while an edit is on its way: the server's per-stage figures for the stages that are on. Once the
 * server answers, its own `chain.latencyMs` is shown instead.
 */
export function pendingLatency(enabled: boolean, stages: readonly ChainStage[]): number {
  if (!enabled) return 0;
  return stages.reduce((t, s) => t + (s.enabled ? s.latencyMs : 0), 0);
}

// ---------- the add-effect picker ----------

export type PickReason = "notAllowed" | "singleton" | "full";

export interface PickEntry {
  def: EffectDef;
  /** Why it cannot be added here, or null. */
  reason: PickReason | null;
  /** The reason in words, for the row and its accessible description. */
  why: string | null;
}

export interface PickGroup {
  category: string;
  entries: PickEntry[];
}

const KIND_WORD: Record<ChainKind, string> = { mic: "the mic", app: "app channels" };

/** What the picker offers on one chain, grouped by catalog category (catalog order is kept). */
export function pickerGroups(catalog: readonly EffectDef[], stages: readonly ChainStage[], kind: ChainKind, maxStages: number): PickGroup[] {
  const full = stages.length >= maxStages;
  const groups: PickGroup[] = [];
  for (const def of catalog) {
    let reason: PickReason | null = null;
    let why: string | null = null;
    if (!def.allowedOn.includes(kind)) {
      reason = "notAllowed";
      why = `Only on ${def.allowedOn.map((k) => KIND_WORD[k]).join(" and ") || "other channels"}`;
    } else if (def.singleton && stages.some((s) => s.type === def.type)) {
      reason = "singleton";
      why = "Already in this chain (one per chain)";
    } else if (full) {
      reason = "full";
      why = `The chain is full (${maxStages} stages)`;
    }
    let g = groups.find((x) => x.category === def.category);
    if (!g) groups.push((g = { category: def.category, entries: [] }));
    g.entries.push({ def, reason, why });
  }
  return groups;
}

// ---------- ordering hints (advice only: nothing here ever blocks an order) ----------

export interface Hint {
  /** The stage the hint is about. */
  stageId: string;
  text: string;
  /** A one-click way to follow it: the index to move the stage to. */
  suggestIndex: number;
  /** Label for that action. */
  action: string;
}

/**
 * Usual-practice hints for the current order. Only stages that are on are judged (a bypassed stage changes nothing).
 * Each rule names one stage and one suggested place; the editor shows them as advice with an optional fix.
 */
export function orderingHints(stages: readonly ChainStage[]): Hint[] {
  const on = stages.filter((s) => s.enabled);
  const idx = (s: ChainStage) => stages.indexOf(s);
  const hints: Hint[] = [];

  // A limiter catches peaks: anything after it can push the level past its ceiling again.
  const limiters = on.filter((s) => s.type === "limiter");
  const lastLim = limiters[limiters.length - 1];
  if (lastLim && on[on.length - 1] !== lastLim) {
    hints.push({ stageId: lastLim.id, text: "Limiter usually goes last, so nothing after it can raise the peaks again.", suggestIndex: stages.length - 1, action: "Move to end" });
  }

  // The denoiser hears noise best before anything shapes the level or the tone.
  const den = on.find((s) => s.type === "denoiser");
  if (den) {
    const shapers = on.filter((s) => ["gate", "expander", "compressor", "eq", "saturation", "deEsser"].includes(s.type) && idx(s) < idx(den));
    if (shapers.length > 0) {
      const target = Math.min(...shapers.map(idx));
      hints.push({ stageId: den.id, text: "Denoiser works best early, before the gate, EQ and compressor.", suggestIndex: target, action: "Move earlier" });
    }
  }

  // A gate after a compressor sees a raised noise floor and opens on it.
  const comp = on.find((s) => s.type === "compressor");
  const gate = on.find((s) => s.type === "gate" || s.type === "expander");
  if (comp && gate && idx(gate) > idx(comp)) {
    hints.push({ stageId: gate.id, text: `${gate.type === "gate" ? "Gate" : "Expander"} usually goes before the compressor, which lifts the noise it should close on.`, suggestIndex: idx(comp), action: "Move before compressor" });
  }

  // Rumble removed first, so the compressor does not react to it.
  const hp = on.find((s) => s.type === "highPass");
  if (comp && hp && idx(hp) > idx(comp)) {
    hints.push({ stageId: hp.id, text: "High-pass usually goes before the compressor, so rumble does not trigger it.", suggestIndex: idx(comp), action: "Move before compressor" });
  }
  return hints;
}

// ---------- parameter scales ----------

/** Slider resolution for log parameters (positions 0..LOG_STEPS). */
export const LOG_STEPS = 1000;

/** Position of a value on its slider: log parameters map log(value) evenly; linear and dB are the value itself. */
export function toSlider(p: EffectParam, v: number): number {
  if (p.scale === "log" && p.min > 0 && p.max > p.min) {
    const t = (Math.log(clampTo(v, p)) - Math.log(p.min)) / (Math.log(p.max) - Math.log(p.min));
    return Math.round(t * LOG_STEPS);
  }
  return clampTo(v, p);
}

/** Inverse of toSlider, snapped to the parameter's step and range. */
export function fromSlider(p: EffectParam, pos: number): number {
  if (p.scale === "log" && p.min > 0 && p.max > p.min) {
    const v = Math.exp(Math.log(p.min) + (pos / LOG_STEPS) * (Math.log(p.max) - Math.log(p.min)));
    return snap(p, v);
  }
  return snap(p, pos);
}

/** Slider attributes for a parameter. */
export function sliderRange(p: EffectParam): { min: number; max: number; step: number } {
  if (p.scale === "log" && p.min > 0 && p.max > p.min) return { min: 0, max: LOG_STEPS, step: 1 };
  return { min: p.min, max: p.max, step: p.step > 0 ? p.step : (p.max - p.min) / 100 };
}

const clampTo = (v: number, p: EffectParam) => Math.min(p.max, Math.max(p.min, v));

export function snap(p: EffectParam, v: number): number {
  const step = p.step > 0 ? p.step : 0;
  const s = step ? Math.round((v - p.min) / step) * step + p.min : v;
  // round away float noise from the step arithmetic (0.1 * 3 = 0.30000000000000004)
  const digits = stepDigits(p);
  return clampTo(Number(s.toFixed(digits)), p);
}

/** Decimal places a parameter is shown with, from its step. */
export function stepDigits(p: EffectParam): number {
  if (!(p.step > 0) || Number.isInteger(p.step)) return 0;
  const s = String(p.step);
  const e = s.indexOf("e-");
  if (e >= 0) return Number(s.slice(e + 2));
  return Math.min(4, s.split(".")[1]?.length ?? 0);
}

/** The parameter a node shows in its footer: the first one in the schema (the catalog lists the main one first). */
export const keyParam = (def: EffectDef | undefined): EffectParam | undefined => def?.params[0];

// ---------- the inspector layout, from the schema ----------

export interface ParamControl {
  param: EffectParam;
  /** knob for the one-knob compressor amount, a slider otherwise */
  control: "knob" | "slider";
  /** slider attributes (log parameters move evenly in log(value)) */
  min: number;
  max: number;
  step: number;
}

export interface InspectorLayout {
  view: "eq" | "compressor" | "gate" | "generic" | "none";
  /** shown at once */
  main: ParamControl[];
  /** behind a disclosure (Advanced, or Timing and range for the gate) */
  more: ParamControl[];
  moreLabel: string;
}

const ctl = (p: EffectParam, control: "knob" | "slider" = "slider"): ParamControl => ({ param: p, control, ...sliderRange(p) });
const isThreshold = (p: EffectParam) => p.key.toLowerCase().includes("threshold");

/**
 * Which controls a stage's editor shows, generated from the catalog schema. EQ adds the channel curve; a compressor
 * with an `amount` shows one knob with the rest under Advanced; a gate or expander leads with its threshold (drawn
 * over the live level) with the rest under Timing and range; anything else lists every parameter as a slider.
 */
export function inspectorLayout(type: string, params: readonly EffectParam[]): InspectorLayout {
  if (type === "eq") return { view: "eq", main: params.map((p) => ctl(p)), more: [], moreLabel: "" };
  if (type === "compressor" && params.some((p) => p.key === "amount")) {
    return { view: "compressor", main: params.filter((p) => p.key === "amount").map((p) => ctl(p, "knob")), more: params.filter((p) => p.key !== "amount").map((p) => ctl(p)), moreLabel: "Advanced" };
  }
  if ((type === "gate" || type === "expander") && params.some(isThreshold)) {
    const thr = params.find(isThreshold)!;
    return { view: "gate", main: [ctl(thr)], more: params.filter((p) => p !== thr).map((p) => ctl(p)), moreLabel: "Timing and range" };
  }
  if (params.length === 0) return { view: "none", main: [], more: [], moreLabel: "" };
  return { view: "generic", main: params.map((p) => ctl(p)), more: [], moreLabel: "" };
}
