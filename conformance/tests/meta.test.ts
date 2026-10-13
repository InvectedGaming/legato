// /version, /health, /engine, the served spec files and the cross-cutting conventions of docs/API.md "Conventions" and "Errors".

import { readFileSync } from "node:fs";
import { describe, expect, test } from "vitest";
import { expectProblem, useInstance } from "../src/context.js";
import { eventsSchemaPath, openapiPath } from "../src/spec.js";

const ctx = useInstance();

describe("version", () => {
  test("lists api 1.x, capabilities and limits as documented", async () => {
    const v = (await ctx.api.get("/api/v1/version", { token: null })).json;
    expect(v.api).toMatch(/^1\.\d+\.\d+/);
    expect(typeof v.app).toBe("string");
    const c = v.capabilities;
    for (const on of ["channels", "chatMix", "appRouting", "meters", "eq", "presets", "micProcessing", "micEq"]) expect(c[on], on).toBe(true);
    expect(c.appIcons).toBe(false); // extension point, not built
    expect(c.deviceRename).toBe(false); // the harness never offers a rename helper (--no-rename-helper)
    const l = v.limits;
    expect(l.channelIds).toEqual(["game", "chat", "media", "aux", "mic"]);
    expect(l.routableChannelIds).toEqual(["game", "chat", "media", "aux"]);
    expect(l.mixIds).toEqual(["monitoring", "streaming"]);
    expect([l.volumeMin, l.volumeMax, l.nameMaxLength, l.chatMixMin, l.chatMixMax]).toEqual([0, 100, 40, -1, 1]);
    expect(l.meterRateHz).toBe(25);
    expect(l.meterFloorDb).toBe(-60);
  });

  test("routingSimulated is true under the harness (--fake-routing)", async () => {
    expect((await ctx.api.get("/api/v1/version")).json.routingSimulated).toBe(true);
  });

  test("deviceRenameError says why renaming is off, and matches device-names.helperError", async () => {
    const v = (await ctx.api.get("/api/v1/version")).json;
    expect(typeof v.deviceRenameError).toBe("string");
    expect(v.deviceRenameError.length).toBeGreaterThan(0);
    const names = (await ctx.api.get("/api/v1/device-names")).json;
    expect(names.helperAvailable).toBe(false);
    expect((await ctx.api.get("/api/v1/version")).json.deviceRenameError).toBe(names.helperError);
  });
});

describe("health and engine", () => {
  test("health is 200 with status, version, backend, problems, stream counts and uptime", async () => {
    const r = await ctx.api.get("/api/v1/health", { token: null });
    expect(r.status).toBe(200);
    const h = r.json;
    expect(["ok", "degraded", "down"]).toContain(h.status);
    expect(Number.isInteger(h.version)).toBe(true);
    expect(h.uptimeSeconds).toBeGreaterThanOrEqual(0);
    expect(Array.isArray(h.problems)).toBe(true);
  });

  test("[fixture] every fixture stream runs, so health is ok and agrees with /engine", async () => {
    const h = (await ctx.api.get("/api/v1/health")).json;
    const e = (await ctx.api.get("/api/v1/engine")).json;
    expect(h.status).toBe("ok");
    expect(e.status).toBe("ok");
    expect(h.streamsRunning).toBe(e.streams.filter((s: any) => s.state === "running").length);
    expect(h.streamsFailed).toBe(0);
    expect(h.backend).toBe(e.backend);
  });

  test("[fixture] engine streams: captures have no drift, render streams report driftPpm, fillMs and driftSettled", async () => {
    const e = (await ctx.api.get("/api/v1/engine")).json;
    const mon = e.streams.find((s: any) => s.target === "monitoring");
    expect(mon.direction).toBe("render");
    expect(typeof mon.driftPpm).toBe("number");
    expect(mon.fillMs).toBe(20);
    expect(mon.driftSettled).toBe(true);
    for (const s of e.streams.filter((x: any) => x.direction === "capture")) {
      expect(s.driftPpm).toBeNull();
      expect(s.fillMs).toBeNull();
      expect(s.driftSettled).toBeNull();
    }
  });

  test("[fixture] adaptive buffer target, device glitches and the recent-glitch log: null when not tracked", async () => {
    const e = (await ctx.api.get("/api/v1/engine")).json;
    const mon = e.streams.find((s: any) => s.target === "monitoring");
    // The fixture engine reports a 20 ms target and no glitches; an implementation without them reports null.
    expect([null, 20]).toContain(mon.targetMs);
    for (const s of e.streams) {
      if (s.direction === "capture") expect(s.targetMs).toBeNull();
      expect([null, 0]).toContain(s.deviceGlitches);
    }
    if (e.recentGlitches !== null) {
      expect(Array.isArray(e.recentGlitches)).toBe(true);
      expect(e.recentGlitches.length).toBeLessThanOrEqual(32);
    }
  });
});

/**
 * The committed documents are the .NET-generated contract merged with api/openapi.overlay.json (the Rust-only effect chains).
 * An implementation with capabilities.effectChains serves them exactly; one without serves the part it implements: every
 * value of its document is in the committed one (objects by key, arrays by item).
 */
function containedIn(a: unknown, b: unknown, path = "$"): string | null {
  if (Array.isArray(a)) {
    if (!Array.isArray(b)) return `${path}: not an array`;
    for (const [i, x] of a.entries()) if (!b.some((y) => containedIn(x, y) === null)) return `${path}[${i}] missing`;
    return null;
  }
  if (a && typeof a === "object") {
    if (!b || typeof b !== "object" || Array.isArray(b)) return `${path}: not an object`;
    for (const [k, v] of Object.entries(a)) {
      const e = containedIn(v, (b as Record<string, unknown>)[k], `${path}.${k}`);
      if (e) return e;
    }
    return null;
  }
  return a === b ? null : `${path}: ${JSON.stringify(a)} != ${JSON.stringify(b)}`;
}

async function checkServed(url: string, file: string) {
  const r = await ctx.api.get(url);
  expect(r.status).toBe(200);
  const committed = JSON.parse(readFileSync(file, "utf8"));
  if ((await ctx.api.ok("GET", "/api/v1/version")).capabilities.effectChains === true) expect(r.json).toEqual(committed);
  else expect(containedIn(r.json, committed)).toBeNull();
}

describe("spec files", () => {
  test("GET /openapi.json serves the committed api/openapi.json (or its non-chain part without effectChains)", async () => {
    await checkServed("/api/v1/openapi.json", openapiPath);
  });

  test("GET /events.schema.json serves the committed api/events.schema.json (or its non-chain part without effectChains)", async () => {
    await checkServed("/api/v1/events.schema.json", eventsSchemaPath);
  });
});

describe("conventions", () => {
  test("every successful /api/v1 response carries X-State-Version, equal to the state version after the request", async () => {
    const s = await ctx.api.get("/api/v1/state");
    expect(s.stateVersion).toBe(s.json.version);
    for (const path of ["/api/v1/version", "/api/v1/health", "/api/v1/channels", "/api/v1/eq"])
      expect(Number.isInteger((await ctx.api.get(path)).stateVersion), path).toBe(true);
    const p = await ctx.api.patch("/api/v1/channels/aux", { monitoring: { volume: 42 } });
    expect(p.stateVersion).toBe(s.json.version + 1);
  });

  test("a read does not change the version", async () => {
    const a = (await ctx.api.get("/api/v1/state")).json.version;
    await ctx.api.get("/api/v1/channels");
    await ctx.api.get("/api/v1/master");
    expect((await ctx.api.get("/api/v1/state")).json.version).toBe(a);
  });

  test("an unknown route is 404 not_found", async () => {
    expectProblem(await ctx.api.get("/api/v1/nope"), 404, "not_found");
    expectProblem(await ctx.api.post("/api/v1/nope/deeper", {}), 404, "not_found");
  });

  test("a wrong method on a known path is 405 method_not_allowed", async () => {
    expectProblem(await ctx.api.del("/api/v1/state"), 405, "method_not_allowed");
    expectProblem(await ctx.api.post("/api/v1/channels", {}), 405, "method_not_allowed");
    expectProblem(await ctx.api.put("/api/v1/master", {}), 405, "method_not_allowed");
  });

  test("a non-JSON body is 415 unsupported_media_type", async () => {
    const r = await ctx.api.req("PATCH", "/api/v1/channels/game", { raw: "volume=1", contentType: "application/x-www-form-urlencoded" });
    expectProblem(r, 415, "unsupported_media_type");
    const t = await ctx.api.req("PUT", "/api/v1/chatmix", { raw: '{"balance":0}', contentType: "text/plain" });
    expectProblem(t, 415, "unsupported_media_type");
  });

  test("application/json with a charset parameter is accepted", async () => {
    const r = await ctx.api.req("PUT", "/api/v1/chatmix", { raw: '{"balance":0}', contentType: "application/json; charset=utf-8" });
    expect(r.status).toBe(200);
  });

  test("GET /events without a WebSocket upgrade is 400 bad_request", async () => {
    expectProblem(await ctx.api.get("/api/v1/events"), 400, "bad_request");
  });

  test("malformed JSON is 400 bad_request", async () => {
    expectProblem(await ctx.api.req("PATCH", "/api/v1/master", { raw: '{"monitoring":' }), 400, "bad_request");
    expectProblem(await ctx.api.req("PATCH", "/api/v1/master", { raw: "[1,2]" }), 400, "bad_request");
  });
});
