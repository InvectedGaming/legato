// Behaviour the spec pins down beyond the shapes (docs/BEHAVIOUR.md): the compressor amount mapping, built-in presets, the
// Sonar import report, how reported numbers are computed and rounded, and the EQ response formulas. The expected values come
// from spec/*.json and conformance/src/behaviour.ts, never from one implementation.

import { describe, expect, test } from "vitest";
import { expectProblem, expectValidation, useInstance } from "../src/context.js";
import { chatMixGains, faderGain, gainDb, readFixture, readSpec, response, roundAway, type EqParams } from "../src/behaviour.js";

const ctx = useInstance();
const MIC = "/api/v1/channels/mic/processing";

describe("compressor amount (spec/compressor-amount.json)", () => {
  const spec = readSpec("compressor-amount.json");
  const keys = ["thresholdDb", "ratio", "attackMs", "releaseMs", "kneeDb", "makeupDb"] as const;

  test("every table row: PATCH simple + amount, then GET shows exactly that row as effective", async () => {
    for (const row of spec.table) {
      await ctx.api.patch(MIC, { compressor: { mode: "simple", amount: row.amount } });
      const eff = (await ctx.api.get(MIC)).json.compressor.effective;
      for (const k of keys) expect(eff[k], `amount ${row.amount}: ${k}`).toBe(row[k]);
    }
  });

  test("an amount not in the table follows the formula", async () => {
    const c = spec.constants;
    for (const amount of [7.5, 41.25, 88.888]) {
      const a = amount / 100;
      const t = roundAway(c.thresholdAt0 + (c.thresholdAt100 - c.thresholdAt0) * a, 2);
      const r = roundAway(c.ratioAt0 + (c.ratioAt100 - c.ratioAt0) * a, 2);
      const m = roundAway(-t * (1 - 1 / r) * 0.5, 2);
      const eff = (await ctx.api.patch(MIC, { compressor: { mode: "simple", amount } })).json.compressor.effective;
      expect(eff).toEqual({ thresholdDb: t, ratio: r, attackMs: c.attackMs, releaseMs: c.releaseMs, kneeDb: c.kneeDb, makeupDb: m });
    }
  });

  test("manual mode: effective is the manual values rounded to 2 decimals; switching back restores the amount mapping", async () => {
    const manual = { thresholdDb: -24.444, ratio: 3.333, attackMs: 2.005, releaseMs: 250, kneeDb: 4.5, makeupDb: 3.125 };
    const r = (await ctx.api.patch(MIC, { compressor: { mode: "manual", ...manual } })).json.compressor;
    expect(r.effective).toEqual({ thresholdDb: -24.44, ratio: 3.33, attackMs: 2.01, releaseMs: 250, kneeDb: 4.5, makeupDb: 3.13 });
    expect(r.thresholdDb).toBe(-24.444); // stored as sent
    const back = (await ctx.api.patch(MIC, { compressor: { mode: "simple" } })).json.compressor;
    const row = spec.table.find((x: any) => x.amount === back.amount);
    for (const k of keys) expect(back.effective[k]).toBe(row[k]);
  });

  test("the default (amount 50) and the reset give the amount-50 row", async () => {
    const row = spec.table.find((x: any) => x.amount === 50);
    const eff = (await ctx.api.post(MIC + "/reset")).json.compressor.effective;
    for (const k of keys) expect(eff[k]).toBe(row[k]);
  });
});

describe("built-in presets (spec/presets.builtin.json)", () => {
  const spec = readSpec("presets.builtin.json").presets;

  test("GET /presets starts with exactly the spec's presets, in order, with exactly its values", async () => {
    const all = (await ctx.api.get("/api/v1/presets")).json;
    expect(all.filter((p: any) => p.builtIn)).toEqual(spec);
    expect(all.slice(0, spec.length)).toEqual(spec);
  });

  test("each built-in preset applies its exact values to a channel of its category", async () => {
    for (const p of spec) {
      const ch = p.category === "mic" ? "mic" : "aux";
      const r = (await ctx.api.put(`/api/v1/channels/${ch}/eq/preset`, { presetId: p.id })).json;
      expect([r.presetId, r.presetName, r.modified]).toEqual([p.id, p.name, false]);
      expect(r.eq).toEqual(p.eq);
    }
  });

  test("?channel filters: a category's presets for that channel or for any", async () => {
    const ids = async (c: string) => (await ctx.api.get(`/api/v1/presets?channel=${c}`)).json.map((p: any) => p.id);
    const want = (c: string) => spec.filter((p: any) => (c === "mic" ? p.category === "mic" : p.category === "channel" && (p.channel === null || p.channel === c))).map((p: any) => p.id);
    for (const c of ["game", "chat", "media", "aux", "mic"]) expect(await ids(c)).toEqual(want(c));
  });
});

describe("Sonar import report (fixtures/sonar-import.expected.json)", () => {
  const expected = readFixture("sonar-import.expected.json");
  const shape = (rep: any) => ({
    imported: rep.imported.map((i: any) => ({
      preset: { name: i.preset.name, builtIn: i.preset.builtIn, origin: i.preset.origin, channel: i.preset.channel, category: i.preset.category, eq: i.preset.eq },
      replaced: i.replaced,
      ignoredFields: [...i.ignoredFields].sort(),
      warningFields: i.warnings.map((w: string) => w.split(": ")[0]).sort(),
    })),
    skipped: rep.skipped.map((s: any) => ({ name: s.name, role: s.role })),
  });
  const want = (rows: any[], replaced: boolean) => ({
    imported: rows.map((i) => ({ preset: i.preset, replaced, ignoredFields: i.ignoredFields, warningFields: i.warningFields })),
    skipped: expected.skipped,
  });

  test("[fixture] includeBuiltIn: every importable config, mapped exactly; then a re-import replaces each one", async () => {
    const first = (await ctx.api.post("/api/v1/presets/import/sonar", { includeBuiltIn: true })).json;
    expect(shape(first)).toEqual(want(expected.imported, false));
    expect(first.builtInSkipped).toBe(expected.includeBuiltIn.builtInSkipped);
    for (const s of first.skipped) expect(typeof s.reason).toBe("string");
    const again = (await ctx.api.post("/api/v1/presets/import/sonar", { includeBuiltIn: true })).json;
    expect(shape(again)).toEqual(want(expected.imported, true));
    expect(again.imported.map((i: any) => i.preset.id)).toEqual(first.imported.map((i: any) => i.preset.id)); // same presets, replaced in place
  });

  test("[fixture] default: only the user's own configs; the shipped one is counted in builtInSkipped", async () => {
    const rep = (await ctx.api.post("/api/v1/presets/import/sonar")).json;
    const rows = expected.imported.filter((i: any) => !i.isPreset);
    expect(rows.map((i: any) => i.sonarRole)).toEqual(expected.default.importedRoles);
    expect(shape(rep)).toEqual(want(rows, false));
    expect(rep.builtInSkipped).toBe(expected.default.builtInSkipped);
  });
});

describe("reported numbers (docs/BEHAVIOUR.md \"Numbers on the wire\")", () => {
  test("fader gainDb for every whole position, and fractional ones, is 20 log10((v/100)^2) rounded half away to 0.1 dB", async () => {
    const volumes = [...Array.from({ length: 101 }, (_, i) => i), 0.5, 12.34, 70.71, 99.95];
    for (const v of volumes) {
      const ch = (await ctx.api.patch("/api/v1/channels/media", { monitoring: { volume: v, muted: true } })).json;
      expect(ch.monitoring.gainDb, `volume ${v}`).toBe(gainDb(faderGain(v))); // mute does not change gainDb
      expect(ch.effective.monitoringDb).toBeNull(); // but effective is silence
    }
  });

  test("effective gain = (fader x ChatMix) x master for app channels, (main x fader) x master for the mic", async () => {
    await ctx.api.put("/api/v1/chatmix", { left: "game", right: "chat", balance: 0.37 });
    await ctx.api.patch("/api/v1/master", { monitoring: { volume: 83 }, streaming: { volume: 61 } });
    await ctx.api.patch("/api/v1/channels/chat", { monitoring: { volume: 77 }, streaming: { volume: 45 } });
    await ctx.api.patch("/api/v1/channels/mic", { main: { volume: 66 }, monitoring: { volume: 90, muted: false }, streaming: { volume: 55 } });
    const [cmL] = chatMixGains(0.37);
    const chs = (await ctx.api.get("/api/v1/channels")).json;
    const chat = chs.find((c: any) => c.id === "chat");
    const game = chs.find((c: any) => c.id === "game");
    const mic = chs.find((c: any) => c.id === "mic");
    expect(chat.effective).toEqual({ monitoringDb: gainDb(faderGain(77) * 1 * faderGain(83)), streamingDb: gainDb(faderGain(45) * faderGain(61)) });
    expect(game.effective.monitoringDb).toBe(gainDb(faderGain(100) * cmL * faderGain(83)));
    expect(mic.effective).toEqual({
      monitoringDb: gainDb(faderGain(66) * faderGain(90) * faderGain(83)),
      streamingDb: gainDb(faderGain(66) * faderGain(55) * faderGain(61)),
    });
  });

  test("ChatMix levels are 100 x amplitude rounded half away to 0.1", async () => {
    for (const b of [-1, -0.9995, -0.5, -0.12345, 0, 0.00049, 0.25, 0.3, 0.9975, 1]) {
      const cm = (await ctx.api.put("/api/v1/chatmix", { balance: b })).json;
      const [l, r] = chatMixGains(b);
      expect([cm.leftLevel, cm.rightLevel], `balance ${b}`).toEqual([roundAway(l * 100, 1), roundAway(r * 100, 1)]);
    }
  });
});

describe("EQ response (docs/BEHAVIOUR.md \"EQ filters\")", () => {
  const flat = (): EqParams => ({
    enabled: true, preamp: 0, bassBoost: 0, trebleBoost: 0, voiceClarity: 0, limiter: true,
    bands: [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000].map((frequency) => ({ enabled: true, type: "peaking", frequency, gain: 0, q: 1.41 })),
  });
  const cases: [string, (e: EqParams) => void][] = [
    ["flat", () => {}],
    ["every band type", (e) => {
      e.bands[0] = { enabled: true, type: "highPass", frequency: 80, gain: 0, q: 0.7071 };
      e.bands[1] = { enabled: true, type: "lowShelf", frequency: 120, gain: 4, q: 0.7071 };
      e.bands[2] = { enabled: true, type: "peaking", frequency: 1000, gain: -2.5, q: 1.5 };
      e.bands[3] = { enabled: true, type: "highShelf", frequency: 6000, gain: 3, q: 0.7071 };
      e.bands[4] = { enabled: true, type: "notch", frequency: 50, gain: 0, q: 8 };
      e.bands[5] = { enabled: true, type: "lowPass", frequency: 18000, gain: 0, q: 0.7071 };
    }],
    ["tone controls and preamp", (e) => Object.assign(e, { preamp: -4.5, bassBoost: 6, trebleBoost: -3, voiceClarity: 4 })],
    ["extreme values and a disabled band", (e) => {
      e.bands[6] = { enabled: true, type: "peaking", frequency: 20, gain: 12, q: 0.1 };
      e.bands[7] = { enabled: true, type: "peaking", frequency: 20000, gain: -12, q: 10 };
      e.bands[8] = { enabled: false, type: "peaking", frequency: 3000, gain: 12, q: 1 };
      e.bands[9] = { enabled: true, type: "highShelf", frequency: 20000, gain: 12, q: 10 };
    }],
  ];

  test.each(cases)("%s: every point matches the RBJ formulas (0.005 dB), frequencies are log-spaced and rounded to 0.01 Hz", async (_name, edit) => {
    const eq = flat();
    edit(eq);
    const body = { ...eq, bands: eq.bands.map((b, index) => ({ index, ...b })) };
    expect((await ctx.api.patch("/api/v1/channels/game/eq", body)).status).toBe(200);
    for (const points of [2, 128, 401]) {
      const r = (await ctx.api.get(`/api/v1/channels/game/eq/response?points=${points}`)).json;
      expect([r.sampleRate, r.points.length]).toEqual([48000, points]);
      const want = response(eq, points);
      r.points.forEach((p: any, i: number) => {
        expect(Math.abs(p.frequency - want[i].frequency), `point ${i} frequency`).toBeLessThanOrEqual(0.0051);
        expect(Math.abs(p.gainDb - want[i].gainDb), `point ${i} (${want[i].frequency} Hz)`).toBeLessThanOrEqual(0.005);
        expect(p.frequency).toBe(roundAway(p.frequency, 2));
        expect(p.gainDb).toBe(roundAway(p.gainDb, 3));
      });
    }
  });

  test("the curve ignores the global switch and the limiter", async () => {
    await ctx.api.patch("/api/v1/channels/game/eq", { bassBoost: 5 });
    const on = (await ctx.api.get("/api/v1/channels/game/eq/response?points=16")).json.points;
    await ctx.api.patch("/api/v1/channels/game/eq", { enabled: false, limiter: false });
    const r = (await ctx.api.get("/api/v1/channels/game/eq/response?points=16")).json;
    expect(r.enabled).toBe(false);
    expect(r.points).toEqual(on);
  });
});

describe("request parsing and problem codes (docs/API.md \"Errors\")", () => {
  // bad_request: the request cannot be read as the documented shape. validation_failed: it can, but a value is not allowed.
  test.each([
    ["PATCH", "/api/v1/channels/game", "", "an empty body"],
    ["PATCH", "/api/v1/channels/game", "null", "JSON null"],
    ["PATCH", "/api/v1/channels/game", "[]", "an array instead of an object"],
    ["PATCH", "/api/v1/channels/game", '{"monitoring":{"volume":10}', "truncated JSON"],
    ["PATCH", "/api/v1/channels/game", '{"Monitoring":{"volume":10}}', "property names are case-sensitive"],
    ["PATCH", "/api/v1/channels/game", '{"monitoring":{"volume":"10"}}', "a number sent as a string"],
    ["PATCH", "/api/v1/channels/game", '{"monitoring":{"volume":10,"volume":20}}', "a duplicate property"],
    ["PATCH", "/api/v1/channels/game/eq", '{"bands":[{"index":0,"type":"Peaking"}]}', "enum strings are case-sensitive"],
    ["PATCH", "/api/v1/channels/game/eq", '{"bands":[{"index":0,"type":2}]}', "an enum as a number"],
    ["PUT", "/api/v1/chatmix", '{"left":"Game"}', "an id in the wrong case"],
    ["PUT", "/api/v1/settings", '{"document":5}', "document of the wrong JSON type"],
    ["PUT", "/api/v1/settings", '{"document":[]}', "document as an array"],
    ["GET", "/api/v1/presets?channel=stream", null, "an unknown enum value in the query"],
    ["GET", "/api/v1/channels/game/eq/response?points=abc", null, "a non-integer query number"],
  ])("%s %s with %s (%s) is 400 bad_request", async (method, path, raw, _why) => {
    expectProblem(await ctx.api.req(method, path, raw === null ? {} : { raw }), 400, "bad_request");
  });

  test.each([
    ["PUT", "/api/v1/settings", "{}", "document"],
    ["PUT", "/api/v1/settings", '{"document":null}', "document"],
    ["PATCH", MIC, "{}", "enabled"],
    ["PUT", "/api/v1/chatmix", "{}", "balance"],
    ["PUT", "/api/v1/chatmix", '{"left":"mic"}', "left"],
    ["PUT", "/api/v1/devices/output", "{}", "id"],
    ["PUT", "/api/v1/sessions/1111/route", "{}", "channel"],
    ["PUT", "/api/v1/channels/game/eq/preset", '{"presetId":""}', "presetId"],
    ["POST", "/api/v1/presets", '{"name":""}', "name"],
    ["PATCH", "/api/v1/channels/game", '{"monitoring":{"volume":100.5}}', "monitoring.volume"],
    ["GET", "/api/v1/channels/game/eq/response?points=1", null, "points"],
  ])("%s %s with %s is 400 validation_failed naming %s", async (method, path, raw, field) => {
    expectValidation(await ctx.api.req(method, path, raw === null ? {} : { raw }), field);
  });

  test("a body whose only problem is the content type is 415; a validation problem always carries errors", async () => {
    expectProblem(await ctx.api.req("PATCH", "/api/v1/channels/game", { raw: "{}", contentType: "text/plain" }), 415, "unsupported_media_type");
    const p = expectValidation(await ctx.api.patch("/api/v1/master", { monitoring: { volume: -1 } }), "monitoring.volume");
    expect(Array.isArray(p.errors["monitoring.volume"])).toBe(true);
  });
});
