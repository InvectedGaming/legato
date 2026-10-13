// Launches an implementation under test as a subprocess, on a free port, with the harness flags (conformance/README.md):
//   --port N --no-audio --fake-routing --no-browser --settings <fresh temp file> --token <random>
//   --fixture-devices --no-rename-helper --sonar-db <fixture database>
// and waits for GET /api/v1/health. The command comes from AM_IMPL_CMD (a JSON array: executable plus leading arguments),
// set by scripts/conformance.ps1. Only the process we started is ever stopped.

import { spawn, type ChildProcess } from "node:child_process";
import { mkdtempSync, rmSync } from "node:fs";
import { createServer } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { randomBytes } from "node:crypto";
import { buildSonarFixture } from "./sonar-fixture.js";

export interface Instance {
  baseUrl: string;
  port: number;
  token: string;
  /** The --settings file (null for an external instance, where the suite does not know it). */
  settingsPath: string | null;
  /** The --sonar-db fixture (null for an external instance). */
  sonarDbPath: string | null;
  /** Output of the process so far (stdout and stderr), for diagnostics. */
  output(): string;
  /** Resolves with the exit code when the process ends (never for an external instance). */
  exited: Promise<number | null>;
  stop(): Promise<void>;
  external: boolean;
}

export interface LaunchOptions {
  /** Replace the default harness flags entirely (the port is still chosen, unless given here). */
  args?: (ctx: { port: number; dir: string; token: string; sonarDb: string }) => string[];
  /** Extra arguments after the default harness flags. */
  extraArgs?: string[];
  port?: number;
  /** Wait for /health (default true). */
  waitForHealth?: boolean;
  timeoutMs?: number;
}

export function implCommand(): string[] | null {
  const raw = process.env.AM_IMPL_CMD;
  if (!raw) return null;
  const cmd = JSON.parse(raw) as unknown;
  if (!Array.isArray(cmd) || cmd.length === 0 || !cmd.every((s) => typeof s === "string"))
    throw new Error("AM_IMPL_CMD must be a JSON array of strings: [executable, ...leading args]");
  return cmd as string[];
}

/** True when the suite can start its own instances (AM_IMPL_CMD is set). */
export const canLaunch = implCommand() !== null;

export async function freePort(): Promise<number> {
  return new Promise((resolvePort, reject) => {
    const srv = createServer();
    srv.unref();
    srv.on("error", reject);
    srv.listen(0, "127.0.0.1", () => {
      const addr = srv.address();
      const port = typeof addr === "object" && addr ? addr.port : 0;
      srv.close(() => resolvePort(port));
    });
  });
}

/** A token in the documented override alphabet (16-200 chars of A-Z a-z 0-9 - _). */
export function randomToken(): string {
  return "conf-" + randomBytes(24).toString("base64url");
}

export function defaultArgs(port: number, dir: string, token: string, sonarDb: string): string[] {
  return [
    "--port", String(port),
    "--no-audio", "--fake-routing", "--no-browser",
    "--settings", join(dir, "settings.json"),
    "--token", token,
    "--fixture-devices", "--no-rename-helper",
    "--sonar-db", sonarDb,
  ];
}

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

export async function waitForHealth(baseUrl: string, timeoutMs: number, exited?: Promise<number | null>): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  let done: number | null | undefined;
  void exited?.then((c) => (done = c));
  let last = "";
  while (Date.now() < deadline) {
    if (done !== undefined) throw new Error(`process exited with code ${done} before /api/v1/health answered`);
    try {
      const r = await fetch(baseUrl + "/api/v1/health", { signal: AbortSignal.timeout(2000) });
      if (r.status === 200) return;
      last = `HTTP ${r.status}`;
    } catch (e) {
      last = String(e);
    }
    await sleep(100);
  }
  throw new Error(`/api/v1/health did not answer within ${timeoutMs} ms (${last})`);
}

export async function launch(options: LaunchOptions = {}): Promise<Instance> {
  const cmd = implCommand();
  if (!cmd) throw new Error("No implementation to launch: set AM_IMPL_CMD (scripts/conformance.ps1 does this).");
  const dir = mkdtempSync(join(tmpdir(), "am-conformance-"));
  const port = options.port ?? (await freePort());
  const token = randomToken();
  const sonarDb = await buildSonarFixture(join(dir, "sonar"));
  const args = options.args ? options.args({ port, dir, token, sonarDb }) : [...defaultArgs(port, dir, token, sonarDb), ...(options.extraArgs ?? [])];
  let out = "";
  const child: ChildProcess = spawn(cmd[0], [...cmd.slice(1), ...args], {
    stdio: ["ignore", "pipe", "pipe"],
    windowsHide: true,
    env: { ...process.env, ASPNETCORE_ENVIRONMENT: process.env.ASPNETCORE_ENVIRONMENT ?? "Production" },
  });
  child.stdout?.on("data", (d) => (out += String(d)));
  child.stderr?.on("data", (d) => (out += String(d)));
  const exited = new Promise<number | null>((r) => {
    child.on("exit", (code) => r(code));
    child.on("error", (e) => {
      out += String(e);
      r(-1);
    });
  });
  const baseUrl = `http://127.0.0.1:${port}`;
  const inst: Instance = {
    baseUrl, port, token, settingsPath: join(dir, "settings.json"), sonarDbPath: sonarDb, external: false, exited,
    output: () => out,
    async stop() {
      if (child.exitCode === null && child.signalCode === null) {
        child.kill();
        await Promise.race([exited, sleep(5000)]);
      }
      for (let i = 0; i < 10; i++) {
        try {
          rmSync(dir, { recursive: true, force: true });
          break;
        } catch {
          await sleep(200); // the process may still hold the settings file for a moment
        }
      }
    },
  };
  if (options.waitForHealth !== false) {
    try {
      await waitForHealth(baseUrl, options.timeoutMs ?? 30000, exited);
    } catch (e) {
      await inst.stop();
      throw new Error(`${(e as Error).message}\n--- output ---\n${out}`);
    }
  }
  return inst;
}

/** An instance someone else started (AM_BASE_URL + AM_TOKEN), with the harness flags. Never stopped by the suite. */
export function externalInstance(): Instance | null {
  const baseUrl = process.env.AM_BASE_URL;
  const token = process.env.AM_TOKEN;
  if (!baseUrl || !token) return null;
  const url = new URL(baseUrl);
  return {
    baseUrl: baseUrl.replace(/\/$/, ""), port: Number(url.port), token, settingsPath: null, sonarDbPath: null, external: true,
    output: () => "", exited: new Promise(() => {}), stop: async () => {},
  };
}
