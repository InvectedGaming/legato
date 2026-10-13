import { describe, expect, it } from "vitest";
import {
  duplicateStage, fromSlider, insertStage, inspectorLayout, isTemp, LOG_STEPS, moveStage, newStage, orderingHints,
  pendingLatency, pickerGroups, removeStage, restoreStage, setStageEnabled, sliderRange, snap, stepDigits, toPut,
  toSlider, type ChainStage, type EffectDef, type EffectParam,
} from "../src/lib/chains";
import { dragThreshold, edgeSpeed, slotOf, targetIndex } from "../src/lib/reorder";
import { ingest } from "../src/lib/sync";
import { visibleTabs } from "../src/lib/gating";
import type { State } from "@client";

const P = (key: string, o: Partial<EffectParam> = {}): EffectParam => ({ key, label: key, unit: "dB", min: -60, max: 0, default: -20, step: 1, scale: "db", ...o });
const D = (type: string, o: Partial<EffectDef> = {}): EffectDef => ({
  type, name: type, category: "Dynamics", description: "", allowedOn: ["mic", "app"], singleton: false, latencyMs: 0, params: [], ...o,
});
const S = (id: string, type = id, enabled = true, latencyMs = 0): ChainStage => ({ id, type, enabled, params: {}, latencyMs });
const ids = (s: ChainStage[]) => s.map((x) => x.id);

const CATALOG: EffectDef[] = [
  D("gain", { category: "Level", params: [P("gainDb", { min: -24, max: 24, default: 0, step: 0.5 })] }),
  D("highPass", { category: "Tone", params: [P("frequencyHz", { unit: "Hz", min: 20, max: 400, default: 80, step: 1, scale: "log" })] }),
  D("denoiser", { category: "Cleanup", allowedOn: ["mic"], singleton: true, latencyMs: 10 }),
  D("gate", { category: "Cleanup" }),
  D("compressor"),
  D("limiter", { latencyMs: 1.5 }),
];

describe("chain edits (pure)", () => {
  const chain = [S("a"), S("b"), S("c"), S("d")];

  it("moves a stage and never mutates the input", () => {
    expect(ids(moveStage(chain, 3, 0))).toEqual(["d", "a", "b", "c"]);
    expect(ids(moveStage(chain, 0, 2))).toEqual(["b", "c", "a", "d"]);
    expect(ids(chain)).toEqual(["a", "b", "c", "d"]);
  });
  it("ignores moves out of range or onto itself", () => {
    expect(ids(moveStage(chain, 0, -1))).toEqual(ids(chain));
    expect(ids(moveStage(chain, 1, 4))).toEqual(ids(chain));
    expect(ids(moveStage(chain, 2, 2))).toEqual(ids(chain));
  });
  it("adds a new stage at its catalog defaults, on, with a local id", () => {
    const s = newStage(CATALOG[0]!);
    expect(s.enabled).toBe(true);
    expect(s.params).toEqual({ gainDb: 0 });
    expect(isTemp(s.id)).toBe(true);
    expect(ids(insertStage(chain, 1, s))[1]).toBe(s.id);
    expect(ids(insertStage(chain, 99, s))[4]).toBe(s.id);
  });
  it("removes a stage and puts it back where it was on undo, with its settings", () => {
    const withParams = [S("a"), { ...S("b"), enabled: false, params: { x: 3 } }, S("c")];
    const { stages, removed } = removeStage(withParams, "b");
    expect(ids(stages)).toEqual(["a", "c"]);
    expect(removed).toMatchObject({ index: 1, stage: { id: "b" } });
    const back = restoreStage(stages, removed!);
    expect(back.map((s) => s.type)).toEqual(["a", "b", "c"]);
    expect(back[1]).toMatchObject({ enabled: false, params: { x: 3 } });
    // a fresh local id: the server assigns ids, the old one is gone there
    expect(isTemp(back[1]!.id)).toBe(true);
  });
  it("restores at the end when the chain got shorter meanwhile", () => {
    const { removed } = removeStage(chain, "d");
    expect(restoreStage([S("a")], removed!).map((s) => s.type)).toEqual(["a", "d"]);
  });
  it("leaves an unknown id alone", () => {
    expect(removeStage(chain, "zz").removed).toBeNull();
    expect(ids(duplicateStage(chain, "zz"))).toEqual(ids(chain));
  });
  it("duplicates right after the original, copying settings (not sharing them)", () => {
    const src = [S("a"), { ...S("b"), params: { x: 1 } }];
    const next = duplicateStage(src, "b");
    expect(next).toHaveLength(3);
    expect(next[2]!.type).toBe("b");
    expect(next[2]!.params).toEqual({ x: 1 });
    expect(next[2]!.params).not.toBe(src[1]!.params);
  });
  it("switches one stage", () => {
    expect(setStageEnabled(chain, "c", false).map((s) => s.enabled)).toEqual([true, true, false, true]);
  });
  it("builds the PUT body: existing ids kept, local ids left out", () => {
    const body = toPut(true, [S("a"), newStage(CATALOG[0]!)]);
    expect(body.enabled).toBe(true);
    expect(body.stages[0]).toMatchObject({ id: "a", type: "a" });
    expect("id" in body.stages[1]!).toBe(false);
    expect(body.stages[1]).toMatchObject({ type: "gain", enabled: true, params: { gainDb: 0 } });
  });
  it("estimates latency from the stages that are on while an edit is pending", () => {
    expect(pendingLatency(true, [S("d", "denoiser", true, 10), S("l", "limiter", false, 1.5)])).toBe(10);
    expect(pendingLatency(false, [S("d", "denoiser", true, 10)])).toBe(0);
  });
});

describe("add-effect picker gating", () => {
  const find = (g: ReturnType<typeof pickerGroups>, t: string) => g.flatMap((x) => x.entries).find((e) => e.def.type === t)!;

  it("groups by category in catalog order", () => {
    expect(pickerGroups(CATALOG, [], "mic", 16).map((g) => g.category)).toEqual(["Level", "Tone", "Cleanup", "Dynamics"]);
  });
  it("disables an effect not allowed on this channel, and says where it is allowed", () => {
    const e = find(pickerGroups(CATALOG, [], "app", 16), "denoiser");
    expect(e.reason).toBe("notAllowed");
    expect(e.why).toMatch(/mic/);
    expect(find(pickerGroups(CATALOG, [], "mic", 16), "denoiser").reason).toBeNull();
  });
  it("disables a singleton that is already in the chain, not others of a repeatable type", () => {
    const g = pickerGroups(CATALOG, [S("x", "denoiser"), S("y", "gate")], "mic", 16);
    expect(find(g, "denoiser").reason).toBe("singleton");
    expect(find(g, "gate").reason).toBeNull();
  });
  it("disables everything when the chain is full, with the limit in the reason", () => {
    const full = Array.from({ length: 4 }, (_, i) => S(`s${i}`, "gain"));
    const g = pickerGroups(CATALOG, full, "mic", 4);
    expect(g.flatMap((x) => x.entries).every((e) => e.reason !== null)).toBe(true);
    expect(find(g, "limiter").why).toMatch(/4/);
  });
  it("prefers the most specific reason (not allowed beats full)", () => {
    const full = Array.from({ length: 2 }, (_, i) => S(`s${i}`, "gain"));
    expect(find(pickerGroups(CATALOG, full, "app", 2), "denoiser").reason).toBe("notAllowed");
  });
});

describe("ordering hints (advice, never a block)", () => {
  it("says nothing about a conventional order", () => {
    expect(orderingHints([S("h", "highPass"), S("d", "denoiser"), S("g", "gate"), S("c", "compressor"), S("l", "limiter")])).toEqual([]);
  });
  it("suggests the limiter goes last, with a move to the end", () => {
    const h = orderingHints([S("l", "limiter"), S("c", "compressor")]);
    expect(h).toHaveLength(1);
    expect(h[0]).toMatchObject({ stageId: "l", suggestIndex: 1 });
    expect(h[0]!.text).toMatch(/Limiter usually goes last/);
  });
  it("ignores bypassed stages after the limiter", () => {
    expect(orderingHints([S("l", "limiter"), S("c", "compressor", false)])).toEqual([]);
  });
  it("suggests the denoiser early, before the first shaping stage", () => {
    const h = orderingHints([S("g", "gain"), S("c", "compressor"), S("d", "denoiser")]);
    expect(h.find((x) => x.stageId === "d")).toMatchObject({ suggestIndex: 1 });
  });
  it("suggests the gate and high-pass go before the compressor", () => {
    const h = orderingHints([S("c", "compressor"), S("g", "gate"), S("h", "highPass")]);
    expect(h.map((x) => x.stageId).sort()).toEqual(["g", "h"]);
    expect(h.every((x) => x.suggestIndex === 0)).toBe(true);
  });
});

describe("parameter scales and the inspector schema", () => {
  const hzP = P("f", { unit: "Hz", min: 20, max: 20000, default: 1000, step: 1, scale: "log" });
  const lin = P("g", { min: -24, max: 24, step: 0.5, scale: "db" });

  it("maps log parameters evenly in log(value)", () => {
    expect(sliderRange(hzP)).toEqual({ min: 0, max: LOG_STEPS, step: 1 });
    expect(toSlider(hzP, 20)).toBe(0);
    expect(toSlider(hzP, 20000)).toBe(LOG_STEPS);
    expect(toSlider(hzP, Math.sqrt(20 * 20000))).toBe(LOG_STEPS / 2); // geometric middle
    expect(fromSlider(hzP, LOG_STEPS / 2)).toBe(632);
    expect(fromSlider(hzP, 0)).toBe(20);
  });
  it("keeps linear and dB parameters as their own value, snapped to the step", () => {
    expect(sliderRange(lin)).toEqual({ min: -24, max: 24, step: 0.5 });
    expect(toSlider(lin, 3.2)).toBe(3.2);
    expect(fromSlider(lin, 3.2)).toBe(3);
    expect(fromSlider(lin, 99)).toBe(24);
    expect(snap(P("t", { min: 0, max: 1, step: 0.1, scale: "linear" }), 0.30000000000000004)).toBe(0.3);
  });
  it("shows as many decimals as the step has", () => {
    expect(stepDigits(lin)).toBe(1);
    expect(stepDigits(hzP)).toBe(0);
    expect(stepDigits(P("x", { step: 0.01 }))).toBe(2);
  });
  it("lays out a generic stage as one slider per parameter", () => {
    const l = inspectorLayout("limiter", [P("ceilingDb"), P("releaseMs", { unit: "ms", min: 1, max: 1000, scale: "log" })]);
    expect(l.view).toBe("generic");
    expect(l.main.map((c) => [c.param.key, c.control])).toEqual([["ceilingDb", "slider"], ["releaseMs", "slider"]]);
    expect(l.main[1]).toMatchObject({ min: 0, max: LOG_STEPS });
  });
  it("gives the compressor one Amount knob and puts the rest under Advanced", () => {
    const l = inspectorLayout("compressor", [P("thresholdDb"), P("amount", { unit: "%", min: 0, max: 100 }), P("ratio")]);
    expect(l.view).toBe("compressor");
    expect(l.main.map((c) => [c.param.key, c.control])).toEqual([["amount", "knob"]]);
    expect(l.more.map((c) => c.param.key)).toEqual(["thresholdDb", "ratio"]);
    expect(l.moreLabel).toBe("Advanced");
    // without an amount it is an ordinary stage
    expect(inspectorLayout("compressor", [P("ratio")]).view).toBe("generic");
  });
  it("leads the gate with its threshold, timing behind a disclosure", () => {
    const l = inspectorLayout("gate", [P("attackMs"), P("thresholdDb"), P("holdMs")]);
    expect(l.view).toBe("gate");
    expect(l.main.map((c) => c.param.key)).toEqual(["thresholdDb"]);
    expect(l.more.map((c) => c.param.key)).toEqual(["attackMs", "holdMs"]);
  });
  it("shows the EQ curve for EQ, and a note for a stage with nothing to set", () => {
    expect(inspectorLayout("eq", []).view).toBe("eq");
    expect(inspectorLayout("denoiser", []).view).toBe("none");
  });
});

describe("drag geometry", () => {
  const row = [0, 1, 2, 3].map((i) => ({ x: i * 100, y: 0, w: 90, h: 100 }));
  it("lands on the nearest slot", () => {
    expect(targetIndex(row, { x: 5, y: 3, w: 90, h: 100 })).toBe(0);
    expect(targetIndex(row, { x: 160, y: 0, w: 90, h: 100 })).toBe(2);
    expect(targetIndex(row, { x: 900, y: 40, w: 90, h: 100 })).toBe(3);
  });
  it("works for a column too", () => {
    const col = [0, 1, 2].map((i) => ({ x: 0, y: i * 60, w: 300, h: 50 }));
    expect(targetIndex(col, { x: 30, y: 100, w: 300, h: 50 })).toBe(2);
  });
  it("steps the others aside by one", () => {
    // dragging 0 over slot 2: 1 and 2 move up one, 3 stays
    expect([0, 1, 2, 3].map((i) => slotOf(i, 0, 2))).toEqual([2, 0, 1, 3]);
    // dragging 3 over slot 1: 1 and 2 move down one
    expect([0, 1, 2, 3].map((i) => slotOf(i, 3, 1))).toEqual([0, 2, 3, 1]);
    expect([0, 1, 2].map((i) => slotOf(i, 1, 1))).toEqual([0, 1, 2]);
  });
  it("auto-scrolls only near an edge, faster closer to it", () => {
    expect(edgeSpeed(500, 0, 1000)).toBe(0);
    expect(edgeSpeed(10, 0, 1000)).toBeLessThan(0);
    expect(edgeSpeed(995, 0, 1000)).toBeGreaterThan(edgeSpeed(960, 0, 1000));
    expect(edgeSpeed(-50, 0, 1000)).toBe(-18);
  });
  it("needs more travel for a finger than a mouse before a press becomes a drag", () => {
    expect(dragThreshold("touch")).toBeGreaterThan(dragThreshold("mouse"));
  });
});

describe("chain.updated and capability gating", () => {
  const base = { version: 5, chains: { mic: { channelId: "mic", stages: [] } } } as unknown as State;
  it("keeps state.chains current from chain.updated, one channel at a time", () => {
    const chain = { channelId: "game", enabled: true, stages: [S("eq1", "eq")], latencyMs: 0, maxStages: 16 };
    const r = ingest(base, { type: "chain.updated", version: 6, data: { channelId: "game", chain } });
    expect(r.kind).toBe("state");
    const st = (r as unknown as { state: State & { chains: Record<string, unknown> } }).state;
    expect(st.version).toBe(6);
    expect(st.chains.game).toEqual(chain);
    expect(st.chains.mic).toBe((base as unknown as { chains: Record<string, unknown> }).chains.mic);
  });
  it("treats a version gap on chain.updated like any other gap", () => {
    expect(ingest(base, { type: "chain.updated", version: 8, data: {} }).kind).toBe("gap");
  });
  it("replaces the fixed Mic chain tab with Effects only when the server offers chains", () => {
    const all = { channels: true, eq: true, micEq: true, micProcessing: true, appRouting: true };
    expect(visibleTabs(all)).toEqual(["eq", "mic", "apps", "system"]);
    expect(visibleTabs({ ...all, effectChains: true })).toEqual(["eq", "fx", "apps", "system"]);
    expect(visibleTabs({ ...all, effectChains: false })).toContain("mic");
  });
});
