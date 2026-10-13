// Effect chains (docs/API.md "Effect chains", BEHAVIOUR.md 17): the catalog, chain CRUD, validation and the 409s, the legacy
// endpoint mapping, chain.updated, meters.stages and the settings document. Gated on capabilities.effectChains: against an
// implementation without it (the .NET app) every test is skipped and the chain operations are exempt from the coverage check.

import { beforeAll, describe, expect, test } from "vitest";
import { expectProblem, expectValidation, useInstance } from "../src/context.js";
import { recordGated } from "../src/http.js";
import { readSpec } from "../src/behaviour.js";
import { connect, subscribe } from "../src/ws.js";

const ctx = useInstance();
let chains = false;
const catalog = readSpec("effects.catalog.json");
const CH = ["game", "chat", "media", "aux", "mic"] as const;
const url = (c: string) => `/api/v1/channels/${c}/chain`;
const stageUrl = (c: string, id: string) => `/api/v1/channels/${c}/chain/stages/${encodeURIComponent(id)}`;

beforeAll(async () => {
  chains = (await ctx.api.ok("GET", "/api/v1/version")).capabilities.effectChains === true;
  if (!chains) recordGated("effectChains");
});

/** A test that runs only with capabilities.effectChains. */
const ctest = (name: string, fn: () => Promise<void>) =>
  test(name, async (t) => {
    if (!chains) t.skip();
    await fn();
  });

/** A stage as PUT input (keeps the id). */
const keep = (s: any) => ({ id: s.id, type: s.type, enabled: s.enabled });

describe("effect chains", () => {
  test("version reports effectChains as a boolean", async () => {
    expect(typeof (await ctx.api.ok("GET", "/api/v1/version")).capabilities.effectChains).toBe("boolean");
  });

  ctest("GET /effects is the catalog of spec/effects.catalog.json", async () => {
    const r = await ctx.api.get("/api/v1/effects");
    expect(r.status).toBe(200);
    expect(r.json).toEqual(catalog.effects);
    const den = r.json.find((e: any) => e.type === "denoiser");
    expect(den.singleton).toBe(true);
    expect(den.allowedOn).toEqual(["mic", "app"]);
    expect(typeof den.hint).toBe("string");
  });

  ctest("[fixture] default chains: ids, order, switches, maxStages; GET equals state.chains", async () => {
    const state = (await ctx.api.get("/api/v1/state")).json;
    expect(state.chains.map((c: any) => c.channelId)).toEqual([...CH]);
    for (const c of CH) {
      const chain = (await ctx.api.get(url(c))).json;
      expect(chain).toEqual(state.chains[CH.indexOf(c)]);
      expect(chain.maxStages).toBe(catalog.maxStages);
    }
    const mic = (await ctx.api.get(url("mic"))).json;
    expect(mic.enabled).toBe(false);
    expect(mic.latencyMs).toBe(0);
    expect(mic.stages.map((s: any) => s.id)).toEqual(["mic-gain", "mic-highpass", "mic-denoiser", "mic-gate", "mic-eq", "mic-compressor", "mic-limiter"]);
    expect(mic.stages.find((s: any) => s.type === "denoiser").latencyMs).toBe(20);
    expect(mic.stages.find((s: any) => s.type === "eq").params.presetId).toBe("mic-flat");
    expect(mic.stages.find((s: any) => s.type === "compressor").params.mode).toBe("simple");
    const game = (await ctx.api.get(url("game"))).json;
    expect(game.enabled).toBe(true);
    expect(game.stages.map((s: any) => [s.id, s.type])).toEqual([["game-eq", "eq"], ["game-limiter", "limiter"]]);
    expect(game.stages[1].params).toEqual({ ceilingDb: 0, releaseMs: 80 });
    expect(game.stages[0].params.bands).toHaveLength(10);
    // params always hold every param of the type
    for (const s of mic.stages) {
      const def = catalog.effects.find((e: any) => e.type === s.type);
      expect(Object.keys(s.params).sort()).toEqual(def.params.map((p: any) => p.key).sort());
    }
  });

  ctest("404 for an unknown channel", async () => {
    expectProblem(await ctx.api.get(url("stream")), 404, "not_found");
    expectProblem(await ctx.api.put(url("stream"), { stages: [] }), 404, "not_found");
  });

  ctest("PUT reorders, adds, removes and duplicates atomically; existing stages keep their state", async () => {
    await ctx.api.patch(stageUrl("mic", "mic-gate"), { params: { thresholdDb: -41 } });
    const before = (await ctx.api.get(url("mic"))).json;
    const gate = before.stages.find((s: any) => s.id === "mic-gate");
    const eq = before.stages.find((s: any) => s.id === "mic-eq");
    const v0 = (await ctx.api.get("/api/v1/state")).json.version;
    const r = await ctx.api.put(url("mic"), {
      enabled: true,
      stages: [
        keep(gate),
        { id: "mic-denoiser", type: "denoiser", enabled: true },
        { type: "deEsser", enabled: true, params: { frequencyHz: 7000 } },
        keep(eq),
        { type: "eq", enabled: false, params: { ...eq.params, presetId: null } }, // a duplicate of the eq
        { id: "mic-limiter", type: "limiter", enabled: true, params: { ceilingDb: -3 } },
      ],
    });
    expect(r.status).toBe(200);
    expect(r.stateVersion).toBeGreaterThan(v0);
    const c = r.json;
    expect(c.enabled).toBe(true);
    expect(c.stages.map((s: any) => s.type)).toEqual(["gate", "denoiser", "deEsser", "eq", "eq", "limiter"]);
    expect(c.stages[0]).toEqual(gate); // same id: same state (thresholdDb -41)
    expect(c.stages[0].params.thresholdDb).toBe(-41);
    expect(c.stages[2].id).toMatch(/^[A-Za-z0-9_-]{1,64}$/);
    expect(c.stages[2].params).toEqual({ frequencyHz: 7000, thresholdDb: -30, rangeDb: 6 }); // defaults + what was sent
    expect(c.stages[4].id).not.toBe(c.stages[3].id);
    expect(c.stages[4].enabled).toBe(false);
    expect(c.stages[4].params.bands).toEqual(eq.params.bands);
    expect(c.stages[5].params.ceilingDb).toBe(-3);
    expect(new Set(c.stages.map((s: any) => s.id)).size).toBe(6);
    expect((await ctx.api.get(url("mic"))).json).toEqual(c);
    expect((await ctx.api.get("/api/v1/state")).json.chains[4]).toEqual(c);
    // [fixture] the mic runs at 48 kHz: the chain is on, so the denoiser adds its 20 ms
    expect(c.latencyMs).toBe(20);
  });

  ctest("PUT emits chain.updated with the new chain, each delta version + 1", async () => {
    const { stream, snapshot } = await subscribe(ctx.inst);
    try {
      const game = (await ctx.api.get(url("game"))).json;
      const r = await ctx.api.put(url("game"), { stages: [keep(game.stages[1]), keep(game.stages[0]), { type: "saturation", enabled: true }] });
      expect(r.status).toBe(200);
      let last = snapshot.version;
      let got: any = null;
      for (;;) {
        const f = await stream.nextState();
        expect(f.version).toBe(last + 1);
        last = f.version;
        if (f.type === "chain.updated") {
          got = f;
          break;
        }
      }
      expect(got.data).toEqual({ channelId: "game", chain: r.json });
      expect(r.stateVersion).toBe(last);
    } finally {
      await stream.close();
    }
  });

  ctest("the denoiser is allowed on app channels, once per chain", async () => {
    const r = await ctx.api.put(url("chat"), { stages: [{ type: "denoiser", enabled: true, params: { strength: 80 } }] });
    expect(r.status).toBe(200);
    expect(r.json.stages[0].params.strength).toBe(80);
    expectProblem(
      await ctx.api.put(url("chat"), { stages: [{ type: "denoiser", enabled: true }, { type: "denoiser", enabled: true }] }),
      409,
      "stage_not_allowed",
    );
    expectProblem(
      await ctx.api.put(url("mic"), { stages: [{ id: "mic-denoiser", type: "denoiser", enabled: true }, { type: "denoiser", enabled: false }] }),
      409,
      "stage_not_allowed",
    );
  });

  ctest("PUT validation: 400 validation_failed with field paths, and nothing changes", async () => {
    const before = (await ctx.api.get(url("mic"))).json;
    const many = Array.from({ length: catalog.maxStages + 1 }, () => ({ type: "gain", enabled: true }));
    const cases: [any, string][] = [
      [{ stages: [{ type: "reverb", enabled: true }] }, "stages[0].type"],
      [{ stages: [{ enabled: true }] }, "stages[0].type"],
      [{ stages: [{ type: "gate" }] }, "stages[0].enabled"],
      [{ stages: [{ type: "gate", enabled: true, params: { thresholdDb: 5 } }] }, "stages[0].params.thresholdDb"],
      [{ stages: [{ type: "gate", enabled: true, params: { treshold: -40 } }] }, "stages[0].params.treshold"],
      [{ stages: [{ type: "gate", enabled: true, params: { thresholdDb: "-40" } }] }, "stages[0].params.thresholdDb"],
      [{ stages: [{ type: "highPass", enabled: true, params: { slope: 18 } }] }, "stages[0].params.slope"],
      [{ stages: [{ type: "compressor", enabled: true, params: { mode: "heavy" } }] }, "stages[0].params.mode"],
      [{ stages: [{ type: "eq", enabled: true, params: { bands: [{ index: 2, gain: 40 }] } }] }, "stages[0].params.bands[0].gain"],
      [{ stages: [{ id: "nope", type: "gate", enabled: true }] }, "stages[0].id"],
      [{ stages: [{ id: "mic-gate", type: "gate", enabled: true }, { id: "mic-gate", type: "gate", enabled: true }] }, "stages[1].id"],
      [{ stages: [{ id: "mic-gate", type: "limiter", enabled: true }] }, "stages[0].type"],
      [{ stages: many }, "stages"],
      [{ enabled: true }, "stages"],
    ];
    for (const [body, field] of cases) {
      expectValidation(await ctx.api.put(url("mic"), body), field);
    }
    expect((await ctx.api.get(url("mic"))).json).toEqual(before);
  });

  ctest("PUT bad shapes are 400 bad_request", async () => {
    for (const body of [{ stages: "gate" }, { stages: [{ type: "gate", enabled: true, colour: 1 }] }, { stages: [], extra: 1 }, { stages: [5] }, { stages: [{ type: 3, enabled: true }] }]) {
      expectProblem(await ctx.api.put(url("mic"), body), 400, "bad_request");
    }
  });

  ctest("eq stage presets: presetId applies a preset of the channel's category", async () => {
    const r = await ctx.api.put(url("mic"), { stages: [{ type: "eq", enabled: true, params: { presetId: "mic-broadcast", preamp: -4 } }] });
    expect(r.status).toBe(200);
    const preset = (await ctx.api.get("/api/v1/presets/mic-broadcast")).json;
    const p = r.json.stages[0].params;
    expect(p.presetId).toBe("mic-broadcast");
    expect(p.bands).toEqual(preset.eq.bands);
    expect(p.preamp).toBe(-4); // other params apply on top of the preset
    expectProblem(await ctx.api.put(url("mic"), { stages: [{ type: "eq", enabled: true, params: { presetId: "footsteps" } }] }), 409, "conflict");
    expectProblem(await ctx.api.put(url("game"), { stages: [{ type: "eq", enabled: true, params: { presetId: "no-such" } }] }), 404, "not_found");
    const id = r.json.stages[0].id;
    const unlinked = await ctx.api.patch(stageUrl("mic", id), { params: { presetId: null } });
    expect(unlinked.json.stages[0].params.presetId).toBeNull();
  });

  ctest("PATCH a stage: partial params and the switch; 404 for an unknown stage", async () => {
    const r = await ctx.api.patch(stageUrl("mic", "mic-gate"), { enabled: false, params: { holdMs: 250 } });
    expect(r.status).toBe(200);
    const g = r.json.stages.find((s: any) => s.id === "mic-gate");
    expect(g.enabled).toBe(false);
    expect(g.params).toMatchObject({ holdMs: 250, thresholdDb: -50, hysteresisDb: 6 });
    expect(r.json).toEqual((await ctx.api.get(url("mic"))).json);
    const eq = await ctx.api.patch(stageUrl("game", "game-eq"), { params: { bands: [{ index: 4, gain: -3 }], bassBoost: 2 } });
    expect(eq.json.stages[0].params.bands[4].gain).toBe(-3);
    expect(eq.json.stages[0].params.bassBoost).toBe(2);
    expectProblem(await ctx.api.patch(stageUrl("mic", "nope"), { enabled: true }), 404, "not_found");
    expectProblem(await ctx.api.patch(stageUrl("stream", "x"), { enabled: true }), 404, "not_found");
    expectValidation(await ctx.api.patch(stageUrl("mic", "mic-gate"), {}), "enabled");
    expectValidation(await ctx.api.patch(stageUrl("mic", "mic-gate"), { params: { rangeDb: 3 } }), "params.rangeDb");
    expectProblem(await ctx.api.patch(stageUrl("mic", "mic-gate"), { enabled: "yes" }), 400, "bad_request");
    expectProblem(await ctx.api.patch(stageUrl("mic", "mic-eq"), { params: { presetId: "flat" } }), 409, "conflict");
  });

  ctest("legacy mic processing reads and writes the first stage of each type", async () => {
    await ctx.api.patch("/api/v1/channels/mic/processing", { enabled: true, gate: { thresholdDb: -42 }, compressor: { mode: "manual", ratio: 6 } });
    let chain = (await ctx.api.get(url("mic"))).json;
    expect(chain.enabled).toBe(true);
    expect(chain.stages.find((s: any) => s.type === "gate").params.thresholdDb).toBe(-42);
    expect(chain.stages.find((s: any) => s.type === "compressor").params).toMatchObject({ mode: "manual", ratio: 6 });
    await ctx.api.patch(stageUrl("mic", "mic-limiter"), { params: { ceilingDb: -4 } });
    expect((await ctx.api.get("/api/v1/channels/mic/processing")).json.limiter.ceilingDb).toBe(-4);
    // Remove the gate and move the limiter to the front: reads show the gate off with its defaults, writes to it are 409.
    chain = (await ctx.api.get(url("mic"))).json;
    const rest = chain.stages.filter((s: any) => s.type !== "gate" && s.type !== "limiter");
    const lim = chain.stages.find((s: any) => s.type === "limiter");
    await ctx.api.put(url("mic"), { stages: [keep(lim), ...rest.map(keep)] });
    const p = (await ctx.api.get("/api/v1/channels/mic/processing")).json;
    expect(p.gate).toEqual({ enabled: false, thresholdDb: -50, hysteresisDb: 6, attackMs: 1, holdMs: 100, releaseMs: 150, rangeDb: -60 });
    expect(p.order[0]).toBe("limiter");
    expect(p.order[p.order.length - 1]).toBe("gate");
    expectProblem(await ctx.api.patch("/api/v1/channels/mic/processing", { gate: { thresholdDb: -40 } }), 409, "stage_missing");
    expect((await ctx.api.patch("/api/v1/channels/mic/processing", { limiter: { ceilingDb: -2 } })).status).toBe(200);
    // Reset puts the whole default chain back (the switch is kept).
    const reset = await ctx.api.post("/api/v1/channels/mic/processing/reset");
    expect(reset.json.enabled).toBe(true);
    const def = (await ctx.api.get(url("mic"))).json;
    expect(def.stages.map((s: any) => s.id)).toEqual(["mic-gain", "mic-highpass", "mic-denoiser", "mic-gate", "mic-eq", "mic-compressor", "mic-limiter"]);
    expect(def.enabled).toBe(true);
  });

  ctest("legacy EQ maps to the first eq stage and the first limiter stage; 409 stage_missing without them", async () => {
    await ctx.api.patch("/api/v1/channels/game/eq", { preamp: -2, bands: [{ index: 1, gain: 5 }] });
    const eqStage = (await ctx.api.get(url("game"))).json.stages[0];
    expect(eqStage.params.preamp).toBe(-2);
    expect(eqStage.params.bands[1].gain).toBe(5);
    await ctx.api.patch(stageUrl("game", "game-limiter"), { enabled: false });
    const e = (await ctx.api.get("/api/v1/channels/game/eq")).json;
    expect(e.eq.limiter).toBe(false);
    expect(e.modified).toBe(true);
    await ctx.api.patch("/api/v1/channels/game/eq", { limiter: true });
    expect((await ctx.api.get(url("game"))).json.stages[1].enabled).toBe(true);
    // Without stages: reads are flat and off, writes are 409.
    await ctx.api.put(url("game"), { stages: [] });
    const flat = (await ctx.api.get("/api/v1/channels/game/eq")).json;
    expect(flat.eq.enabled).toBe(false);
    expect(flat.eq.limiter).toBe(false);
    expect(flat.presetId).toBeNull();
    expectProblem(await ctx.api.patch("/api/v1/channels/game/eq", { preamp: 1 }), 409, "stage_missing");
    expectProblem(await ctx.api.put("/api/v1/channels/game/eq/preset", { presetId: "flat" }), 409, "stage_missing");
    expectProblem(await ctx.api.post("/api/v1/presets", { name: "From game", fromChannel: "game" }), 409, "stage_missing");
    await ctx.api.put(url("game"), { stages: [{ type: "eq", enabled: true }] });
    expectProblem(await ctx.api.patch("/api/v1/channels/game/eq", { limiter: true }), 409, "stage_missing");
    expect((await ctx.api.put("/api/v1/channels/game/eq/preset", { presetId: "bass-boost" })).status).toBe(200);
    expect((await ctx.api.get(url("game"))).json.stages[0].params.presetId).toBe("bass-boost");
  });

  ctest("a legacy change also emits chain.updated", async () => {
    const { stream } = await subscribe(ctx.inst);
    try {
      await ctx.api.patch("/api/v1/channels/chat/eq", { trebleBoost: 3 });
      const types: string[] = [];
      for (;;) {
        const f = await stream.nextState();
        types.push(f.type);
        if (f.type === "chain.updated") break;
      }
      expect(types).toContain("eq.updated");
    } finally {
      await stream.close();
    }
  });

  ctest("[fixture] meters list every stage of every chain", async () => {
    await ctx.api.put(url("aux"), { stages: [{ type: "expander", enabled: true }, { type: "gain", enabled: true }] });
    const chainsNow = (await ctx.api.get("/api/v1/state")).json.chains;
    const stream = await connect(ctx.inst, { query: "" });
    try {
      await stream.next(); // snapshot
      const m = (await stream.nextOfType("meters")).data;
      for (const c of chainsNow) {
        expect(Object.keys(m.stages[c.channelId]).sort()).toEqual(c.stages.map((s: any) => s.id).sort());
        for (const s of c.stages) {
          const v = m.stages[c.channelId][s.id];
          expect(v).toMatchObject({ in: 0, out: 0, active: false });
          if (["gate", "expander", "compressor", "limiter", "deEsser"].includes(s.type)) expect(v.gainReductionDb).toBe(0);
          if (["gate", "expander"].includes(s.type)) expect(v.gateOpen).toBe(true);
          if (s.type === "denoiser") expect(v.voiceProbability).toBeNull();
        }
      }
      expect(m.micProcessing).toBeDefined();
    } finally {
      await stream.close();
    }
  });

  ctest("chains are part of the settings document and are restored with it", async () => {
    const doc0 = (await ctx.api.get("/api/v1/settings")).json.document;
    expect(doc0.version).toBe(5);
    expect(Object.keys(doc0.chains)).toEqual(["Game", "Chat", "Media", "Aux", "Mic"]);
    await ctx.api.put(url("media"), { stages: [{ type: "lowPass", enabled: true, params: { frequencyHz: 5000, slope: 24 } }] });
    const doc = (await ctx.api.get("/api/v1/settings")).json.document;
    expect(doc.chains.Media.stages[0]).toMatchObject({ type: "LowPass", params: { frequencyHz: 5000, slope: 24 } });
    await ctx.api.put("/api/v1/settings", { document: doc0 });
    expect((await ctx.api.get(url("media"))).json.stages.map((s: any) => s.type)).toEqual(["eq", "limiter"]);
    await ctx.api.put("/api/v1/settings", { document: doc });
    expect((await ctx.api.get(url("media"))).json.stages.map((s: any) => s.type)).toEqual(["lowPass"]);
  });
});
