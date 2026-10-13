// Process-level behaviour, documented in README.md and docs/API.md: one instance per port, --token validation, and a
// health of "down" (still HTTP 200) when no output stream runs. These start their own instances; they are skipped
// against an external instance. Tagged [impl] where only exit codes (not HTTP) are observable.

import { writeFileSync } from "node:fs";
import { createServer, type Server } from "node:net";
import { join } from "node:path";
import { expect, test } from "vitest";
import { describeLaunch, sleep } from "../src/context.js";
import { Api } from "../src/http.js";
import { defaultArgs, freePort, launch, randomToken } from "../src/launch.js";

const withTimeout = <T>(p: Promise<T>, ms: number, what: string) =>
  Promise.race([p, sleep(ms).then(() => Promise.reject(new Error(`${what} did not happen within ${ms} ms`)))]);

describeLaunch("startup", () => {
  test("[impl] a port held by another program: the launch exits non-zero and does not take over", async () => {
    const port = await freePort();
    const squatter: Server = createServer((sock) => sock.end("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello"));
    await new Promise<void>((r) => squatter.listen(port, "127.0.0.1", () => r()));
    try {
      const inst = await launch({ port, waitForHealth: false });
      try {
        const code = await withTimeout(inst.exited, 20000, "exit on a busy port");
        expect(code).toBe(1); // docs/BEHAVIOUR.md "Process exit codes"
        expect(inst.output()).toContain(`audiomixer cannot start: port ${port} is in use by another program.`);
      } finally {
        await inst.stop();
      }
    } finally {
      squatter.close();
    }
  });

  test("[impl] a second launch on the port of a running instance exits 0 and leaves the first one serving", async () => {
    const first = await launch();
    try {
      const api = new Api(first);
      await api.patch("/api/v1/channels/game", { monitoring: { volume: 77 } });
      const second = await launch({ port: first.port, waitForHealth: false });
      try {
        expect(await withTimeout(second.exited, 20000, "second instance exit")).toBe(0);
        // --no-browser: no " - opening it" suffix.
        expect(second.output().trim()).toBe(`audiomixer is already running at http://127.0.0.1:${first.port}/`);
      } finally {
        await second.stop();
      }
      expect((await api.get("/api/v1/channels/game")).json.monitoring.volume).toBe(77);
      expect((await api.get("/api/v1/health")).status).toBe(200);
    } finally {
      await first.stop();
    }
  });

  test.each([["short"], ["has spaces in it 1234567890"], ["has+plus/and=equals1234567890"], ["x".repeat(201)]])(
    "[impl] a malformed --token '%s' stops the app at start-up",
    async (bad) => {
      const inst = await launch({
        waitForHealth: false,
        args: ({ port, dir, sonarDb }) => defaultArgs(port, dir, bad, sonarDb),
      });
      try {
        const code = await withTimeout(inst.exited, 20000, "exit on a malformed token");
        expect(code).toBe(2);
        expect(inst.output()).toContain("audiomixer cannot start: ");
        expect(inst.output()).not.toContain(bad); // the rejected token is never echoed
      } finally {
        await inst.stop();
      }
    },
  );

  test.each([["0"], ["65536"], ["http"]])("[impl] --port %s stops the app at start-up with exit code 2", async (bad) => {
    const inst = await launch({
      waitForHealth: false,
      args: ({ port, dir, token, sonarDb }) => defaultArgs(port, dir, token, sonarDb).map((a) => (a === String(port) ? bad : a)),
    });
    try {
      expect(await withTimeout(inst.exited, 20000, "exit on a bad port")).toBe(2);
      expect(inst.output()).toContain("audiomixer cannot start: ");
    } finally {
      await inst.stop();
    }
  });

  test("[impl] a malformed --token is rejected before the port check: exit 2 even when an instance already runs there", async () => {
    const first = await launch();
    try {
      const second = await launch({
        port: first.port,
        waitForHealth: false,
        args: ({ dir, sonarDb }) => defaultArgs(first.port, dir, "bad token!", sonarDb),
      });
      try {
        expect(await withTimeout(second.exited, 20000, "exit on a malformed token")).toBe(2);
      } finally {
        await second.stop();
      }
    } finally {
      await first.stop();
    }
  });

  test("--token accepts 16 and 200 characters of A-Z a-z 0-9 - _", async () => {
    for (const token of ["abcDEF012-_ghijk", "a".repeat(200)]) {
      const inst = await launch({ args: ({ port, dir, sonarDb }) => defaultArgs(port, dir, token, sonarDb) });
      try {
        const api = new Api({ ...inst, token });
        expect((await api.get("/api/v1/state")).status).toBe(200);
        expect((await api.get("/api/v1/state", { token: randomToken() })).status).toBe(401);
      } finally {
        await inst.stop();
      }
    }
  });

  test("--no-audio / --fake-routing imply --no-rename-helper: deviceRename is false even without it", async () => {
    // A dev instance must never reach a real, installed rename helper (it could rename real Windows devices).
    const inst = await launch({
      args: ({ port, dir, token, sonarDb }) =>
        defaultArgs(port, dir, token, sonarDb).filter((a) => a !== "--fixture-devices" && a !== "--no-rename-helper"),
    });
    try {
      const v = (await new Api(inst).get("/api/v1/version")).json;
      expect(v.capabilities.deviceRename).toBe(false);
      expect(typeof v.deviceRenameError).toBe("string");
      expect(v.deviceRenameError.length).toBeGreaterThan(0);
    } finally {
      await inst.stop();
    }
  });

  test("health is 200 with status down when no output stream runs (--no-audio without the device fixture)", async () => {
    const inst = await launch({
      args: ({ port, dir, token, sonarDb }) => defaultArgs(port, dir, token, sonarDb).filter((a) => a !== "--fixture-devices"),
    });
    try {
      const api = new Api(inst);
      const r = await api.get("/api/v1/health", { token: null });
      expect(r.status).toBe(200);
      expect(r.json.status).toBe("down");
      expect(r.json.streamsRunning).toBe(0);
      expect((await api.get("/api/v1/engine")).json.status).toBe("down");
      expect((await api.get("/api/v1/version")).json.routingSimulated).toBe(true);
      expect((await api.get("/api/v1/version")).json.capabilities.deviceRename).toBe(false); // --no-rename-helper
    } finally {
      await inst.stop();
    }
  });

  test("Sonar import: no database is 404 not_found; an unreadable one is 409 conflict", async () => {
    const missing = await launch({
      args: ({ port, dir, token, sonarDb }) =>
        defaultArgs(port, dir, token, sonarDb).map((a) => (a === sonarDb ? join(dir, "no-such-folder", "database.db") : a)),
    });
    try {
      const r = await new Api(missing).post("/api/v1/presets/import/sonar");
      expect([r.status, r.json.code]).toEqual([404, "not_found"]);
    } finally {
      await missing.stop();
    }
    const corrupt = await launch({
      args: ({ port, dir, token, sonarDb }) => {
        const bad = join(dir, "corrupt.db");
        writeFileSync(bad, "this is not a SQLite database, just text that is long enough to have a header".repeat(20));
        return defaultArgs(port, dir, token, sonarDb).map((a) => (a === sonarDb ? bad : a));
      },
    });
    try {
      const r = await new Api(corrupt).post("/api/v1/presets/import/sonar");
      expect([r.status, r.json.code]).toEqual([409, "conflict"]);
      expect((await new Api(corrupt).get("/api/v1/presets")).json.every((p: any) => p.builtIn)).toBe(true);
    } finally {
      await corrupt.stop();
    }
  });

  test("each launch gets its own token: the previous token stops working after a restart", async () => {
    const a = await launch();
    const tokenA = a.token;
    const port = a.port;
    await a.stop();
    const b = await launch({ port });
    try {
      const api = new Api(b);
      expect((await api.get("/api/v1/state", { token: tokenA })).status).toBe(401);
      expect((await api.get("/api/v1/state")).status).toBe(200);
    } finally {
      await b.stop();
    }
  });
});
