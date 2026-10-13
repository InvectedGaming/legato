// GET /state, /channels, PATCH /channels/{id}: faders, names, the mic main fader, validation (docs/API.md "Channels").

import { describe, expect, test } from "vitest";
import { expectProblem, expectValidation, useInstance } from "../src/context.js";
import { CHANNELS } from "../src/fixture.js";

const ctx = useInstance();

describe("state snapshot", () => {
  test("has every section, in the documented order of channels, with X-State-Version = version", async () => {
    const r = await ctx.api.get("/api/v1/state");
    const s = r.json;
    expect(r.stateVersion).toBe(s.version);
    for (const k of ["version", "channels", "master", "chatMix", "devices", "sessions", "engine", "eq", "presets", "micProcessing", "deviceNames"])
      expect(s, k).toHaveProperty(k);
    expect(s.channels.map((c: any) => c.id)).toEqual([...CHANNELS]);
    expect(s.eq.map((e: any) => e.channel)).toEqual([...CHANNELS]);
    expect(s.master.monitoring.id).toBe("monitoring");
    expect(s.master.streaming.id).toBe("streaming");
  });

  test("only the mic has a main fader; playback channels are routable, the mic is not", async () => {
    const s = (await ctx.api.get("/api/v1/state")).json;
    for (const c of s.channels) {
      if (c.id === "mic") {
        expect(c.kind).toBe("microphone");
        expect(c.routable).toBe(false);
        expect(c.main).not.toBeNull();
      } else {
        expect(c.kind).toBe("playback");
        expect(c.routable).toBe(true);
        expect(c.main).toBeNull();
      }
    }
  });

  test("[fixture] every cable is mapped: channels to lines 1-5, the streaming mix to line 6", async () => {
    const s = (await ctx.api.get("/api/v1/state")).json;
    s.channels.forEach((c: any, i: number) => {
      expect(c.virtualDevice.mapped).toBe(true);
      expect(c.virtualDevice.line).toBe(i + 1);
      expect(c.virtualDevice.appEndpoint).toBe(`Line ${i + 1} (Virtual Audio Cable)`);
    });
    expect(s.master.streaming.virtualDevice.line).toBe(6);
    expect(s.master.monitoring.virtualDevice).toBeNull();
    expect(s.master.monitoring.renameable).toBe(false);
    expect(s.master.streaming.renameable).toBe(true);
  });

  test("[fixture] virtual-cable endpoints are never listed as devices", async () => {
    const d = (await ctx.api.get("/api/v1/state")).json.devices;
    for (const x of [...d.outputs, ...d.inputs]) expect(x.name).not.toContain("Virtual Audio Cable");
    expect(d.outputs).toHaveLength(2);
    expect(d.inputs).toHaveLength(2);
  });
});

describe("channels", () => {
  test("list and get agree", async () => {
    const list = (await ctx.api.get("/api/v1/channels")).json;
    expect(list.map((c: any) => c.id)).toEqual([...CHANNELS]);
    for (const c of list) expect((await ctx.api.get(`/api/v1/channels/${c.id}`)).json).toEqual(c);
    const game = list[0];
    expect(game.name).toBe("Game");
    expect(game.defaultName).toBe("Game");
  });

  test.each([["stream"], ["Game"], ["nope"], ["monitoring"]])("unknown channel id '%s' is 404 for GET and PATCH", async (id) => {
    expectProblem(await ctx.api.get(`/api/v1/channels/${id}`), 404, "not_found");
    expectProblem(await ctx.api.patch(`/api/v1/channels/${id}`, {}), 404, "not_found");
  });

  test("PATCH updates faders, returns the channel, and bumps the version by one", async () => {
    const before = (await ctx.api.get("/api/v1/state")).stateVersion;
    const r = await ctx.api.patch("/api/v1/channels/game", { monitoring: { volume: 50 }, streaming: { muted: true } });
    expect(r.status).toBe(200);
    const g = r.json;
    expect(g.monitoring.volume).toBe(50);
    expect(g.monitoring.gainDb).toBeCloseTo(-12, 1); // square-law taper: 50 = -12 dB
    expect(g.monitoring.muted).toBe(false); // untouched
    expect(g.streaming.muted).toBe(true);
    expect(g.streaming.volume).toBe(100); // untouched
    expect(g.effective.streamingDb).toBeNull(); // muted = silent
    expect(g.effective.monitoringDb).toBeCloseTo(-12, 1);
    expect(r.stateVersion).toBe(before + 1);
    expect((await ctx.api.get("/api/v1/channels/game")).json).toEqual(g);
  });

  test("taper: 100 = 0 dB, 0 = silence (gainDb null-or-very-low, effective null)", async () => {
    const full = (await ctx.api.patch("/api/v1/channels/chat", { monitoring: { volume: 100 } })).json;
    expect(full.monitoring.gainDb).toBe(0);
    expect(full.effective.monitoringDb).toBe(0);
    const zero = (await ctx.api.patch("/api/v1/channels/chat", { monitoring: { volume: 0 } })).json;
    expect(zero.effective.monitoringDb).toBeNull();
  });

  test("an empty PATCH changes nothing and returns the channel", async () => {
    const before = (await ctx.api.get("/api/v1/channels/media")).json;
    const r = await ctx.api.patch("/api/v1/channels/media", {});
    expect(r.status).toBe(200);
    expect(r.json).toEqual(before);
  });

  test("null properties do not change", async () => {
    await ctx.api.patch("/api/v1/channels/media", { monitoring: { volume: 30 } });
    const r = await ctx.api.patch("/api/v1/channels/media", { monitoring: { volume: null, muted: true }, name: null });
    expect(r.status).toBe(200);
    expect(r.json.monitoring).toMatchObject({ volume: 30, muted: true });
    expect(r.json.name).toBe("Media");
  });

  test("names are trimmed, and an empty name resets to defaultName", async () => {
    const renamed = (await ctx.api.patch("/api/v1/channels/chat", { name: "  Discord  " })).json;
    expect(renamed.name).toBe("Discord");
    expect(renamed.defaultName).toBe("Chat");
    expect((await ctx.api.patch("/api/v1/channels/chat", { name: "" })).json.name).toBe("Chat");
  });

  test("a name of exactly nameMaxLength (40) is accepted", async () => {
    const name = "x".repeat(40);
    expect((await ctx.api.patch("/api/v1/channels/aux", { name })).json.name).toBe(name);
  });

  test("muting the mic main fader silences the mic in every mix", async () => {
    await ctx.api.patch("/api/v1/channels/mic", { monitoring: { muted: false, volume: 100 } });
    const mic = (await ctx.api.patch("/api/v1/channels/mic", { main: { muted: true } })).json;
    expect(mic.main.muted).toBe(true);
    expect(mic.effective.monitoringDb).toBeNull();
    expect(mic.effective.streamingDb).toBeNull();
  });

  test("the mic main fader feeds the effective gain of both mixes", async () => {
    await ctx.api.patch("/api/v1/channels/mic", { monitoring: { muted: false, volume: 100 }, streaming: { muted: false, volume: 100 } });
    const mic = (await ctx.api.patch("/api/v1/channels/mic", { main: { volume: 50, muted: false } })).json;
    expect(mic.effective.monitoringDb).toBeCloseTo(-12, 1);
    expect(mic.effective.streamingDb).toBeCloseTo(-12, 1);
  });

  test.each([
    [{ monitoring: { volume: 150 } }, "monitoring.volume"],
    [{ monitoring: { volume: 100.5 } }, "monitoring.volume"],
    [{ streaming: { volume: -1 } }, "streaming.volume"],
    [{ main: { volume: 10 } }, "main"],
    [{ name: "x".repeat(41) }, "name"],
    [{ name: "bad\u0007name" }, "name"],
  ])("validation: %j is 400 validation_failed naming %s", async (body, field) => {
    const before = (await ctx.api.get("/api/v1/channels/game")).json;
    expectValidation(await ctx.api.patch("/api/v1/channels/game", body), field);
    expect((await ctx.api.get("/api/v1/channels/game")).json).toEqual(before);
  });

  test("a rejected PATCH applies nothing, even its valid parts (atomic)", async () => {
    const before = (await ctx.api.get("/api/v1/channels/game")).json;
    expectValidation(await ctx.api.patch("/api/v1/channels/game", { name: "Valid", monitoring: { volume: 101 } }), "monitoring.volume");
    expect((await ctx.api.get("/api/v1/channels/game")).json).toEqual(before);
  });

  test.each([
    ['{"volum":1}'],
    ['{"monitoring":{"volume":"loud"}}'],
    ['{"monitoring":{"muted":"yes"}}'],
    ['{"monitoring":{"volumee":1}}'],
    ['{"monitoring":'],
    ['"just a string"'],
  ])("bad shape %s is 400 bad_request", async (raw) => {
    expectProblem(await ctx.api.req("PATCH", "/api/v1/channels/game", { raw }), 400, "bad_request");
  });
});
