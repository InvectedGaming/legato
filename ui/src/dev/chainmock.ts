// DEV ONLY (imported behind import.meta.env.DEV). An in-memory stand-in for the effect-chain endpoints, so the editor
// can be built and break-tested before a server offers them: `npm run dev` with ?chains=mock (combine with ?data=worst).
//   &fail=409     every PUT fails with 409 stage_not_allowed (rollback path)
//   &fail=random  a third of PUTs fail
//   &stages=16    start the mic chain with 16 stages (the maximum)
//   &bypass=all   every stage bypassed
//   &long=1       long effect names
import { effect } from "@preact/signals";
import type { Meters } from "@client";
import { fetchedChains, mockActive, useChainApi, type ChainApi, type ChainResult } from "../lib/chainstore";
import { newStage, type Chain, type ChainStage, type EffectDef, type StageMeter } from "../lib/chains";
import { setMeterDecorator } from "../lib/meters";
import { info } from "../lib/store";

const P = (key: string, label: string, unit: string, min: number, max: number, def: number, step: number, scale: "linear" | "log" | "db" = "linear") =>
  ({ key, label, unit, min, max, default: def, step, scale });

export const MOCK_CATALOG: EffectDef[] = [
  { type: "gain", name: "Gain", category: "Level", description: "Trim the level up or down.", allowedOn: ["mic", "app"], singleton: false, latencyMs: 0, params: [P("gainDb", "Gain", "dB", -24, 24, 0, 0.5, "db")] },
  { type: "highPass", name: "High-pass", category: "Tone", description: "Cuts rumble and desk thumps below the cutoff.", allowedOn: ["mic", "app"], singleton: false, latencyMs: 0, params: [P("frequencyHz", "Cutoff", "Hz", 20, 400, 80, 1, "log")] },
  { type: "lowPass", name: "Low-pass", category: "Tone", description: "Cuts hiss and harshness above the cutoff.", allowedOn: ["mic", "app"], singleton: false, latencyMs: 0, params: [P("frequencyHz", "Cutoff", "Hz", 2000, 20000, 16000, 10, "log")] },
  { type: "eq", name: "EQ", category: "Tone", description: "Ten bands with presets. The first EQ stage is the channel EQ.", allowedOn: ["mic", "app"], singleton: false, latencyMs: 0, params: [] },
  { type: "deEsser", name: "De-esser", category: "Tone", description: "Softens sharp S and T sounds.", allowedOn: ["mic", "app"], singleton: false, latencyMs: 0, params: [P("frequencyHz", "Frequency", "Hz", 3000, 10000, 6000, 10, "log"), P("thresholdDb", "Threshold", "dB", -60, 0, -30, 1, "db")] },
  { type: "denoiser", name: "Denoiser", category: "Cleanup", description: "AI noise suppression (RNNoise) for voice.", allowedOn: ["mic"], singleton: true, latencyMs: 10, params: [P("strength", "Strength", "%", 0, 100, 100, 1)] },
  { type: "gate", name: "Gate", category: "Cleanup", description: "Silences the signal between words.", allowedOn: ["mic", "app"], singleton: false, latencyMs: 0, params: [P("thresholdDb", "Threshold", "dB", -80, 0, -50, 1, "db"), P("attackMs", "Attack", "ms", 0.1, 50, 1, 0.1, "log"), P("holdMs", "Hold", "ms", 0, 1000, 100, 10), P("releaseMs", "Release", "ms", 5, 2000, 150, 5, "log"), P("rangeDb", "Range", "dB", -90, 0, -60, 1, "db")] },
  { type: "expander", name: "Expander", category: "Cleanup", description: "Turns quiet noise down gently instead of muting it.", allowedOn: ["mic", "app"], singleton: false, latencyMs: 0, params: [P("thresholdDb", "Threshold", "dB", -80, 0, -45, 1, "db"), P("ratio", "Ratio", ":1", 1, 8, 2, 0.1)] },
  { type: "compressor", name: "Compressor", category: "Dynamics", description: "Evens out loud and quiet parts.", allowedOn: ["mic", "app"], singleton: false, latencyMs: 0, params: [P("amount", "Amount", "%", 0, 100, 50, 1), P("thresholdDb", "Threshold", "dB", -60, 0, -18, 0.5, "db"), P("ratio", "Ratio", ":1", 1, 20, 3, 0.1), P("attackMs", "Attack", "ms", 0.1, 100, 5, 0.1, "log"), P("releaseMs", "Release", "ms", 10, 2000, 120, 5, "log"), P("makeupDb", "Makeup", "dB", 0, 24, 0, 0.5, "db")] },
  { type: "limiter", name: "Limiter", category: "Dynamics", description: "Keeps peaks under the ceiling so nothing clips.", allowedOn: ["mic", "app"], singleton: false, latencyMs: 1.5, params: [P("ceilingDb", "Ceiling", "dB", -24, 0, -1, 0.1, "db"), P("releaseMs", "Release", "ms", 1, 1000, 50, 1, "log")] },
  { type: "saturation", name: "Saturation", category: "Color", description: "Adds warmth and harmonics.", allowedOn: ["mic", "app"], singleton: false, latencyMs: 0, params: [P("driveDb", "Drive", "dB", 0, 24, 6, 0.5, "db"), P("mix", "Mix", "%", 0, 100, 50, 1)] },
];

const LONG: Record<string, string> = {
  compressor: "Optical Leveling Amplifier Compressor (Vintage Program-Dependent)",
  deEsser: "Sibilance Controller",
  saturation: "Tape Saturation and Harmonic Exciter (Warm)",
};

let ids = 0;
const sid = (type: string) => `${type}-${++ids}`;
const def = (t: string) => MOCK_CATALOG.find((d) => d.type === t)!;
const mk = (t: string, enabled = true): ChainStage => ({ ...newStage(def(t), sid(t)), enabled });
const latency = (c: Chain) => (c.enabled ? c.stages.reduce((n, s) => n + (s.enabled ? s.latencyMs : 0), 0) : 0);

export function installChainMock(q: URLSearchParams): void {
  mockActive.value = true;
  const fail = q.get("fail");
  const many = Number(q.get("stages") ?? 0);
  const allOff = q.get("bypass") === "all";
  if (q.get("long")) for (const d of MOCK_CATALOG) if (LONG[d.type]) d.name = LONG[d.type]!;

  const micTypes = ["gain", "highPass", "denoiser", "gate", "eq", "compressor", "limiter"];
  const filler = ["gain", "highPass", "lowPass", "deEsser", "gate", "expander", "compressor", "saturation", "eq"];
  const micStages = micTypes.map((t) => mk(t, !allOff && t !== "highPass"));
  while (many && micStages.length < many) micStages.splice(micStages.length - 1, 0, mk(filler[micStages.length % filler.length]!, !allOff));
  const chains: Record<string, Chain> = {
    mic: { channelId: "mic", enabled: true, stages: micStages, latencyMs: 0, maxStages: 16 },
  };
  for (const ch of ["game", "chat", "media", "aux"]) {
    chains[ch] = { channelId: ch, enabled: ch !== "aux", stages: [mk("eq", !allOff), mk("limiter", !allOff)], latencyMs: 0, maxStages: 16 };
  }
  for (const c of Object.values(chains)) c.latencyMs = latency(c);

  const later = <T>(v: ChainResult<T>, ms = 160) => new Promise<ChainResult<T>>((r) => setTimeout(() => r(v), ms));
  const problem = (status: number, code: string, detail: string) => ({ ok: false as const, status, problem: { type: "about:blank", title: code, status, detail, code } });

  const api: ChainApi = {
    catalog: () => later({ ok: true, data: MOCK_CATALOG }),
    get: (ch) => (chains[ch] ? later({ ok: true, data: structuredClone(chains[ch]) }) : later(problem(404, "not_found", `No channel ${ch}.`))),
    put: (ch, body) => {
      const cur = chains[ch];
      if (!cur) return later(problem(404, "not_found", `No channel ${ch}.`));
      if (fail === "409" || (fail === "random" && Math.random() < 0.34)) return later(problem(409, "stage_not_allowed", "The denoiser runs on the mic only."), 300);
      if (body.stages.length > cur.maxStages) return later(problem(400, "validation_failed", `At most ${cur.maxStages} stages.`));
      const stages = body.stages.map((s) => {
        const old = s.id ? cur.stages.find((x) => x.id === s.id) : undefined;
        const d = def(s.type);
        return { id: old?.id ?? sid(s.type), type: s.type, enabled: s.enabled, params: { ...(old?.params ?? {}), ...(s.params ?? {}) }, latencyMs: d.latencyMs };
      });
      const next: Chain = { ...cur, enabled: body.enabled ?? cur.enabled, stages, latencyMs: 0 };
      next.latencyMs = latency(next);
      chains[ch] = next;
      return later({ ok: true, data: structuredClone(next) }).then((r) => {
        fetchedChains.value = { ...fetchedChains.value, [ch]: structuredClone(next) };
        return r;
      });
    },
    patch: (ch, id, body) => {
      const cur = chains[ch];
      const s = cur?.stages.find((x) => x.id === id);
      if (!cur || !s) return later(problem(404, "not_found", "No such stage."));
      const next = { ...s, enabled: body.enabled ?? s.enabled, params: { ...s.params, ...(body.params ?? {}) } };
      cur.stages = cur.stages.map((x) => (x.id === id ? next : x));
      cur.latencyMs = latency(cur);
      return later({ ok: true, data: structuredClone(next) }, 60).then((r) => {
        fetchedChains.value = { ...fetchedChains.value, [ch]: structuredClone(cur) };
        return r;
      });
    },
  };
  useChainApi(api);

  // The capability, as a server with chains would report it.
  effect(() => {
    const v = info.value;
    if (v && !(v.capabilities as { effectChains?: boolean }).effectChains) {
      info.value = { ...v, capabilities: { ...v.capabilities, effectChains: true } as typeof v.capabilities };
    }
  });

  // Per-stage meters, made up from the channel level so the readouts move.
  let t = 0;
  setMeterDecorator((m: Meters) => {
    t += 0.04;
    const stages: Record<string, Record<string, StageMeter>> = {};
    for (const [ch, c] of Object.entries(chains)) {
      let lvl = (m as unknown as Record<string, number>)[ch] ?? 0;
      const per: Record<string, StageMeter> = {};
      for (const s of c.stages) {
        const on = c.enabled && s.enabled;
        const m1: StageMeter = { in: lvl, active: on };
        if (on && (s.type === "compressor" || s.type === "limiter" || s.type === "deEsser")) m1.gainReductionDb = Math.max(0, (s.type === "limiter" ? 2 : 7) * Math.sin(t * 3 + s.id.length));
        if (on && (s.type === "gate" || s.type === "expander")) {
          m1.gateOpen = Math.sin(t * 2) > -0.3;
          m1.gainReductionDb = m1.gateOpen ? 0 : 42;
        }
        if (on && m1.gainReductionDb) lvl = Math.max(0, lvl - m1.gainReductionDb / 60);
        m1.out = lvl;
        per[s.id] = m1;
      }
      stages[ch] = per;
    }
    return { ...m, stages } as Meters;
  });
}
