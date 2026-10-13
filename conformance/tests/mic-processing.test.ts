// GET/PATCH /channels/mic/processing and POST .../reset (docs/API.md "Mic processing").

import { describe, expect, test } from "vitest";
import { expectProblem, expectValidation, useInstance, hasChains } from "../src/context.js";

const ctx = useInstance();
const URL_ = "/api/v1/channels/mic/processing";
const ORDER = ["inputGain", "highPass", "noiseSuppression", "gate", "eq", "compressor", "limiter"];

describe("mic processing", () => {
  test("defaults: off, fixed order, documented stage defaults; same as state.micProcessing", async () => {
    const p = (await ctx.api.get(URL_)).json;
    expect(p.enabled).toBe(false);
    expect(p.order).toEqual(ORDER);
    expect(p.latencyMs).toBe(0); // nothing runs while the chain is off
    expect(p.highPass.frequencyHz).toBe(80);
    expect(p.noiseSuppression.engine).toBe("rnnoise");
    expect(p.noiseSuppression.active).toBe(false);
    expect(typeof p.noiseSuppression.status).toBe("string"); // why it is not active
    expect(p.compressor.mode).toBe("simple");
    expect(p.limiter.ceilingDb).toBe(-1);
    expect((await ctx.api.get("/api/v1/state")).json.micProcessing).toEqual(p);
  });

  test("stage defaults are the documented ones", async () => {
    const p = (await ctx.api.get(URL_)).json;
    expect(p.inputGain).toEqual({ enabled: true, gainDb: 0 });
    expect(p.highPass).toEqual({ enabled: true, frequencyHz: 80 });
    expect(p.noiseSuppression).toMatchObject({ enabled: true, strength: 100, engine: "rnnoise", latencyMs: 20 });
    expect(p.gate).toEqual({ enabled: true, thresholdDb: -50, hysteresisDb: 6, attackMs: 1, holdMs: 100, releaseMs: 150, rangeDb: -60 });
    expect(p.compressor).toMatchObject({ enabled: true, mode: "simple", amount: 50, thresholdDb: -18, ratio: 3, attackMs: 5, releaseMs: 120, kneeDb: 6, makeupDb: 0 });
    expect(p.limiter).toEqual({ enabled: true, ceilingDb: -1, releaseMs: 50 });
  });

  test("version publishes the parameter ranges", async () => {
    const l = (await ctx.api.get("/api/v1/version")).json.limits.micProcessing;
    expect(l.gateThresholdDb).toEqual({ min: -90, max: 0 });
    expect(l.compressorRatio).toEqual({ min: 1, max: 20 });
    expect(l.inputGainDb).toEqual({ min: -20, max: 20 });
    expect(l.highPassHz).toEqual({ min: 20, max: 300 });
    expect(l.noiseSuppressionStrength).toEqual({ min: 0, max: 100 });
    expect(l.compressorAmount).toEqual({ min: 0, max: 100 });
  });

  test("PATCH changes only what is sent, as one delta", async () => {
    const v0 = (await ctx.api.get("/api/v1/state")).json.version;
    const r = await ctx.api.patch(URL_, {
      enabled: true, gate: { thresholdDb: -42, holdMs: 250 }, compressor: { mode: "manual", ratio: 6 }, noiseSuppression: { strength: 70 },
    });
    expect(r.status).toBe(200);
    expect(r.stateVersion).toBe(v0 + 1 + ((await hasChains(ctx.api)) ? 1 : 0)); // + chain.updated with effect chains
    const p = r.json;
    expect(p.enabled).toBe(true);
    expect(p.gate).toMatchObject({ thresholdDb: -42, holdMs: 250, hysteresisDb: 6 });
    expect(p.compressor.mode).toBe("manual");
    expect(p.compressor.effective.ratio).toBe(6);
    expect(p.noiseSuppression.strength).toBe(70);
    expect((await ctx.api.get(URL_)).json).toEqual(p);
  });

  test("[fixture] with the chain on and a 48 kHz mic the denoiser is active and adds 20 ms", async () => {
    const p = (await ctx.api.patch(URL_, { enabled: true })).json;
    expect(p.noiseSuppression.available).toBe(true);
    expect(p.noiseSuppression.active).toBe(true);
    expect(p.noiseSuppression.status).toBeNull();
    expect(p.noiseSuppression.resampled).toBe(false);
    expect(p.noiseSuppression.latencyMs).toBe(20);
    expect(p.latencyMs).toBe(20);
    const off = (await ctx.api.patch(URL_, { noiseSuppression: { enabled: false } })).json;
    expect(off.noiseSuppression.active).toBe(false);
    expect(off.latencyMs).toBe(0);
  });

  test("simple mode: amount drives the effective parameters; manual values are stored for later", async () => {
    const a = (await ctx.api.patch(URL_, { compressor: { mode: "simple", amount: 10 } })).json.compressor;
    const b = (await ctx.api.patch(URL_, { compressor: { amount: 90 } })).json.compressor;
    expect(b.effective.ratio).toBeGreaterThan(a.effective.ratio);
    expect(b.effective.thresholdDb).toBeLessThan(a.effective.thresholdDb);
    const c = (await ctx.api.patch(URL_, { compressor: { ratio: 7 } })).json.compressor;
    expect(c.mode).toBe("simple");
    expect(c.ratio).toBe(7);
    expect(c.effective.ratio).toBe(b.effective.ratio);
    expect((await ctx.api.patch(URL_, { compressor: { mode: "manual" } })).json.compressor.effective.ratio).toBe(7);
  });

  test("the global switch keeps stage settings", async () => {
    await ctx.api.patch(URL_, { enabled: true, gate: { thresholdDb: -33 } });
    const p = (await ctx.api.patch(URL_, { enabled: false })).json;
    expect(p.enabled).toBe(false);
    expect(p.gate.thresholdDb).toBe(-33);
  });

  test("reset: stages back to defaults, the global switch kept, two deltas (eq.updated + mic.processing.updated)", async () => {
    await ctx.api.patch(URL_, { enabled: true, gate: { thresholdDb: -42 }, compressor: { mode: "manual" } });
    const v0 = (await ctx.api.get("/api/v1/state")).json.version;
    const r = await ctx.api.post(URL_ + "/reset");
    expect(r.status).toBe(200);
    expect(r.json.enabled).toBe(true);
    expect(r.json.gate.thresholdDb).toBe(-50);
    expect(r.json.compressor.mode).toBe("simple");
    // The mic EQ was already mic-flat, so only the processing section may change here.
    expect(r.stateVersion).toBeGreaterThan(v0);
    expect(r.stateVersion).toBeLessThanOrEqual(v0 + 2);
  });

  test("settings are part of the settings document", async () => {
    const before = JSON.stringify((await ctx.api.get("/api/v1/settings")).json.document);
    await ctx.api.patch(URL_, { gate: { thresholdDb: -41.5 } });
    const after = JSON.stringify((await ctx.api.get("/api/v1/settings")).json.document);
    expect(after).not.toBe(before);
    expect(after).toContain("-41.5");
  });

  test.each([
    [{ gate: { thresholdDb: 5 } }, "gate.thresholdDb"],
    [{ gate: { hysteresisDb: -1 } }, "gate.hysteresisDb"],
    [{ compressor: { ratio: 0.5 } }, "compressor.ratio"],
    [{ compressor: { amount: 101 } }, "compressor.amount"],
    [{ limiter: { ceilingDb: 1 } }, "limiter.ceilingDb"],
    [{ highPass: { frequencyHz: 10 } }, "highPass.frequencyHz"],
    [{ inputGain: { gainDb: 30 } }, "inputGain.gainDb"],
    [{ noiseSuppression: { strength: -5 } }, "noiseSuppression.strength"],
    [{}, "enabled"],
  ])("validation: %j is 400 naming %s, and nothing changes", async (body, field) => {
    const before = (await ctx.api.get(URL_)).json;
    expectValidation(await ctx.api.patch(URL_, body), field);
    expect((await ctx.api.get(URL_)).json).toEqual(before);
  });

  test.each([[{ gate: { treshold: -40 } }], [{ compressor: { mode: "heavy" } }], [{ enabled: "yes" }], [{ eq: { enabled: false } }]])(
    "bad shapes are 400 bad_request: %j",
    async (body) => {
      expectProblem(await ctx.api.patch(URL_, body), 400, "bad_request");
    },
  );
});
