// docs/API.md "Security" and "How the app's own UI gets the token": Host must be 127.0.0.1:<port> or localhost:<port>,
// a browser Origin must be the server's own origin (403 forbidden otherwise, on every route and the WebSocket), no CORS,
// and the served page carries the token only for same-origin loads.

import { describe, expect, test } from "vitest";
import { expectProblem, useInstance } from "../src/context.js";
import { connect } from "../src/ws.js";

const ctx = useInstance();

describe("same-origin and DNS-rebinding protection", () => {
  test("a cross-origin mutation is 403 forbidden and changes nothing (CSRF)", async () => {
    const before = (await ctx.api.get("/api/v1/channels/game")).json;
    for (const origin of ["http://evil.example", "null", `http://127.0.0.1:${ctx.inst.port + 1}`, `https://127.0.0.1:${ctx.inst.port}`]) {
      const r = await ctx.api.patch("/api/v1/channels/game", { monitoring: { volume: 1 } }, { headers: { Origin: origin } });
      expectProblem(r, 403, "forbidden");
    }
    expect((await ctx.api.get("/api/v1/channels/game")).json).toEqual(before);
  });

  test("a foreign Host header (DNS rebinding) is 403 forbidden", async () => {
    for (const host of [`attacker.example:${ctx.inst.port}`, "127.0.0.1", `127.0.0.1:${ctx.inst.port + 1}`, `[::1]:${ctx.inst.port}`]) {
      const r = await ctx.api.get("/api/v1/state", { headers: { Host: host } });
      expectProblem(r, 403, "forbidden");
    }
    expectProblem(await ctx.api.get("/api/v1/health", { token: null, headers: { Host: "attacker.example" } }), 403, "forbidden");
  });

  test("the server's own origins are allowed, as Host and as Origin", async () => {
    for (const host of [`127.0.0.1:${ctx.inst.port}`, `localhost:${ctx.inst.port}`]) {
      expect((await ctx.api.get("/api/v1/state", { headers: { Host: host } })).status).toBe(200);
      expect((await ctx.api.get("/api/v1/state", { headers: { Host: host, Origin: `http://${host}` } })).status).toBe(200);
    }
    const r = await ctx.api.patch("/api/v1/channels/game", { monitoring: { volume: 90 } }, { headers: { Origin: `http://127.0.0.1:${ctx.inst.port}` } });
    expect(r.status).toBe(200);
    expect(r.json.monitoring.volume).toBe(90);
  });

  test("no CORS: no Access-Control-Allow-Origin header, and a preflight is not granted", async () => {
    const r = await ctx.api.get("/api/v1/state", { headers: { Origin: `http://127.0.0.1:${ctx.inst.port}` } });
    expect(r.headers["access-control-allow-origin"]).toBeUndefined();
    const pre = await ctx.api.req("OPTIONS", "/api/v1/channels/game", {
      token: null, noSpecCheck: true,
      headers: { Origin: "http://evil.example", "Access-Control-Request-Method": "PATCH" },
    });
    expect(pre.status).toBeGreaterThanOrEqual(400);
    expect(pre.headers["access-control-allow-origin"]).toBeUndefined();
  });

  test("a cross-origin WebSocket handshake is refused with 403", async () => {
    const e = await connect(ctx.inst, { origin: "http://evil.example", query: "?meters=false" }).then(
      (s) => {
        void s.close();
        return null;
      },
      (err) => err,
    );
    expect(e).not.toBeNull();
    expect(e.status).toBe(403);
  });

  test("a same-origin WebSocket handshake is accepted", async () => {
    const s = await connect(ctx.inst, { origin: `http://127.0.0.1:${ctx.inst.port}`, query: "?meters=false" });
    expect((await s.next()).type).toBe("snapshot");
    await s.close();
  });
});

describe("the served page", () => {
  const metaFor = (token: string) => `<meta name="audiomixer-token" content="${token}">`;

  test("/ and /index.html carry the token for same-origin loads, with no-store and framing denied", async () => {
    for (const url of ["/", "/index.html"]) {
      const r = await ctx.api.get(url, { token: null });
      expect(r.status).toBe(200);
      expect(r.contentType ?? "").toMatch(/^text\/html/);
      expect(r.text).toContain(metaFor(ctx.inst.token));
      expect(String(r.headers["cache-control"])).toContain("no-store");
      expect(String(r.headers["x-frame-options"]).toUpperCase()).toBe("DENY");
      expect(String(r.headers["content-security-policy"] ?? "")).toContain("frame-ancestors 'none'");
    }
  });

  test.each([["cross-site"], ["same-site"]])("Sec-Fetch-Site: %s gets the page with an empty token", async (site) => {
    const r = await ctx.api.get("/", { token: null, headers: { "Sec-Fetch-Site": site } });
    expect(r.status).toBe(200);
    expect(r.text).not.toContain(ctx.inst.token);
    expect(r.text).toContain(metaFor(""));
  });

  test("Sec-Fetch-Site: same-origin and none get the token", async () => {
    for (const site of ["same-origin", "none"]) {
      const r = await ctx.api.get("/", { token: null, headers: { "Sec-Fetch-Site": site } });
      expect(r.text).toContain(metaFor(ctx.inst.token));
    }
  });

  test("other static files (the UI's /assets/) never contain the token", async () => {
    const html = (await ctx.api.get("/", { token: null })).text;
    const assets = [...html.matchAll(/(?:src|href)="(\/assets\/[^"]+\.(?:js|css))"/g)].map((m) => m[1]);
    expect(assets.length).toBeGreaterThan(0);
    for (const a of assets) {
      const r = await ctx.api.get(a, { token: null });
      expect(r.status, a).toBe(200);
      expect(r.text).not.toContain(ctx.inst.token);
    }
  });

  test("the page is also subject to the Host check", async () => {
    const r = await ctx.api.get("/", { token: null, headers: { Host: `evil.example:${ctx.inst.port}` } });
    expect(r.status).toBe(403);
    expect(r.text).not.toContain(ctx.inst.token);
  });
});
