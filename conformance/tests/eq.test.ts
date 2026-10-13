// Per-channel EQ (mic included), the response curve, presets (CRUD, categories, 409s) and the Sonar import against the
// fixture database (docs/API.md "EQ", "Mic EQ", "Presets", "Sonar import").

import { describe, expect, test } from "vitest";
import { expectProblem, expectValidation, useInstance, hasChains } from "../src/context.js";
import { BUILTIN_CHANNEL_PRESETS, BUILTIN_MIC_PRESETS } from "../src/fixture.js";

const ctx = useInstance();
const EQ_CHANNELS = ["game", "chat", "media", "aux", "mic"];

describe("EQ", () => {
  test("version publishes the EQ limits", async () => {
    const l = (await ctx.api.get("/api/v1/version")).json.limits.eq;
    expect(l.channelIds).toEqual(EQ_CHANNELS);
    expect(l.bandCount).toBe(10);
    expect([l.frequencyMin, l.frequencyMax, l.gainMin, l.gainMax, l.qMin, l.qMax]).toEqual([20, 20000, -12, 12, 0.1, 10]);
    expect([l.bassFrequency, l.trebleFrequency, l.voiceClarityFrequency]).toEqual([100, 8000, 3000]);
    expect(l.limiterCeilingDb).toBe(0);
    expect(l.responsePointsMax).toBeGreaterThanOrEqual(128);
  });

  test("defaults: app channels on Flat with the limiter; the mic on mic-flat without it; mic last in /eq", async () => {
    const all = (await ctx.api.get("/api/v1/eq")).json;
    expect(all.map((e: any) => e.channel)).toEqual(EQ_CHANNELS);
    for (const e of all) {
      expect(e.eq.bands).toHaveLength(10);
      expect(e.modified).toBe(false);
      expect(e.eq.enabled).toBe(true);
      if (e.channel === "mic") expect([e.presetId, e.presetName, e.eq.limiter]).toEqual(["mic-flat", "Flat", false]);
      else expect([e.presetId, e.presetName, e.eq.limiter]).toEqual(["flat", "Flat", true]);
      expect((await ctx.api.get(`/api/v1/channels/${e.channel}/eq`)).json).toEqual(e);
    }
  });

  test("PATCH changes only the listed bands, marks modified, keeps the preset link, and bumps the version by one", async () => {
    const v0 = (await ctx.api.get("/api/v1/state")).json.version;
    const r = await ctx.api.patch("/api/v1/channels/game/eq", {
      bassBoost: 4, bands: [{ index: 0, type: "highPass", frequency: 80, q: 0.7071 }, { index: 5, gain: -3.5 }],
    });
    expect(r.status).toBe(200);
    expect(r.stateVersion).toBe(v0 + 1 + ((await hasChains(ctx.api)) ? 1 : 0)); // + chain.updated with effect chains
    const e = r.json;
    expect(e.channel).toBe("game");
    expect(e.eq.bassBoost).toBe(4);
    expect(e.eq.bands[0]).toMatchObject({ type: "highPass", frequency: 80, q: 0.7071 });
    expect(e.eq.bands[5].gain).toBe(-3.5);
    expect(e.modified).toBe(true);
    expect(e.presetId).toBe("flat");
    const flat = (await ctx.api.get("/api/v1/presets/flat")).json.eq;
    for (const i of [1, 2, 3, 4, 6, 7, 8, 9]) expect(e.eq.bands[i]).toEqual(flat.bands[i]);
    expect((await ctx.api.get("/api/v1/channels/game/eq")).text).toContain('"type":"highPass"'); // enums are camelCase strings
  });

  test("EQ values are part of the settings document (a backup includes them)", async () => {
    const before = JSON.stringify((await ctx.api.get("/api/v1/settings")).json.document);
    await ctx.api.patch("/api/v1/channels/chat/eq", { preamp: -7.25 });
    const after = JSON.stringify((await ctx.api.get("/api/v1/settings")).json.document);
    expect(after).not.toBe(before);
    expect(after).toContain("-7.25");
  });

  test.each([
    [{ preamp: 13 }, "preamp"],
    [{ bassBoost: -12.5 }, "bassBoost"],
    [{ bands: [{ index: 10, gain: 1 }] }, "bands[0].index"],
    [{ bands: [{ gain: 1 }] }, "bands[0].index"],
    [{ bands: [{ index: 1, frequency: 19 }] }, "bands[0].frequency"],
    [{ bands: [{ index: 1, frequency: 20001 }] }, "bands[0].frequency"],
    [{ bands: [{ index: 1, q: 0 }] }, "bands[0].q"],
    [{ bands: [{ index: 1, gain: 12.01 }] }, "bands[0].gain"],
    [{ bands: [{ index: 1, gain: 1 }, { index: 1, gain: 2 }] }, "bands[1].index"],
  ])("validation: %j is 400 naming %s; values are never clamped", async (body, field) => {
    const before = (await ctx.api.get("/api/v1/channels/chat/eq")).json;
    expectValidation(await ctx.api.patch("/api/v1/channels/chat/eq", body), field);
    expect((await ctx.api.get("/api/v1/channels/chat/eq")).json).toEqual(before);
  });

  test.each([[{ bands: [{ index: 1, type: "bandPass" }] }], [{ bass: 1 }], [{ bands: [{ index: 1, gian: 1 }] }], [{ enabled: "yes" }]])(
    "unknown enum values and properties are 400 bad_request: %j",
    async (body) => {
      expectProblem(await ctx.api.patch("/api/v1/channels/chat/eq", body), 400, "bad_request");
    },
  );

  test.each([["/api/v1/channels/stream/eq"], ["/api/v1/channels/stream/eq/response"], ["/api/v1/channels/nope/eq"], ["/api/v1/channels/Game/eq"]])(
    "%s is 404",
    async (url) => {
      expectProblem(await ctx.api.get(url), 404, "not_found");
    },
  );

  test("the global switch turns the EQ off without losing values", async () => {
    await ctx.api.patch("/api/v1/channels/aux/eq", { trebleBoost: 5 });
    const off = (await ctx.api.patch("/api/v1/channels/aux/eq", { enabled: false })).json;
    expect(off.eq.enabled).toBe(false);
    expect(off.eq.trebleBoost).toBe(5);
  });

  test("applying a preset copies its values and clears modified; applying it again reverts edits", async () => {
    await ctx.api.patch("/api/v1/channels/chat/eq", { preamp: -6 });
    const e = (await ctx.api.put("/api/v1/channels/chat/eq/preset", { presetId: "voice-clarity" })).json;
    expect([e.presetId, e.presetName, e.modified]).toEqual(["voice-clarity", "Voice Clarity", false]);
    const p = (await ctx.api.get("/api/v1/presets/voice-clarity")).json;
    expect(e.eq).toEqual(p.eq);
    await ctx.api.patch("/api/v1/channels/chat/eq", { voiceClarity: 1 });
    expect((await ctx.api.get("/api/v1/channels/chat/eq")).json.modified).toBe(true);
    expect((await ctx.api.put("/api/v1/channels/chat/eq/preset", { presetId: "voice-clarity" })).json.eq).toEqual(p.eq);
  });

  test("apply preset: unknown id 404, missing id 400, other category 409", async () => {
    expectProblem(await ctx.api.put("/api/v1/channels/chat/eq/preset", { presetId: "nope" }), 404, "not_found");
    expectValidation(await ctx.api.put("/api/v1/channels/chat/eq/preset", {}), "presetId");
    expectProblem(await ctx.api.put("/api/v1/channels/game/eq/preset", { presetId: "mic-broadcast" }), 409, "conflict");
    expectProblem(await ctx.api.put("/api/v1/channels/mic/eq/preset", { presetId: "footsteps" }), 409, "conflict");
    expectProblem(await ctx.api.put("/api/v1/channels/mic/eq/preset", { presetId: "flat" }), 409, "conflict");
    expectProblem(await ctx.api.put("/api/v1/channels/stream/eq/preset", { presetId: "flat" }), 404, "not_found");
  });

  test("any channel preset applies to any app channel, whatever its channel hint", async () => {
    for (const ch of ["game", "chat", "media", "aux"])
      expect((await ctx.api.put(`/api/v1/channels/${ch}/eq/preset`, { presetId: "movie-dialog" })).json.presetId).toBe("movie-dialog");
  });
});

describe("EQ response curve", () => {
  test("log-spaced 20 Hz..20 kHz at 48 kHz, peak at the boosted band; default 128 points", async () => {
    await ctx.api.patch("/api/v1/channels/media/eq", { bands: [{ index: 5, gain: 6, frequency: 1000 }] });
    const r = (await ctx.api.get("/api/v1/channels/media/eq/response?points=201")).json;
    expect(r.channel).toBe("media");
    expect(r.sampleRate).toBe(48000);
    expect(r.points).toHaveLength(201);
    expect(r.points[0].frequency).toBeCloseTo(20, 3);
    expect(r.points[200].frequency).toBeCloseTo(20000, 1);
    const ratios = [r.points[1].frequency / r.points[0].frequency, r.points[200].frequency / r.points[199].frequency];
    expect(Math.abs(ratios[0] - ratios[1])).toBeLessThan(1e-3); // log spacing (frequencies may be rounded for display)
    const peak = r.points.reduce((a: any, b: any) => (b.gainDb > a.gainDb ? b : a));
    expect(peak.frequency).toBeGreaterThan(900);
    expect(peak.frequency).toBeLessThan(1100);
    expect(peak.gainDb).toBeGreaterThan(5.8);
    expect(peak.gainDb).toBeLessThan(6.01);
    expect(Math.abs(r.points[0].gainDb)).toBeLessThan(0.1);
    expect((await ctx.api.get("/api/v1/channels/media/eq/response")).json.points).toHaveLength(128);
  });

  test("a flat EQ is a flat 0 dB line", async () => {
    const r = (await ctx.api.get("/api/v1/channels/aux/eq/response?points=64")).json;
    for (const p of r.points) expect(Math.abs(p.gainDb)).toBeLessThan(1e-6);
  });

  test("shows the configured values even when the EQ is off", async () => {
    await ctx.api.patch("/api/v1/channels/game/eq", { enabled: false, bands: [{ index: 5, gain: 6, frequency: 1000 }] });
    const r = (await ctx.api.get("/api/v1/channels/game/eq/response?points=64")).json;
    expect(r.enabled).toBe(false);
    expect(Math.max(...r.points.map((p: any) => p.gainDb))).toBeGreaterThan(5);
  });

  test("points range: 2 and responsePointsMax work; 1, max+1 and non-numbers are 400", async () => {
    const max = (await ctx.api.get("/api/v1/version")).json.limits.eq.responsePointsMax;
    expect((await ctx.api.get("/api/v1/channels/media/eq/response?points=2")).json.points).toHaveLength(2);
    expect((await ctx.api.get(`/api/v1/channels/media/eq/response?points=${max}`)).json.points).toHaveLength(max);
    expectValidation(await ctx.api.get("/api/v1/channels/media/eq/response?points=1"), "points");
    expectValidation(await ctx.api.get(`/api/v1/channels/media/eq/response?points=${max + 1}`), "points");
    expect((await ctx.api.get("/api/v1/channels/media/eq/response?points=abc")).status).toBe(400);
  });

  test("works for the mic", async () => {
    await ctx.api.patch("/api/v1/channels/mic/eq", { bands: [{ index: 5, gain: 6 }] });
    const r = (await ctx.api.get("/api/v1/channels/mic/eq/response?points=64")).json;
    expect(r.channel).toBe("mic");
    expect(r.points).toHaveLength(64);
    const near1k = r.points.reduce((a: any, b: any) => (Math.abs(b.frequency - 1000) < Math.abs(a.frequency - 1000) ? b : a));
    expect(near1k.gainDb).toBeGreaterThan(5);
    expect(near1k.gainDb).toBeLessThan(6.5);
  });
});

describe("mic EQ", () => {
  test("PATCH works like the channel EQ and bumps the version by exactly one", async () => {
    const v0 = (await ctx.api.get("/api/v1/state")).json.version;
    const r = await ctx.api.patch("/api/v1/channels/mic/eq", { voiceClarity: 4, bands: [{ index: 0, type: "highPass", frequency: 100, q: 0.7071 }], limiter: false });
    expect(r.status).toBe(200);
    expect(r.stateVersion).toBe(v0 + 1 + ((await hasChains(ctx.api)) ? 1 : 0)); // + chain.updated with effect chains
    expect(r.json).toMatchObject({ channel: "mic", presetId: "mic-flat", modified: true });
    expect(r.json.eq.voiceClarity).toBe(4);
    expect((await ctx.api.patch("/api/v1/channels/mic/eq", { enabled: false })).json.eq.enabled).toBe(false);
  });

  test("the mic EQ has no limiter: limiter true is 400 naming limiter; channel EQs accept limiter false", async () => {
    expectValidation(await ctx.api.patch("/api/v1/channels/mic/eq", { limiter: true }), "limiter");
    expect((await ctx.api.patch("/api/v1/channels/game/eq", { limiter: false })).json.eq.limiter).toBe(false);
  });

  test("mic presets apply to the mic and keep limiter off", async () => {
    const e = (await ctx.api.put("/api/v1/channels/mic/eq/preset", { presetId: "mic-broadcast" })).json;
    expect([e.presetId, e.presetName, e.modified, e.eq.limiter]).toEqual(["mic-broadcast", "Broadcast", false, false]);
  });

  test("mic processing reset also resets the mic EQ to mic-flat, on", async () => {
    await ctx.api.put("/api/v1/channels/mic/eq/preset", { presetId: "mic-warm" });
    await ctx.api.patch("/api/v1/channels/mic/eq", { enabled: false });
    await ctx.api.post("/api/v1/channels/mic/processing/reset");
    const e = (await ctx.api.get("/api/v1/channels/mic/eq")).json;
    expect([e.presetId, e.modified, e.eq.enabled]).toEqual(["mic-flat", false, true]);
  });
});

describe("presets", () => {
  test("built-ins: both categories, read-only, category follows channel", async () => {
    const all = (await ctx.api.get("/api/v1/presets")).json;
    expect(all.filter((p: any) => p.category === "channel").map((p: any) => p.id)).toEqual(BUILTIN_CHANNEL_PRESETS);
    expect(all.filter((p: any) => p.category === "mic").map((p: any) => p.id)).toEqual(BUILTIN_MIC_PRESETS);
    for (const p of all) {
      expect(p.builtIn).toBe(true);
      expect(p.origin).toBe("builtIn");
      expect(p.category).toBe(p.channel === "mic" ? "mic" : "channel");
      if (p.category === "mic") expect(p.eq.limiter).toBe(false);
    }
    expect((await ctx.api.get("/api/v1/state")).json.presets).toEqual(all);
  });

  test("?channel= filters: a channel's presets plus any-channel ones; mic lists mic presets; others are 400", async () => {
    const game = (await ctx.api.get("/api/v1/presets?channel=game")).json.map((p: any) => p.id);
    expect(game).toContain("footsteps");
    expect(game).toContain("flat");
    expect(game).not.toContain("movie-dialog");
    expect(game.some((id: string) => id.startsWith("mic-"))).toBe(false);
    const mic = (await ctx.api.get("/api/v1/presets?channel=mic")).json;
    expect(mic.map((p: any) => p.id)).toEqual(BUILTIN_MIC_PRESETS);
    expectProblem(await ctx.api.get("/api/v1/presets?channel=stream"), 400, "bad_request"); // an unknown enum value
  });

  test("CRUD of a channel preset", async () => {
    const r = await ctx.api.post("/api/v1/presets", { name: "Night", channel: "media", eq: { bassBoost: -4, bands: [{ index: 9, gain: -6 }] } });
    expect(r.status).toBe(200);
    const p = r.json;
    expect(p).toMatchObject({ name: "Night", builtIn: false, origin: "user", channel: "media", category: "channel" });
    expect(p.eq.bassBoost).toBe(-4);
    expect(p.eq.bands[9].gain).toBe(-6);
    const flat = (await ctx.api.get("/api/v1/presets/flat")).json.eq;
    expect(p.eq.bands[0]).toEqual(flat.bands[0]); // created from Flat plus the changes
    expect((await ctx.api.get(`/api/v1/presets/${p.id}`)).json).toEqual(p);

    const forGame = (await ctx.api.get("/api/v1/presets?channel=game")).json.map((x: any) => x.id);
    expect(forGame).not.toContain(p.id);
    expect((await ctx.api.get("/api/v1/presets?channel=media")).json.map((x: any) => x.id)).toContain(p.id);

    const u = (await ctx.api.patch(`/api/v1/presets/${p.id}`, { name: "Late night", clearChannel: true, eq: { preamp: -2 } })).json;
    expect(u.name).toBe("Late night");
    expect(u.channel).toBeNull();
    expect(u.eq.preamp).toBe(-2);
    expect(u.eq.bassBoost).toBe(-4); // unchanged

    const remaining = (await ctx.api.del(`/api/v1/presets/${p.id}`)).json;
    expect(remaining.map((x: any) => x.id)).not.toContain(p.id);
    expectProblem(await ctx.api.get(`/api/v1/presets/${p.id}`), 404, "not_found");
    expectProblem(await ctx.api.del(`/api/v1/presets/${p.id}`), 404, "not_found");
  });

  test("save as: fromChannel copies the channel's EQ and links the channel; deleting it unlinks", async () => {
    await ctx.api.patch("/api/v1/channels/aux/eq", { trebleBoost: 3 });
    const saved = (await ctx.api.post("/api/v1/presets", { name: "Aux tone", fromChannel: "aux" })).json;
    expect(saved.eq.trebleBoost).toBe(3);
    let aux = (await ctx.api.get("/api/v1/channels/aux/eq")).json;
    expect([aux.presetId, aux.presetName, aux.modified]).toEqual([saved.id, "Aux tone", false]);
    await ctx.api.del(`/api/v1/presets/${saved.id}`);
    aux = (await ctx.api.get("/api/v1/channels/aux/eq")).json;
    expect(aux.presetId).toBeNull();
    expect(aux.eq.trebleBoost).toBe(3);
  });

  test("editing a linked preset keeps the channel's values; modified follows", async () => {
    const saved = (await ctx.api.post("/api/v1/presets", { name: "Linked", fromChannel: "game" })).json;
    expect((await ctx.api.get("/api/v1/channels/game/eq")).json.modified).toBe(false);
    await ctx.api.patch(`/api/v1/presets/${saved.id}`, { eq: { preamp: -3 } });
    const game = (await ctx.api.get("/api/v1/channels/game/eq")).json;
    expect(game.eq.preamp).toBe(0);
    expect(game.presetId).toBe(saved.id);
    expect(game.modified).toBe(true);
  });

  test("mic presets: save as from the mic, create with channel mic; the category never changes", async () => {
    await ctx.api.patch("/api/v1/channels/mic/eq", { trebleBoost: 2 });
    const saved = (await ctx.api.post("/api/v1/presets", { name: "My voice", fromChannel: "mic" })).json;
    expect([saved.category, saved.channel, saved.eq.trebleBoost, saved.eq.limiter]).toEqual(["mic", "mic", 2, false]);
    const mic = (await ctx.api.get("/api/v1/channels/mic/eq")).json;
    expect([mic.presetId, mic.modified]).toEqual([saved.id, false]);
    const created = (await ctx.api.post("/api/v1/presets", { name: "Bright voice", channel: "mic", eq: { trebleBoost: 5 } })).json;
    expect([created.category, created.eq.limiter]).toEqual(["mic", false]);
    expectValidation(await ctx.api.patch(`/api/v1/presets/${saved.id}`, { clearChannel: true }), "clearChannel");
    expect((await ctx.api.patch(`/api/v1/presets/${saved.id}`, { channel: "game" })).status).toBe(400);
    expectValidation(await ctx.api.patch(`/api/v1/presets/${saved.id}`, { eq: { limiter: true } }), "eq.limiter");
    const renamed = (await ctx.api.patch(`/api/v1/presets/${saved.id}`, { name: "Voice 2", channel: "mic", eq: { preamp: -2 } })).json;
    expect([renamed.name, renamed.category, renamed.eq.preamp]).toEqual(["Voice 2", "mic", -2]);
    const chan = (await ctx.api.post("/api/v1/presets", { name: "Chan", eq: {} })).json;
    expect([chan.category, chan.channel]).toEqual(["channel", null]);
    expect((await ctx.api.patch(`/api/v1/presets/${chan.id}`, { channel: "mic" })).status).toBe(400);
    expectProblem(await ctx.api.put("/api/v1/channels/mic/eq/preset", { presetId: chan.id }), 409, "conflict");
    expectProblem(await ctx.api.put("/api/v1/channels/game/eq/preset", { presetId: created.id }), 409, "conflict");
  });

  test("a mic preset cannot have the limiter (400 naming eq.limiter)", async () => {
    expectValidation(await ctx.api.post("/api/v1/presets", { name: "x", channel: "mic", eq: { limiter: true } }), "eq.limiter");
  });

  test("built-in presets cannot be changed or deleted (409 conflict)", async () => {
    expectProblem(await ctx.api.del("/api/v1/presets/flat"), 409, "conflict");
    expectProblem(await ctx.api.del("/api/v1/presets/mic-flat"), 409, "conflict");
    expectProblem(await ctx.api.patch("/api/v1/presets/bass-boost", { name: "x" }), 409, "conflict");
  });

  test("create validation", async () => {
    expectValidation(await ctx.api.post("/api/v1/presets", { name: "  " }), "name");
    expectValidation(await ctx.api.post("/api/v1/presets", { eq: {} }), "name");
    expectValidation(await ctx.api.post("/api/v1/presets", { name: "x".repeat(41), eq: {} }), "name");
    expect((await ctx.api.post("/api/v1/presets", { name: "x", eq: {}, fromChannel: "game" })).status).toBe(400);
    expect((await ctx.api.post("/api/v1/presets", { name: "x", channel: "game", fromChannel: "mic" })).status).toBe(400);
    expectProblem(await ctx.api.post("/api/v1/presets", { name: "x", channel: "stream" }), 400, "bad_request");
    expectProblem(await ctx.api.post("/api/v1/presets", { name: "x", eq: { bands: [{ index: 0, type: "wobble" }] } }), 400, "bad_request");
    expectValidation(await ctx.api.post("/api/v1/presets", { name: "x", eq: { preamp: 40 } }), "eq.preamp");
    expect((await ctx.api.get("/api/v1/presets")).json.every((p: any) => p.builtIn)).toBe(true);
  });

  test("patch validation", async () => {
    const p = (await ctx.api.post("/api/v1/presets", { name: "P", eq: {} })).json;
    expect((await ctx.api.patch(`/api/v1/presets/${p.id}`, { channel: "game", clearChannel: true })).status).toBe(400);
    expectProblem(await ctx.api.patch("/api/v1/presets/u-doesnotexist", { name: "x" }), 404, "not_found");
    expectProblem(await ctx.api.patch(`/api/v1/presets/${p.id}`, { nme: "x" }), 400, "bad_request");
  });
});

describe("Sonar import (fixture database)", () => {
  test("[fixture] imports the user's own configs, skips unknown roles and broken JSON, counts built-ins", async () => {
    const r = await ctx.api.post("/api/v1/presets/import/sonar");
    expect(r.status).toBe(200);
    const rep = r.json;
    if (ctx.inst.sonarDbPath) expect(rep.source.toLowerCase()).toBe(ctx.inst.sonarDbPath.toLowerCase());
    expect(rep.imported).toHaveLength(3); // game, chat, mic
    expect(rep.builtInSkipped).toBe(1);
    expect(rep.skipped.map((s: any) => s.role).sort()).toEqual([5, 9]); // broken JSON (aux), unknown role
    for (const s of rep.skipped) expect(typeof s.reason).toBe("string");
    for (const i of rep.imported) {
      expect(i.preset.origin).toBe("sonar");
      expect(i.preset.builtIn).toBe(false);
      expect(i.replaced).toBe(false);
    }
    const mic = rep.imported.find((i: any) => i.preset.channel === "mic");
    expect([mic.preset.category, mic.preset.name, mic.preset.eq.limiter]).toEqual(["mic", "Sonar Mic: Custom", false]);
    expect(mic.ignoredFields).toContain("noiseCancelingState");
    const game = rep.imported.find((i: any) => i.preset.channel === "game");
    expect(game.preset.category).toBe("channel");
    expect(game.ignoredFields).toContain("reverbGainDB");
    expect(game.warnings.length).toBeGreaterThan(0); // gain 20 clamped, bandPass unknown
    expect(game.preset.eq.preamp).toBe(-3); // generalGain
    expect(game.preset.eq.bassBoost).toBe(2.8);
    expect(game.preset.eq.bands[1]).toMatchObject({ type: "lowShelf", frequency: 120, gain: 4 });
    expect(game.preset.eq.bands[2]).toMatchObject({ type: "peaking", frequency: 1000, gain: -2.5, q: 1.5 });
    expect(game.preset.eq.bands[6].gain).toBe(12); // clamped from 20
    expect(game.preset.eq.bands[7].enabled).toBe(false); // unknown filter type disables the band
    const chat = rep.imported.find((i: any) => i.preset.channel === "chat");
    expect(chat.preset.eq.enabled).toBe(false); // globalEnableState false
    expect(chat.preset.eq.bands.every((b: any) => !b.enabled)).toBe(true); // parametricEQ.enabled false
  });

  test("[fixture] includeBuiltIn also imports shipped presets; a re-import replaces instead of duplicating", async () => {
    await ctx.api.post("/api/v1/presets/import/sonar");
    const all = (await ctx.api.post("/api/v1/presets/import/sonar", { includeBuiltIn: true })).json;
    expect(all.imported).toHaveLength(4);
    expect(all.builtInSkipped).toBe(0);
    expect(all.imported.filter((i: any) => i.replaced)).toHaveLength(3);
    const presets = (await ctx.api.get("/api/v1/presets")).json;
    expect(presets.filter((p: any) => p.origin === "sonar")).toHaveLength(4);
    expect(all.imported.find((i: any) => !i.replaced).preset.channel).toBe("media");
  });

  test("imported presets are editable and deletable", async () => {
    const rep = (await ctx.api.post("/api/v1/presets/import/sonar")).json;
    if (rep.imported.length === 0) return;
    const id = rep.imported[0].preset.id;
    expect((await ctx.api.patch(`/api/v1/presets/${id}`, { name: "Renamed" })).json.name).toBe("Renamed");
    expect((await ctx.api.del(`/api/v1/presets/${id}`)).status).toBe(200);
  });

  test("an empty body and an empty object are accepted; unknown properties are 400 bad_request", async () => {
    expect((await ctx.api.post("/api/v1/presets/import/sonar")).status).toBe(200);
    expect((await ctx.api.post("/api/v1/presets/import/sonar", {})).status).toBe(200);
    expectProblem(await ctx.api.post("/api/v1/presets/import/sonar", { builtIn: true }), 400, "bad_request");
  });
});
