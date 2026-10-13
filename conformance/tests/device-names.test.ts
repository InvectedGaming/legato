// Windows device names with the rename helper absent (the harness passes --no-rename-helper, so nothing is ever renamed):
// capability off with a reason, 503 helper_unavailable, request validation, the re-apply setting (docs/API.md "Windows device names").

import { describe, expect, test } from "vitest";
import { expectProblem, expectValidation, useInstance } from "../src/context.js";

const ctx = useInstance();

describe("device names without the helper", () => {
  test("GET /device-names: helper unavailable with a reason, six lines in documented order", async () => {
    const n = (await ctx.api.get("/api/v1/device-names")).json;
    expect(n.helperAvailable).toBe(false);
    expect(typeof n.helperError).toBe("string");
    expect(n.helperError.length).toBeGreaterThan(0);
    expect(n.nameMaxLength).toBe(32);
    expect(n.lines.map((l: any) => l.target)).toEqual(["game", "chat", "media", "aux", "mic", "streaming"]);
    expect(n.lines.map((l: any) => l.line)).toEqual([1, 2, 3, 4, 5, 6]);
    const v = (await ctx.api.get("/api/v1/version")).json;
    expect(v.capabilities.deviceRename).toBe(false);
    expect(v.deviceRenameError).toBe(n.helperError);
    expect((await ctx.api.get("/api/v1/state")).json.deviceNames).toEqual(n);
  });

  test("[fixture] lines show the driver names and nothing applied", async () => {
    const n = (await ctx.api.get("/api/v1/device-names")).json;
    for (const l of n.lines) {
      expect(l.playbackName).toBe(`Line ${l.line}`);
      expect(l.recordingName).toBe(`Line ${l.line}`);
      expect(l.appliedName).toBeNull();
    }
  });

  test("renaming a channel's cable is 503 helper_unavailable with a detail", async () => {
    for (const body of [{}, { name: "Discord" }, { restore: true }]) {
      const p = expectProblem(await ctx.api.post("/api/v1/channels/chat/rename-device", body), 503, "helper_unavailable");
      expect(typeof p.detail).toBe("string");
    }
    expectProblem(await ctx.api.post("/api/v1/master/streaming/rename-device", { name: "OBS Mix" }), 503, "helper_unavailable");
    expectProblem(await ctx.api.post("/api/v1/channels/mic/rename-device", {}), 503, "helper_unavailable");
  });

  test("an unknown channel is 404 before the helper is asked", async () => {
    expectProblem(await ctx.api.post("/api/v1/channels/stream/rename-device", {}), 404, "not_found");
    expectProblem(await ctx.api.post("/api/v1/channels/nope/rename-device", { name: "x" }), 404, "not_found");
  });

  test.each([
    [{ name: "Line 3" }],
    [{ name: "a/b" }],
    [{ name: "   " }],
    [{ name: "x".repeat(33) }],
    [{ name: "zero​width" }],
    [{ name: "bidi‮evil" }],
    [{ name: "Game", restore: true }],
  ])("an invalid request is 400 validation_failed even without the helper: %j", async (body) => {
    expectValidation(await ctx.api.post("/api/v1/channels/chat/rename-device", body), "name");
  });

  test("wrong types and unknown properties are 400 bad_request", async () => {
    expectProblem(await ctx.api.post("/api/v1/channels/chat/rename-device", { name: 5 }), 400, "bad_request");
    expectProblem(await ctx.api.post("/api/v1/channels/chat/rename-device", { nam: "x" }), 400, "bad_request");
  });

  test("the re-apply setting can be changed and is returned", async () => {
    const off = (await ctx.api.patch("/api/v1/device-names", { reapplyOnStart: false })).json;
    expect(off.reapplyOnStart).toBe(false);
    expect((await ctx.api.get("/api/v1/device-names")).json.reapplyOnStart).toBe(false);
    expect((await ctx.api.patch("/api/v1/device-names", { reapplyOnStart: true })).json.reapplyOnStart).toBe(true);
    expectProblem(await ctx.api.patch("/api/v1/device-names", { reapplyOnStart: "yes" }), 400, "bad_request");
    expectProblem(await ctx.api.patch("/api/v1/device-names", { reapply: true }), 400, "bad_request");
  });
});
