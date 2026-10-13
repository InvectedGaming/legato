// GET/PUT /settings: export, restore round-trip of everything the document holds, and validation
// (docs/API.md "Settings": the document is opaque, so only its round-trip is part of the contract).

import { expect, test } from "vitest";
import { expectProblem, expectValidation, useInstance } from "../src/context.js";

const ctx = useInstance();

test("export returns { path, document }; the path is the --settings file when the suite launched the instance", async () => {
  const s = (await ctx.api.get("/api/v1/settings")).json;
  expect(typeof s.path).toBe("string");
  expect(typeof s.document).toBe("object");
  if (ctx.inst.settingsPath) expect(s.path.toLowerCase()).toBe(ctx.inst.settingsPath.toLowerCase());
});

test("restore round-trip: channels, master, ChatMix, EQ and mic processing come back", async () => {
  const set = async () => {
    await ctx.api.patch("/api/v1/channels/media", { name: "Music", monitoring: { volume: 30 }, streaming: { muted: true } });
    await ctx.api.patch("/api/v1/master", { monitoring: { volume: 80 }, streaming: { name: "OBS" } });
    await ctx.api.put("/api/v1/chatmix", { left: "aux", right: "media", balance: -0.5 });
    await ctx.api.patch("/api/v1/channels/game/eq", { bassBoost: 4, bands: [{ index: 2, gain: -3 }] });
    await ctx.api.patch("/api/v1/channels/mic/eq", { trebleBoost: 2 });
    await ctx.api.patch("/api/v1/channels/mic/processing", { enabled: true, gate: { thresholdDb: -40 } });
  };
  await set();
  const snapshot = async () => {
    const s = (await ctx.api.get("/api/v1/state")).json;
    return { channels: s.channels, master: s.master, chatMix: s.chatMix, eq: s.eq, micProcessing: s.micProcessing };
  };
  const wanted = await snapshot();
  const doc = (await ctx.api.get("/api/v1/settings")).json.document;

  await ctx.api.patch("/api/v1/channels/media", { name: "", monitoring: { volume: 90 }, streaming: { muted: false } });
  await ctx.api.patch("/api/v1/master", { monitoring: { volume: 100 }, streaming: { name: "" } });
  await ctx.api.put("/api/v1/chatmix", { left: "game", right: "chat", balance: 0 });
  await ctx.api.put("/api/v1/channels/game/eq/preset", { presetId: "flat" });
  await ctx.api.put("/api/v1/channels/mic/eq/preset", { presetId: "mic-flat" });
  await ctx.api.post("/api/v1/channels/mic/processing/reset");
  expect(await snapshot()).not.toEqual(wanted);

  const r = await ctx.api.put("/api/v1/settings", { document: doc });
  expect(r.status).toBe(200);
  expect(r.json).toHaveProperty("document");
  expect(await snapshot()).toEqual(wanted);
});

test("restoring the exported document unchanged changes nothing", async () => {
  await ctx.api.patch("/api/v1/channels/chat", { name: "Discord" });
  const before = (await ctx.api.get("/api/v1/state")).json;
  const doc = (await ctx.api.get("/api/v1/settings")).json.document;
  expect((await ctx.api.put("/api/v1/settings", { document: doc })).status).toBe(200);
  const after = (await ctx.api.get("/api/v1/state")).json;
  expect({ ...after, version: 0 }).toEqual({ ...before, version: 0 });
});

test("restore emits deltas, so the version goes up when something changed", async () => {
  const doc = (await ctx.api.get("/api/v1/settings")).json.document;
  await ctx.api.patch("/api/v1/channels/aux", { monitoring: { volume: 10 } });
  const v = (await ctx.api.get("/api/v1/state")).json.version;
  const r = await ctx.api.put("/api/v1/settings", { document: doc });
  expect(r.stateVersion).toBeGreaterThan(v);
  expect((await ctx.api.get("/api/v1/channels/aux")).json.monitoring.volume).toBe(100);
});

test("a document of the wrong JSON type is 400 bad_request", async () => {
  expectProblem(await ctx.api.put("/api/v1/settings", { document: 5 }), 400, "bad_request");
});

test.each([
  [{}, "document"],
  [{ document: null }, "document"],
])("validation: %j is 400 validation_failed", async (body, field) => {
  expectValidation(await ctx.api.put("/api/v1/settings", body), field);
});

test("a document the server cannot parse is 400 bad_request", async () => {
  expectProblem(await ctx.api.put("/api/v1/settings", { document: { chatMix: "left" } }), 400, "bad_request");
});

test("unknown top-level properties are 400 bad_request", async () => {
  const doc = (await ctx.api.get("/api/v1/settings")).json.document;
  expectProblem(await ctx.api.put("/api/v1/settings", { document: doc, extra: true }), 400, "bad_request");
});
