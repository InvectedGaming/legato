// Effect chains: the pure part. Types for the /api/v1 effect-chain contract, the edits the editor makes to a chain
// (move, insert, remove, restore, duplicate), what the add-effect picker offers, the ordering hints and the slider
// scale mapping. No audio math: latencies, defaults, ranges and allowed placements all come from the server's catalog
// and chain; the functions here only rearrange them.

import type { components } from "@client";

type Sch = components["schemas"];
export type EffectParam = Sch["EffectParam"];
export type EffectDef = Sch["Effect"];
export type ChainStage = Sch["ChainStage"];
export type Chain = Sch["Chain"];
/** PUT /channels/{id}/chain: a full replace. A stage without an id is new; the server assigns one. */
export type ChainPut = Sch["ChainUpdate"];
export type StageMeter = Sch["StageMeters"];
export type ChainKind = Sch["ChainChannelKind"];

/** A number parameter with its range resolved (the catalog gives null ranges only for non-number types). */
export interface NumParam {
  key: string;
  label: string;
  unit: string;
  min: number;
  max: number;
  default: number;
  step: number;
  scale: EffectParam["scale"];
}

export const isNumParam = (p: EffectParam): boolean => p.type === "number" && p.min !== null && p.max !== null;

/** A number parameter's range as numbers (callers check isNumParam first). */
export function numParam(p: EffectParam): NumParam {
  const min = p.min ?? 0;
  const max = p.max ?? 1;
  return { key: p.key, label: p.label, unit: p.unit, min, max, default: typeof p.default === "number" ? p.default : min, step: p.step ?? 0, scale: p.scale };
}

/** A stage's number parameter (its default when the stage has none or something else). */
export function numValue(stage: ChainStage, p: EffectParam): number {
  const v = stage.params[p.key];
  return typeof v === "number" ? v : numParam(p).default;
}

/** Catalog categories are ids ("dynamics"); shown with a capital. */
export const categoryLabel = (c: string): string => (c ? c[0]!.toUpperCase() + c.slice(1) : c);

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
  const params: Record<string, unknown> = {};
  for (const p of def.params) params[p.key] = structuredClone(p.default);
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
  return insertStage(stages, r.index, { ...r.stage, params: structuredClone(r.stage.params), id: tempId() });
}

/** A copy of a stage (same type, switch and settings) right after it. */
export function duplicateStage(stages: readonly ChainStage[], id: string): ChainStage[] {
  const i = stages.findIndex((s) => s.id === id);
  if (i < 0) return stages.slice();
  const s = stages[i]!;
  return insertStage(stages, i + 1, { ...s, params: structuredClone(s.params), id: tempId() });
}

/** Sets one stage's switch. */
export function setStageEnabled(stages: readonly ChainStage[], id: string, enabled: boolean): ChainStage[] {
  return stages.map((s) => (s.id === id ? { ...s, enabled } : s));
}

/**
 * The PUT body for a chain as the editor shows it. An existing stage is sent by id (the server keeps its state); a stage
 * made here (added, duplicated, restored by undo) is sent without id and with its params, so the server creates it.
 */
export function toPut(enabled: boolean, stages: readonly ChainStage[]): ChainPut {
  return {
    enabled,
    stages: stages.map((s) => (isTemp(s.id) ? { type: s.type, enabled: s.enabled, params: structuredClone(s.params) } : { id: s.id, type: s.type, enabled: s.enabled })),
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

const isLog = (p: NumParam) => p.scale === "log" && p.min > 0 && p.max > p.min;

/** Position of a value on its slider: log parameters map log(value) evenly; linear and dB are the value itself. */
export function toSlider(p: NumParam, v: number): number {
  if (isLog(p)) {
    const t = (Math.log(clampTo(v, p)) - Math.log(p.min)) / (Math.log(p.max) - Math.log(p.min));
    return Math.round(t * LOG_STEPS);
  }
  return clampTo(v, p);
}

/** Inverse of toSlider, snapped to the parameter step and range. */
export function fromSlider(p: NumParam, pos: number): number {
  if (isLog(p)) return snap(p, Math.exp(Math.log(p.min) + (pos / LOG_STEPS) * (Math.log(p.max) - Math.log(p.min))));
  return snap(p, pos);
}

/** Slider attributes for a parameter. */
export function sliderRange(p: NumParam): { min: number; max: number; step: number } {
  if (isLog(p)) return { min: 0, max: LOG_STEPS, step: 1 };
  return { min: p.min, max: p.max, step: p.step > 0 ? p.step : (p.max - p.min) / 100 };
}

const clampTo = (v: number, p: NumParam) => Math.min(p.max, Math.max(p.min, v));

export function snap(p: NumParam, v: number): number {
  const step = p.step > 0 ? p.step : 0;
  const s = step ? Math.round((v - p.min) / step) * step + p.min : v;
  // round away float noise from the step arithmetic (0.1 * 3 = 0.30000000000000004)
  return clampTo(Number(s.toFixed(stepDigits(p))), p);
}

/** Decimal places a parameter is shown with, from its step. */
export function stepDigits(p: NumParam): number {
  if (!(p.step > 0) || Number.isInteger(p.step)) return 0;
  const s = String(p.step);
  const e = s.indexOf("e-");
  if (e >= 0) return Number(s.slice(e + 2));
  return Math.min(4, s.split(".")[1]?.length ?? 0);
}

/** The values of a number parameter with only a few steps (a filter slope: 12 or 24), or null for a continuous one. */
export function discreteValues(p: NumParam): number[] | null {
  if (!(p.step > 0)) return null;
  const n = Math.round((p.max - p.min) / p.step);
  if (n < 1 || n > 3) return null;
  return Array.from({ length: n + 1 }, (_, i) => Number((p.min + i * p.step).toFixed(stepDigits(p))));
}

/** The parameter a node shows in its footer: the first number parameter (the catalog lists the main one first). */
export const keyParam = (def: EffectDef | undefined): EffectParam | undefined => def?.params.find(isNumParam);

// ---------- the inspector layout, from the schema ----------

export interface ParamControl {
  param: EffectParam;
  /** knob: the one-knob compressor amount; slider: a continuous number; choice: an enum or a number with 2 to 4 values */
  control: "knob" | "slider" | "choice";
  /** for choice: the values in order */
  options?: (string | number)[];
}

export interface InspectorLayout {
  view: "eq" | "compressor" | "gate" | "generic" | "none";
  /** shown at once */
  main: ParamControl[];
  /** behind a disclosure */
  more: ParamControl[];
  moreLabel: string;
  /** the compressor mode switch, when it has one */
  mode?: EffectParam;
}

function control(p: EffectParam): ParamControl | null {
  if (p.type === "enum") return p.options?.length ? { param: p, control: "choice", options: p.options } : null;
  if (!isNumParam(p)) return null; // eqBands and preset belong to the EQ view
  const d = discreteValues(numParam(p));
  return d ? { param: p, control: "choice", options: d } : { param: p, control: "slider" };
}
const controls = (ps: readonly EffectParam[]) => ps.map(control).filter((c): c is ParamControl => c !== null);
const isThreshold = (p: EffectParam) => p.key.toLowerCase().includes("threshold");

/**
 * Which controls a stage editor shows, generated from the catalog schema. EQ adds the curve and presets; a compressor
 * with a mode and an amount shows the mode, one Amount knob in simple mode with the manual settings tucked away (or
 * the manual settings in manual mode); a gate or expander leads with its threshold (drawn over the live level) with
 * the rest under Timing and range; anything else lists its parameters (sliders, or a choice for enums and few-step numbers).
 */
export function inspectorLayout(type: string, params: readonly EffectParam[], values: Record<string, unknown> = {}): InspectorLayout {
  if (type === "eq") return { view: "eq", main: controls(params), more: [], moreLabel: "" };
  const amount = params.find((p) => p.key === "amount" && isNumParam(p));
  if (type === "compressor" && amount) {
    const mode = params.find((p) => p.key === "mode" && p.type === "enum");
    const manual = !!mode && values[mode.key] === "manual";
    const rest = controls(params.filter((p) => p !== amount && p !== mode));
    if (manual) return { view: "compressor", main: rest, more: [], moreLabel: "", mode };
    return { view: "compressor", main: [{ param: amount, control: "knob" }], more: rest, moreLabel: mode ? "Manual settings" : "Advanced", mode };
  }
  if ((type === "gate" || type === "expander") && params.some((p) => isThreshold(p) && isNumParam(p))) {
    const thr = params.find((p) => isThreshold(p) && isNumParam(p))!;
    return { view: "gate", main: controls([thr]), more: controls(params.filter((p) => p !== thr)), moreLabel: "Timing and range" };
  }
  const all = controls(params);
  if (all.length === 0) return { view: "none", main: [], more: [], moreLabel: "" };
  return { view: "generic", main: all, more: [], moreLabel: "" };
}
