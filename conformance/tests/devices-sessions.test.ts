// Devices (selection, refresh), app sessions and per-app routing, which the harness always simulates
// (docs/API.md "Devices", "Sessions and routing", and --fake-routing under "Building a frontend").

import { describe, expect, test } from "vitest";
import { expectProblem, expectValidation, useInstance } from "../src/context.js";
import { FIXTURE } from "../src/fixture.js";

const ctx = useInstance();

describe("devices", () => {
  test("shape: outputs and inputs; exactly the selected ids are flagged selected", async () => {
    const d = (await ctx.api.get("/api/v1/devices")).json;
    for (const [list, sel] of [[d.outputs, d.selectedOutputId], [d.inputs, d.selectedInputId]] as const) {
      expect(Array.isArray(list)).toBe(true);
      for (const x of list) expect(x.selected).toBe(x.id === sel);
      expect(list.filter((x: any) => x.isWindowsDefault).length).toBeLessThanOrEqual(1);
    }
  });

  test("[fixture] select output and input; the master shows the selected output", async () => {
    let d = (await ctx.api.put("/api/v1/devices/output", { id: FIXTURE.headphones })).json;
    expect(d.selectedOutputId).toBe(FIXTURE.headphones);
    expect(d.outputs.find((o: any) => o.id === FIXTURE.headphones).selected).toBe(true);
    d = (await ctx.api.put("/api/v1/devices/input", { id: FIXTURE.solocast })).json;
    expect(d.selectedInputId).toBe(FIXTURE.solocast);
    expect((await ctx.api.get("/api/v1/master")).json.monitoring.outputDevice.id).toBe(FIXTURE.headphones);
    // The Windows default does not move: only the mixer's own setting changes.
    expect(d.outputs.find((o: any) => o.isWindowsDefault).id).toBe(FIXTURE.speakers);
  });

  test("selecting the current device again is fine", async () => {
    const d = (await ctx.api.get("/api/v1/devices")).json;
    if (d.selectedOutputId) expect((await ctx.api.put("/api/v1/devices/output", { id: d.selectedOutputId })).status).toBe(200);
  });

  test("[fixture] unknown, virtual-cable and wrong-direction ids are 404; a missing id is 400", async () => {
    expectProblem(await ctx.api.put("/api/v1/devices/output", { id: "{nope}" }), 404, "not_found");
    expectProblem(await ctx.api.put("/api/v1/devices/output", { id: FIXTURE.vacRender(1) }), 404, "not_found");
    expectProblem(await ctx.api.put("/api/v1/devices/input", { id: FIXTURE.vacCapture(5) }), 404, "not_found");
    expectProblem(await ctx.api.put("/api/v1/devices/input", { id: FIXTURE.headphones }), 404, "not_found");
    expectValidation(await ctx.api.put("/api/v1/devices/input", {}), "id");
    expectProblem(await ctx.api.put("/api/v1/devices/input", { id: 5 }), 400, "bad_request");
  });

  test("refresh returns the device list", async () => {
    const r = await ctx.api.post("/api/v1/devices/refresh");
    expect(r.status).toBe(200);
    expect(r.json).toEqual((await ctx.api.get("/api/v1/devices")).json);
  });
});

describe("sessions", () => {
  test("[fixture] list and get; an app playing on a cable reports that channel in playingOn", async () => {
    const list = (await ctx.api.get("/api/v1/sessions")).json;
    expect(list.map((s: any) => s.pid).sort()).toEqual([FIXTURE.gamePid, FIXTURE.browserPid]);
    const b = (await ctx.api.get(`/api/v1/sessions/${FIXTURE.browserPid}`)).json;
    expect(b.route).toBe("default");
    expect(b.channel).toBeNull();
    expect(b.pinnedDevice).toBeNull();
    expect(b.playingOn).toEqual([{ name: "Media", channel: "media" }]);
    const g = (await ctx.api.get(`/api/v1/sessions/${FIXTURE.gamePid}`)).json;
    expect(g.active).toBe(true);
    expect(g.playingOn).toEqual([{ name: FIXTURE.speakersName, channel: null }]);
  });

  test("an unknown pid is 404; a malformed pid is 400 bad_request", async () => {
    expectProblem(await ctx.api.get("/api/v1/sessions/999999"), 404, "not_found");
    expectProblem(await ctx.api.get("/api/v1/sessions/abc"), 400, "bad_request");
    expectProblem(await ctx.api.get("/api/v1/sessions/-1"), 400, "bad_request");
  });
});

describe("routing (simulated)", () => {
  const url = `/api/v1/sessions/${FIXTURE.gamePid}/route`;

  test("route, report in sessions and state, then reset one app", async () => {
    const routed = (await ctx.api.put(url, { channel: "chat" })).json;
    expect(routed).toMatchObject({ pid: FIXTURE.gamePid, route: "channel", channel: "chat", pinnedDevice: null });
    const listed = (await ctx.api.get("/api/v1/sessions")).json.find((s: any) => s.pid === FIXTURE.gamePid);
    expect(listed.channel).toBe("chat");
    expect((await ctx.api.get("/api/v1/state")).json.sessions.find((s: any) => s.pid === FIXTURE.gamePid).route).toBe("channel");
    const reset = (await ctx.api.del(url)).json;
    expect(reset.route).toBe("default");
    expect(reset.channel).toBeNull();
  });

  test("re-routing replaces the channel", async () => {
    await ctx.api.put(url, { channel: "game" });
    expect((await ctx.api.put(url, { channel: "aux" })).json.channel).toBe("aux");
  });

  test("simulated routes are not saved in the settings document", async () => {
    await ctx.api.put(url, { channel: "media" });
    const doc = (await ctx.api.get("/api/v1/settings")).json.document;
    expect(JSON.stringify(doc)).not.toContain("fixturegame"); // the fixture app's process name
  });

  test("reset-routes clears every route and returns the sessions", async () => {
    await ctx.api.put(url, { channel: "chat" });
    await ctx.api.put(`/api/v1/sessions/${FIXTURE.browserPid}/route`, { channel: "game" });
    const r = await ctx.api.post("/api/v1/sessions/reset-routes");
    expect(r.status).toBe(200);
    expect(r.json.length).toBeGreaterThan(0);
    for (const s of r.json) expect(s.route).toBe("default");
  });

  test("validation: mic and a missing channel are 400 validation_failed; unknown ids and wrong types are 400 bad_request", async () => {
    expectValidation(await ctx.api.put(url, { channel: "mic" }), "channel");
    expectValidation(await ctx.api.put(url, {}), "channel");
    expectProblem(await ctx.api.put(url, { channel: "stream" }), 400, "bad_request");
    expectProblem(await ctx.api.put(url, { channel: 0 }), 400, "bad_request");
    expectProblem(await ctx.api.put(url, { channel: "game", extra: 1 }), 400, "bad_request");
    expect((await ctx.api.get(`/api/v1/sessions/${FIXTURE.gamePid}`)).json.route).toBe("default");
  });

  test("an unknown pid is 404 for PUT and DELETE", async () => {
    expectProblem(await ctx.api.put("/api/v1/sessions/999999/route", { channel: "game" }), 404, "not_found");
    expectProblem(await ctx.api.del("/api/v1/sessions/999999/route"), 404, "not_found");
  });

  test("a malformed pid in a route call is 400 bad_request", async () => {
    expectProblem(await ctx.api.put("/api/v1/sessions/abc/route", { channel: "game" }), 400, "bad_request");
  });
});
