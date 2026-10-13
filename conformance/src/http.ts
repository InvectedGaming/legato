// Raw HTTP client (node:http, so the suite controls every header, including Host and Origin). Every response is checked
// against api/openapi.json; a mismatch fails the test that made the request.

import { appendFileSync } from "node:fs";
import { request as httpRequest } from "node:http";
import { join } from "node:path";
import { checkResponse, findOperation } from "./spec.js";
import type { Instance } from "./launch.js";

export interface Res<T = any> {
  status: number;
  headers: Record<string, string | string[] | undefined>;
  contentType: string | undefined;
  text: string;
  /** Parsed JSON body (undefined when the body is empty or not JSON). */
  json: T;
  /** The X-State-Version header as a number (NaN when absent). */
  stateVersion: number;
}

export interface ReqOptions {
  /** JSON value (serialized) or a raw string. */
  body?: unknown;
  /** Raw body string, sent as-is. */
  raw?: string;
  contentType?: string | null;
  headers?: Record<string, string>;
  /** Token to send as Bearer; null = none; undefined = the instance token. */
  token?: string | null;
  /** Skip the spec check (for deliberately odd requests whose response is checked by hand). */
  noSpecCheck?: boolean;
}

export class SpecViolation extends Error {}

const covered = new Set<string>();
/** Records the operation for the coverage check (src/global-setup.ts). */
function recordCoverage(method: string, path: string) {
  const op = findOperation(method, path);
  const dir = process.env.AM_COVERAGE_DIR;
  if (!op || !dir || covered.has(op.operationId)) return;
  covered.add(op.operationId);
  appendFileSync(join(dir, `ops-${process.pid}.txt`), op.operationId + "\n");
}

/**
 * Records that the implementation lacks a capability: its `x-capability` operations are then not required by the coverage
 * check (src/global-setup.ts). Called by the gated test files (tests/chains.test.ts).
 */
export function recordGated(capability: string) {
  const dir = process.env.AM_COVERAGE_DIR;
  if (dir) appendFileSync(join(dir, `ops-${process.pid}.txt`), `gated:${capability}\n`);
}

export class Api {
  constructor(readonly inst: Instance) {}

  async req<T = any>(method: string, path: string, o: ReqOptions = {}): Promise<Res<T>> {
    const url = new URL(path, this.inst.baseUrl);
    const headers: Record<string, string> = { Host: `127.0.0.1:${this.inst.port}`, ...(o.headers ?? {}) };
    const token = o.token === undefined ? this.inst.token : o.token;
    if (token !== null && !Object.keys(headers).some((h) => h.toLowerCase() === "authorization")) headers.Authorization = `Bearer ${token}`;
    let payload: string | undefined;
    if (o.raw !== undefined) payload = o.raw;
    else if (o.body !== undefined) payload = typeof o.body === "string" ? o.body : JSON.stringify(o.body);
    if (payload !== undefined) {
      if (o.contentType !== null) headers["Content-Type"] = o.contentType ?? "application/json";
      headers["Content-Length"] = String(Buffer.byteLength(payload));
    }
    const res = await new Promise<{ status: number; headers: Res["headers"]; text: string }>((resolve, reject) => {
      const r = httpRequest(
        { host: "127.0.0.1", port: this.inst.port, method, path: url.pathname + url.search, headers, timeout: 15000 },
        (resp) => {
          const chunks: Buffer[] = [];
          resp.on("data", (c: Buffer) => chunks.push(c));
          resp.on("end", () => resolve({ status: resp.statusCode ?? 0, headers: resp.headers, text: Buffer.concat(chunks).toString("utf8") }));
          resp.on("error", reject);
        },
      );
      r.on("timeout", () => r.destroy(new Error(`${method} ${path} timed out`)));
      r.on("error", reject);
      if (payload !== undefined) r.write(payload);
      r.end();
    });
    recordCoverage(method, url.pathname);
    const contentType = res.headers["content-type"] as string | undefined;
    let json: any;
    if (res.text.length > 0 && /json/i.test(contentType ?? "")) {
      try {
        json = JSON.parse(res.text);
      } catch {
        throw new SpecViolation(`${method} ${path}: ${res.status} body is not valid JSON: ${res.text.slice(0, 300)}`);
      }
    }
    if (!o.noSpecCheck && url.pathname.startsWith("/api/v1/") && !url.pathname.endsWith(".json")) {
      const errors = checkResponse(method, url.pathname, res.status, contentType, json);
      if (errors.length) throw new SpecViolation(`${method} ${path} -> ${res.status}:\n  ${errors.join("\n  ")}\n  body: ${res.text.slice(0, 600)}`);
    }
    const sv = res.headers["x-state-version"];
    return { ...res, contentType, json, stateVersion: sv === undefined ? NaN : Number(sv) };
  }

  get<T = any>(path: string, o?: ReqOptions) {
    return this.req<T>("GET", path, o);
  }
  patch<T = any>(path: string, body: unknown, o?: ReqOptions) {
    return this.req<T>("PATCH", path, { ...o, body });
  }
  put<T = any>(path: string, body: unknown, o?: ReqOptions) {
    return this.req<T>("PUT", path, { ...o, body });
  }
  post<T = any>(path: string, body?: unknown, o?: ReqOptions) {
    return this.req<T>("POST", path, { ...o, body });
  }
  del<T = any>(path: string, o?: ReqOptions) {
    return this.req<T>("DELETE", path, o);
  }

  /** GET that must answer 200; returns the parsed body. */
  async ok<T = any>(method: string, path: string, body?: unknown): Promise<T> {
    const r = await this.req<T>(method, path, body === undefined ? {} : { body });
    if (r.status !== 200) throw new Error(`${method} ${path}: expected 200, got ${r.status}: ${r.text.slice(0, 500)}`);
    return r.json;
  }
}
