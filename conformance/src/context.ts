// Per-file setup: one implementation instance per test file (launched with the harness flags, or the external one from
// AM_BASE_URL/AM_TOKEN), and a reset before every test so tests do not depend on each other.

import { afterAll, beforeAll, beforeEach, describe, expect } from "vitest";
import { Api } from "./http.js";
import { canLaunch, externalInstance, launch, type Instance } from "./launch.js";

export interface Ctx {
  inst: Instance;
  api: Api;
}

/** The settings document of a fresh instance, captured once after launch; restoring it is the reset. */
let pristine: unknown;
/** The device selection of the fresh instance (it may live outside the settings document). */
let pristineDevices: { selectedOutputId: string | null; selectedInputId: string | null };

/**
 * Starts (or attaches to) an instance for this file and resets its state before every test:
 * restores the fresh settings document (channels, master, ChatMix, EQ, mic processing, device selection), deletes
 * user and imported presets, and clears every simulated route.
 */
export function useInstance(): Ctx {
  const ctx = {} as Ctx;
  beforeAll(async () => {
    const ext = externalInstance();
    ctx.inst = ext ?? (await launch());
    ctx.api = new Api(ctx.inst);
    const v = await ctx.api.ok("GET", "/api/v1/version");
    if (v.routingSimulated !== true) {
      await ctx.inst.stop();
      throw new Error("ABORT: the implementation reports routingSimulated=false. The suite only runs against simulated routing (--fake-routing).");
    }
    pristine = (await ctx.api.ok("GET", "/api/v1/settings")).document;
    pristineDevices = await ctx.api.ok("GET", "/api/v1/devices");
  }, 60000);
  afterAll(async () => {
    await ctx.inst?.stop();
  });
  beforeEach(async () => {
    await resetState(ctx.api);
  });
  return ctx;
}

export async function resetState(api: Api): Promise<void> {
  await api.ok("PUT", "/api/v1/settings", { document: pristine });
  const presets = await api.ok("GET", "/api/v1/presets");
  for (const p of presets as { id: string; builtIn: boolean }[]) if (!p.builtIn) await api.ok("DELETE", `/api/v1/presets/${encodeURIComponent(p.id)}`);
  await api.ok("POST", "/api/v1/sessions/reset-routes");
  if (pristineDevices.selectedOutputId) await api.ok("PUT", "/api/v1/devices/output", { id: pristineDevices.selectedOutputId });
  if (pristineDevices.selectedInputId) await api.ok("PUT", "/api/v1/devices/input", { id: pristineDevices.selectedInputId });
}

/** describe() for tests that start extra instances themselves; skipped against an external instance. */
export const describeLaunch = canLaunch ? describe : describe.skip;

/** Asserts an RFC 7807 problem with a stable code; returns the body. */
export function expectProblem(r: { status: number; contentType?: string; json: any; text: string }, status: number, code: string) {
  expect(r.status, `expected ${status} ${code}, got ${r.status}: ${r.text.slice(0, 400)}`).toBe(status);
  expect((r.contentType ?? "").split(";")[0]).toBe("application/problem+json");
  expect(r.json.status).toBe(status);
  expect(r.json.code).toBe(code);
  expect(typeof r.json.title).toBe("string");
  expect(r.json.title.length).toBeGreaterThan(0);
  return r.json;
}

/** Asserts a 400 validation_failed whose `errors` names the given field path. */
export function expectValidation(r: { status: number; contentType?: string; json: any; text: string }, field: string) {
  const p = expectProblem(r, 400, "validation_failed");
  expect(Object.keys(p.errors ?? {}), `errors should name '${field}'`).toContain(field);
  return p;
}

export const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

/** capabilities.effectChains of the implementation (effect chains: a legacy EQ or mic processing change also emits chain.updated). */
export async function hasChains(api: Api): Promise<boolean> {
  return (await api.ok("GET", "/api/v1/version")).capabilities.effectChains === true;
}