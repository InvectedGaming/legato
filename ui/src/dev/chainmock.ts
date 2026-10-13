// DEV ONLY (imported behind import.meta.env.DEV). An in-memory stand-in for the effect-chain endpoints, for building and
// break-testing the editor against a server without chains: `npm run dev` with ?chains=mock (combine with ?data=worst).
// It serves the real catalog (spec/effects.catalog.json) and its default chains.
//   &fail=409     every PUT fails with 409 stage_not_allowed (rollback path)
//   &fail=random  a third of PUTs fail
//   &stages=16    start the mic chain with 16 stages (the maximum)
//   &bypass=all   every stage bypassed
//   &long=1       long effect names
import { effect } from "@preact/signals";
import type { Meters } from "@client";
import spec from "../../../spec/effects.catalog.json";
import { fetchedChains, mockActive, useChainApi, type ChainApi, type ChainResult } from "../lib/chainstore";
import { newStage, type Chain, type ChainStage, type EffectDef, type StageMeter } from "../lib/chains";
import { setMeterDecorator } from "../lib/meters";
import { info } from "../lib/store";

const CATALOG = structuredClone(spec.effects) as unknown as EffectDef[];

const LONG: Record<string, string> = {
  compressor: "Optical Leveling Amplifier Compressor (Vintage Program-Dependent)",
  deEsser: "Sibilance Controller",
  saturation: "Tape Saturation and Harmonic Exciter (Warm)",
};

let ids = 0;
const def = (t: string) => CATALOG.find((d) => d.type === t)!;
const mk = (ch: string, t: string, enabled = true, id = `${ch}-${t.toLowerCase()}-${(++ids).toString(16).padStart(6, "0")}`): ChainStage => ({ ...newStage(def(t), id), enabled });
const latency = (c: Chain) => (c.enabled ? c.stages.reduce((n, s) => n + (s.enabled ? s.latencyMs : 0), 0) : 0);

export function installChainMock(q: URLSearchParams): void {
  mockActive.value = true;
  const fail = q.get("fail");
  const many = Number(q.get("stages") ?? 0);
  const allOff = q.get("bypass") === "all";
  if (q.get("long")) for (const d of CATALOG) if (LONG[d.type]) d.name = LONG[d.type]!;

  const chains: Record<string, Chain> = {};
  const dm = spec.defaultChains.mic;
  const micStages = dm.stages.map((s) => mk("mic", s.type, !allOff && s.enabled, s.id));
  const filler = ["gain", "lowPass", "deEsser", "expander", "saturation", "eq", "gate", "compressor", "highPass"];
  while (many && micStages.length < many) micStages.splice(micStages.length - 1, 0, mk("mic", filler[micStages.length % filler.length]!, !allOff));
  chains.mic = { channelId: "mic", enabled: true, stages: micStages, latencyMs: 0, maxStages: spec.maxStages };
  for (const ch of ["game", "chat", "media", "aux"] as const) {
    chains[ch] = {
      channelId: ch,
      enabled: ch !== "aux",
      stages: spec.defaultChains.app.stages.map((s) => mk(ch, s.type, !allOff, s.id.replace("{channel}", ch))),
      latencyMs: 0,
      maxStages: spec.maxStages,
    };
  }
  for (const c of Object.values(chains)) c.latencyMs = latency(c);

  const later = <T>(v: ChainResult<T>, ms = 160) => new Promise<ChainResult<T>>((r) => setTimeout(() => r(v), ms));
  const problem = (status: number, code: string, detail: string) => ({ ok: false as const, status, problem: { type: "about:blank", title: code, status, detail, code } });
  const publish = (ch: string) => (fetchedChains.value = { ...fetchedChains.value, [ch]: structuredClone(chains[ch]!) });

  const api: ChainApi = {
    catalog: () => later({ ok: true, data: CATALOG }),
    get: (ch) => (chains[ch] ? later({ ok: true, data: structuredClone(chains[ch]) }) : later(problem(404, "not_found", `No channel ${ch}.`))),
    put: (ch, body) => {
      const cur = chains[ch];
      if (!cur) return later(problem(404, "not_found", `No channel ${ch}.`));
      if (fail === "409" || (fail === "random" && Math.random() < 0.34)) return later(problem(409, "stage_not_allowed", "A second stage of a singleton type is not allowed."), 300);
      if (body.stages.length > cur.maxStages) return later(problem(400, "validation_failed", `At most ${cur.maxStages} stages.`));
      const stages = body.stages.map((s) => {
        const old = s.id ? cur.stages.find((x) => x.id === s.id) : undefined;
        const base = old ?? mk(ch, s.type);
        return { ...base, enabled: s.enabled, params: { ...base.params, ...(s.params ?? {}) }, latencyMs: def(s.type).latencyMs };
      });
      const next: Chain = { ...cur, enabled: body.enabled ?? cur.enabled, stages, latencyMs: 0 };
      next.latencyMs = latency(next);
      chains[ch] = next;
      return later({ ok: true, data: structuredClone(next) }).then((r) => (publish(ch), r));
    },
    patch: (ch, id, body) => {
      const cur = chains[ch];
      const s = cur?.stages.find((x) => x.id === id);
      if (!cur || !s) return later(problem(404, "not_found", "No such stage."));
      const next = { ...s, enabled: body.enabled ?? s.enabled, params: { ...s.params, ...(body.params ?? {}) } };
      cur.stages = cur.stages.map((x) => (x.id === id ? next : x));
      cur.latencyMs = latency(cur);
      return later({ ok: true, data: structuredClone(cur) }, 60).then((r) => (publish(ch), r));
    },
  };
  useChainApi(api);

  // The capability, as a server with chains reports it.
  effect(() => {
    const v = info.value;
    if (v && !(v.capabilities as { effectChains?: boolean }).effectChains) {
      info.value = { ...v, capabilities: { ...v.capabilities, effectChains: true } };
    }
  });

  // Per-stage meters, made up from the channel level so the readouts move.
  let t = 0;
  setMeterDecorator((m: Meters) => {
    t += 0.04;
    const stages: Record<string, Record<string, StageMeter>> = {};
    for (const [ch, c] of Object.entries(chains)) {
      let lvl = (m as unknown as Record<string, number>)[ch] ?? 0;
      if (ch === "mic" && lvl < 0.01) lvl = Math.max(0, 0.55 + 0.25 * Math.sin(t * 2.3) + 0.08 * Math.sin(t * 13));
      const per: Record<string, StageMeter> = {};
      for (const s of c.stages) {
        const on = c.enabled && s.enabled;
        const m1: StageMeter = { in: lvl, out: lvl, active: on };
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
