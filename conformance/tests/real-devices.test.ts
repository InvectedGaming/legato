// Real-enumeration smoke group: the implementation reading the machine's Windows devices instead of the fixture. Opt-in
// (AM_REAL_DEVICES=1, or scripts/conformance.ps1 -RealDevices) because it depends on the machine: it expects Virtual Audio
// Cable lines 1-6 and at least one real output and input. Read-only: the instance runs with --no-audio --fake-routing
// --no-rename-helper (no stream is opened, Windows routing and device names are never changed) and the tests only read.

import { afterAll, beforeAll, describe, expect, test } from "vitest";
import { Api } from "../src/http.js";
import { canLaunch, launch, type Instance } from "../src/launch.js";

const enabled = canLaunch && process.env.AM_REAL_DEVICES === "1";
const describeReal = enabled ? describe : describe.skip;

describeReal("real devices (no --fixture-devices)", () => {
  let inst: Instance;
  let api: Api;

  beforeAll(async () => {
    inst = await launch({
      args: ({ port, dir, token }) => [
        "--port", String(port),
        "--no-audio", "--fake-routing", "--no-rename-helper", "--no-browser",
        "--settings", `${dir}/settings.json`,
        "--token", token,
      ],
    });
    api = new Api(inst);
  }, 60000);

  afterAll(async () => {
    await inst?.stop();
  });

  test("[real] dev flags keep Windows untouched: routing simulated, rename helper off", async () => {
    const v = await api.ok("GET", "/api/v1/version");
    expect(v.routingSimulated).toBe(true);
    expect(v.capabilities.deviceRename).toBe(false);
    expect(v.deviceRenameError).toContain("--no-rename-helper");
  });

  test("[real] real outputs and inputs are listed, without the virtual cables", async () => {
    const d = await api.ok("GET", "/api/v1/devices");
    expect(d.outputs.length).toBeGreaterThan(0);
    expect(d.inputs.length).toBeGreaterThan(0);
    for (const e of [...d.outputs, ...d.inputs]) {
      expect(e.id).toMatch(/^\{0\.0\.[01]\.00000000\}\.\{[0-9a-f-]{36}\}$/i);
      expect(e.name).not.toMatch(/\(Virtual Audio Cable\)$/);
    }
    expect(d.outputs.every((e: { id: string }) => e.id.startsWith("{0.0.0."))).toBe(true);
    expect(d.inputs.every((e: { id: string }) => e.id.startsWith("{0.0.1."))).toBe(true);
    expect(d.outputs.filter((e: { isWindowsDefault: boolean }) => e.isWindowsDefault).length).toBeLessThanOrEqual(1);
    expect(d.outputs.map((e: { id: string }) => e.id)).toContain(d.selectedOutputId);
    expect(d.inputs.map((e: { id: string }) => e.id)).toContain(d.selectedInputId);
    const again = await api.ok("POST", "/api/v1/devices/refresh");
    expect(again.outputs.map((e: { id: string }) => e.id).sort()).toEqual(d.outputs.map((e: { id: string }) => e.id).sort());
  });

  test("[real] every channel and the streaming mix are mapped to VAC lines 1-6", async () => {
    const channels = await api.ok("GET", "/api/v1/channels");
    const lines = channels.map((c: { id: string; virtualDevice: { line: number; mapped: boolean } }) => {
      expect(c.virtualDevice.mapped, `${c.id} mapped`).toBe(true);
      return c.virtualDevice.line;
    });
    expect(lines).toEqual([1, 2, 3, 4, 5]);
    const master = await api.ok("GET", "/api/v1/master");
    expect(master.streaming.virtualDevice.line).toBe(6);
    expect(master.streaming.virtualDevice.mapped).toBe(true);
  });

  test("[real] app sessions are real processes", async () => {
    const s = await api.ok("GET", "/api/v1/sessions");
    const pids = s.map((x: { pid: number }) => x.pid);
    expect(new Set(pids).size).toBe(pids.length);
    for (const x of s) {
      expect(x.pid).toBeGreaterThan(0);
      expect(x.processName.length).toBeGreaterThan(0);
      expect(x.route).toBe("default"); // simulated routing starts empty
    }
  });
});
