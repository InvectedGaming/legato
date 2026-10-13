// docs/API.md "Authentication": per-launch token, Bearer header for REST, subprotocol pair for the WebSocket,
// /version and /health exempt (reads only), 401 problem+json with WWW-Authenticate: Bearer.

import { describe, expect, test } from "vitest";
import { expectProblem, useInstance } from "../src/context.js";
import { connect } from "../src/ws.js";

const ctx = useInstance();

describe("REST", () => {
  const protectedRoutes: [string, string][] = [
    ["GET", "/api/v1/state"],
    ["GET", "/api/v1/channels"],
    ["GET", "/api/v1/channels/game"],
    ["GET", "/api/v1/sessions"],
    ["GET", "/api/v1/settings"],
    ["GET", "/api/v1/openapi.json"],
    ["GET", "/api/v1/events.schema.json"],
    ["GET", "/api/v1/events"],
    ["PATCH", "/api/v1/channels/game"],
    ["PUT", "/api/v1/chatmix"],
    ["POST", "/api/v1/sessions/reset-routes"],
    ["DELETE", "/api/v1/sessions/1111/route"],
    ["GET", "/api/v1/channels/mic/processing"],
    ["PATCH", "/api/v1/channels/mic/processing"],
    ["GET", "/api/v1/eq"],
    ["POST", "/api/v1/presets/import/sonar"],
    ["GET", "/api/v1/device-names"],
    ["GET", "/api/v1/does-not-exist"],
    ["DELETE", "/api/v1/state"],
  ];
  test.each(protectedRoutes)("%s %s without a token is 401 unauthorized with WWW-Authenticate: Bearer", async (method, path) => {
    const r = await ctx.api.req(method, path, { token: null, body: method === "PATCH" || method === "PUT" ? {} : undefined });
    expectProblem(r, 401, "unauthorized");
    expect(String(r.headers["www-authenticate"])).toMatch(/^Bearer\b/i);
  });

  test("a request without the token changes nothing", async () => {
    const before = (await ctx.api.get("/api/v1/channels/game")).text;
    expectProblem(await ctx.api.patch("/api/v1/channels/game", { monitoring: { volume: 1 } }, { token: null }), 401, "unauthorized");
    expect((await ctx.api.get("/api/v1/channels/game")).text).toBe(before);
  });

  test.each([
    ["Bearer wrong-token-wrong-token-wrong-token-123"],
    ["Bearer "],
    ["Bearer <token>x"],
    ["Bearer <TOKEN>"],
    ["Basic <token>"],
    ["<token>"],
  ])("Authorization '%s' is 401", async (template) => {
    const token = ctx.inst.token;
    const value = template.replace("<token>", token).replace("<TOKEN>", token.toUpperCase() === token ? token.toLowerCase() : token.toUpperCase());
    const r = await ctx.api.get("/api/v1/state", { headers: { Authorization: value } });
    expectProblem(r, 401, "unauthorized");
  });

  test("a token in the query string is not accepted", async () => {
    expectProblem(await ctx.api.get(`/api/v1/state?token=${ctx.inst.token}`, { token: null }), 401, "unauthorized");
    expectProblem(await ctx.api.get(`/api/v1/state?access_token=${ctx.inst.token}`, { token: null }), 401, "unauthorized");
  });

  test("the right token succeeds, and the scheme name is case-insensitive", async () => {
    expect((await ctx.api.get("/api/v1/state")).status).toBe(200);
    expect((await ctx.api.patch("/api/v1/channels/game", { monitoring: { volume: 70 } })).status).toBe(200);
    for (const scheme of ["bearer", "BEARER", "Bearer"])
      expect((await ctx.api.get("/api/v1/state", { headers: { Authorization: `${scheme} ${ctx.inst.token}` } })).status).toBe(200);
  });

  test("GET /version and GET /health need no token; the exemption is for those reads only", async () => {
    expect((await ctx.api.get("/api/v1/version", { token: null })).status).toBe(200);
    const h = await ctx.api.get("/api/v1/health", { token: null });
    expect(h.status).toBe(200);
    expect(["ok", "degraded", "down"]).toContain(h.json.status);
    expectProblem(await ctx.api.post("/api/v1/health", undefined, { token: null }), 401, "unauthorized");
    expectProblem(await ctx.api.get("/api/v1/health/extra", { token: null }), 401, "unauthorized");
    expectProblem(await ctx.api.get("/api/v1/version/x", { token: null }), 401, "unauthorized");
  });

  test("an exempt endpoint also works with a token", async () => {
    expect((await ctx.api.get("/api/v1/version")).status).toBe(200);
    expect((await ctx.api.get("/api/v1/health")).status).toBe(200);
  });

  test("Host and Origin checks run before the token check (403, not 401)", async () => {
    const withToken = await ctx.api.get("/api/v1/state", { headers: { Origin: "http://evil.example" } });
    expectProblem(withToken, 403, "forbidden");
    const withoutToken = await ctx.api.get("/api/v1/state", { token: null, headers: { Origin: "http://evil.example" } });
    expectProblem(withoutToken, 403, "forbidden");
  });

  test("the OpenAPI document declares the bearer scheme and exempts only GET /version and GET /health", async () => {
    const doc = (await ctx.api.get("/api/v1/openapi.json")).json;
    const scheme = doc.components.securitySchemes.bearerAuth;
    expect(scheme.type).toBe("http");
    expect(scheme.scheme).toBe("bearer");
    for (const [path, item] of Object.entries<any>(doc.paths))
      for (const [method, op] of Object.entries<any>(item)) {
        const exempt = method === "get" && (path === "/api/v1/version" || path === "/api/v1/health");
        if (exempt) {
          expect(op.security, `${method} ${path}`).toBeUndefined();
          expect(op.responses["401"], `${method} ${path}`).toBeUndefined();
        } else {
          expect(op.security, `${method} ${path}`).toBeDefined();
          expect(op.responses["401"]?.content?.["application/problem+json"], `${method} ${path}`).toBeDefined();
        }
      }
  });
});

describe("WebSocket", () => {
  const refused = async (p: Promise<unknown>, status: number) => {
    const e = await p.then(
      () => null,
      (err) => err,
    );
    expect(e, "the handshake must be refused").not.toBeNull();
    expect((e as { status: number }).status).toBe(status);
  };

  test("no token: the handshake is refused with HTTP 401", async () => {
    await refused(connect(ctx.inst, { auth: "none", query: "?meters=false" }), 401);
  });

  test.each([["wrong-token-wrong-token-wrong-token-123"], ["x"]])("wrong subprotocol token '%s' is refused with 401", async (token) => {
    await refused(connect(ctx.inst, { protocols: ["audiomixer.bearer", token], query: "?meters=false" }), 401);
  });

  test("the marker protocol alone is refused with 401", async () => {
    await refused(connect(ctx.inst, { protocols: ["audiomixer.bearer"], query: "?meters=false" }), 401);
  });

  test("the token without the marker protocol is refused with 401", async () => {
    await refused(connect(ctx.inst, { protocols: [ctx.inst.token], query: "?meters=false" }), 401);
  });

  test("a token in the query string is refused with 401", async () => {
    await refused(connect(ctx.inst, { auth: "none", query: `?meters=false&token=${ctx.inst.token}` }), 401);
  });

  test("the subprotocol pair connects; the server selects audiomixer.bearer and never echoes the token", async () => {
    const s = await connect(ctx.inst, { query: "?meters=false" });
    try {
      expect(s.protocol).toBe("audiomixer.bearer");
      const first = await s.next();
      expect(first.type).toBe("snapshot");
    } finally {
      await s.close();
    }
  });

  test("non-browser clients may send Authorization: Bearer on the upgrade instead", async () => {
    const s = await connect(ctx.inst, { auth: "header", query: "?meters=false" });
    try {
      expect((await s.next()).type).toBe("snapshot");
    } finally {
      await s.close();
    }
  });
});
