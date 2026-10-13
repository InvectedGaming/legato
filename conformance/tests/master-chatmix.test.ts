// PATCH /master and PUT /chatmix: master faders, the streaming mix name, ChatMix balance curve and pair rules
// (docs/API.md "Master", "ChatMix" and the Concepts table).

import { describe, expect, test } from "vitest";
import { expectProblem, expectValidation, useInstance } from "../src/context.js";

const ctx = useInstance();
const chan = async (id: string) => (await ctx.api.get(`/api/v1/channels/${id}`)).json;

describe("master", () => {
  test("get and patch: monitoring level and streaming name/mute", async () => {
    const m = (await ctx.api.get("/api/v1/master")).json;
    expect(m.monitoring.renameable).toBe(false);
    expect(m.streaming.renameable).toBe(true);
    const r = await ctx.api.patch("/api/v1/master", { monitoring: { volume: 50 }, streaming: { name: "OBS", muted: true } });
    expect(r.status).toBe(200);
    expect(r.json.monitoring.fader.volume).toBe(50);
    expect(r.json.streaming.name).toBe("OBS");
    expect(r.json.streaming.fader.muted).toBe(true);
    expect((await ctx.api.get("/api/v1/master")).json).toEqual(r.json);
  });

  test("the master faders land in every channel's effective gain", async () => {
    await ctx.api.patch("/api/v1/master", { monitoring: { volume: 50 }, streaming: { muted: true } });
    for (const id of ["game", "chat", "media", "aux"]) {
      const c = await chan(id);
      expect(c.effective.monitoringDb, id).toBeCloseTo(-12, 1);
      expect(c.effective.streamingDb, id).toBeNull();
    }
  });

  test("the streaming name resets to its default with an empty name", async () => {
    await ctx.api.patch("/api/v1/master", { streaming: { name: "OBS" } });
    const r = (await ctx.api.patch("/api/v1/master", { streaming: { name: "" } })).json;
    expect(r.streaming.name).toBe(r.streaming.defaultName);
  });

  test.each([
    [{ monitoring: { name: "Phones" } }, "monitoring.name"],
    [{ streaming: { volume: 101 } }, "streaming.volume"],
    [{ monitoring: { volume: -5 } }, "monitoring.volume"],
    [{ streaming: { name: "x".repeat(41) } }, "streaming.name"],
  ])("validation: %j is 400 naming %s", async (body, field) => {
    expectValidation(await ctx.api.patch("/api/v1/master", body), field);
  });

  test("unknown properties are 400 bad_request", async () => {
    expectProblem(await ctx.api.patch("/api/v1/master", { monitor: { volume: 1 } }), 400, "bad_request");
  });
});

describe("ChatMix", () => {
  test("defaults: balance 0, pair game (left) / chat (right), both at 100", async () => {
    const cm = (await ctx.api.get("/api/v1/chatmix")).json;
    expect(cm).toMatchObject({ balance: 0, left: "game", right: "chat", leftLevel: 100, rightLevel: 100, gameLevel: 100, chatLevel: 100 });
  });

  test("balance 0.5 fades the left side to 50% (-6 dB) and leaves streaming alone", async () => {
    const cm = (await ctx.api.put("/api/v1/chatmix", { balance: 0.5 })).json;
    expect(cm).toMatchObject({ balance: 0.5, leftLevel: 50, rightLevel: 100, gameLevel: 50, chatLevel: 100 });
    const g = await chan("game");
    expect(g.effective.monitoringDb).toBeCloseTo(-6.02, 1);
    expect(g.effective.streamingDb).toBe(0);
    expect((await chan("chat")).effective.monitoringDb).toBe(0);
  });

  test.each([
    [-1, 100, 0],
    [-0.25, 100, 75],
    [0, 100, 100],
    [0.25, 75, 100],
    [1, 0, 100],
  ])("curve: balance %d gives left %d%% and right %d%%; an end is exact silence", async (balance, left, right) => {
    const cm = (await ctx.api.put("/api/v1/chatmix", { balance })).json;
    expect(cm.leftLevel).toBeCloseTo(left, 6);
    expect(cm.rightLevel).toBeCloseTo(right, 6);
    const g = await chan("game");
    const c = await chan("chat");
    expect(g.effective.monitoringDb === null).toBe(left === 0);
    expect(c.effective.monitoringDb === null).toBe(right === 0);
    expect(g.effective.streamingDb).toBe(0); // ChatMix never touches streaming
    expect(c.effective.streamingDb).toBe(0);
    expect((await chan("media")).effective.monitoringDb).toBe(0); // outside the pair
  });

  test("pair and balance in one request; channels outside the pair are not affected", async () => {
    const cm = (await ctx.api.put("/api/v1/chatmix", { left: "chat", right: "media", balance: 0.5 })).json;
    expect(cm).toMatchObject({ left: "chat", right: "media", balance: 0.5, leftLevel: 50, rightLevel: 100, gameLevel: 100, chatLevel: 50 });
    expect((await chan("game")).effective.monitoringDb).toBe(0);
    expect((await chan("chat")).effective.monitoringDb).toBeCloseTo(-6.02, 1);
    expect((await chan("media")).effective.monitoringDb).toBe(0);
    expect((await chan("chat")).effective.streamingDb).toBe(0);
    expect((await ctx.api.get("/api/v1/state")).json.chatMix.left).toBe("chat");
  });

  test("changing only the pair keeps the balance and frees the old channel", async () => {
    await ctx.api.put("/api/v1/chatmix", { balance: 1 }); // game silent
    expect((await chan("game")).effective.monitoringDb).toBeNull();
    const cm = (await ctx.api.put("/api/v1/chatmix", { left: "media", right: "aux" })).json;
    expect(cm.balance).toBe(1);
    expect(cm.leftLevel).toBe(0);
    expect((await chan("game")).effective.monitoringDb).toBe(0);
    expect((await chan("media")).effective.monitoringDb).toBeNull();
  });

  test("swapping left and right is allowed", async () => {
    const cm = (await ctx.api.put("/api/v1/chatmix", { left: "chat", right: "game" })).json;
    expect([cm.left, cm.right]).toEqual(["chat", "game"]);
  });

  test.each([
    [{ balance: 1.5 }, "balance"],
    [{ balance: -1.01 }, "balance"],
    [{}, "balance"],
    [{ balance: null }, "balance"],
    [{ left: "chat", right: "chat" }, "right"],
    [{ left: "chat" }, "left"], // right is still chat
    [{ right: "game" }, "right"], // left is still game
    [{ left: "mic" }, "left"],
    [{ right: "mic" }, "right"],
  ])("validation: %j is 400 validation_failed naming %s, and nothing changes", async (body, field) => {
    expectValidation(await ctx.api.put("/api/v1/chatmix", body), field);
    expect((await ctx.api.get("/api/v1/chatmix")).json).toMatchObject({ balance: 0, left: "game", right: "chat" });
  });

  test("a bad balance with a valid pair changes neither", async () => {
    expectValidation(await ctx.api.put("/api/v1/chatmix", { left: "chat", right: "media", balance: 2 }), "balance");
    expect((await ctx.api.get("/api/v1/chatmix")).json.left).toBe("game");
  });

  test.each([[{ left: "stream" }], [{ left: "nope", right: "game" }], [{ right: 3 }], [{ balance: "half" }], [{ blance: 0 }]])(
    "unknown channel ids, wrong types and unknown properties are 400 bad_request: %j",
    async (body) => {
      expectProblem(await ctx.api.put("/api/v1/chatmix", body), 400, "bad_request");
    },
  );
});
