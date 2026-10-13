// The settings file (docs/BEHAVIOUR.md "Settings file"): every fixture in spec/settings/fixtures.json is loaded at start,
// migrated to version 4, served as GET /settings `document`, rewritten to disk, and reflected in /state. These tests start their
// own instances (one per fixture), so they are skipped against an external instance.

import { copyFileSync, existsSync, readFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { expect, test } from "vitest";
import { describeLaunch, hasChains, sleep } from "../src/context.js";
import { Api } from "../src/http.js";
import { launch, type Instance } from "../src/launch.js";
import { FIXTURE } from "../src/fixture.js";
import { readSpec, specDir, stateFromSettings, validateSettingsV4, validateSettingsV5 } from "../src/behaviour.js";

/** The fixture output of the implementation's settings version: `expectedV5` with effect chains (BEHAVIOUR.md 10.4), else `expected`. */
async function expectedFor(api: Api, c: { expected: string; expectedV5: string }) {
  const v5 = await hasChains(api);
  const doc = readSpec("settings", v5 ? c.expectedV5 : c.expected);
  const validate = v5 ? validateSettingsV5 : validateSettingsV4;
  expect(validate(doc), JSON.stringify(validate.errors)).toBe(true);
  return { doc, validate };
}

const manifest = readSpec("settings", "fixtures.json");
const cases: [string, any][] = manifest.cases.map((c: any) => [c.name, c]);
const builtInIds = new Set<string>(readSpec("presets.builtin.json").presets.map((p: any) => p.id));

/** Launches with --settings pointing at a copy of `input` (the harness flags otherwise unchanged). */
async function launchWith(input: string | null): Promise<Instance> {
  return launch({
    args: ({ port, dir, token, sonarDb }) => {
      const settings = join(dir, "settings.json");
      if (input) copyFileSync(resolve(specDir, "settings", input), settings);
      return ["--port", String(port), "--no-audio", "--fake-routing", "--no-browser", "--settings", settings, "--token", token,
        "--fixture-devices", "--no-rename-helper", "--sonar-db", sonarDb];
    },
  });
}

async function waitForRewrite(path: string, expected: unknown): Promise<unknown> {
  let last: unknown;
  for (const deadline = Date.now() + 5000; Date.now() < deadline; await sleep(100)) {
    try {
      last = JSON.parse(readFileSync(path, "utf8"));
      if (JSON.stringify(sortKeys(last)) === JSON.stringify(sortKeys(expected))) return last;
    } catch {
      // being written
    }
  }
  return last;
}

const sortKeys = (v: any): any =>
  Array.isArray(v) ? v.map(sortKeys) : v && typeof v === "object" ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sortKeys(v[k])])) : v;

describeLaunch("settings file migration (spec/settings)", () => {
  test.each(cases)("[fixture] %s", async (_name, c) => {
    const inst = await launchWith(c.input);
    try {
      const api = new Api(inst);
      const expected = (await expectedFor(api, c)).doc;
      const settingsPath = inst.settingsPath!;

      // The document the implementation serves and the file it writes back.
      expect(sortKeys((await api.get("/api/v1/settings")).json.document)).toEqual(sortKeys(expected));
      expect(sortKeys(await waitForRewrite(settingsPath, expected))).toEqual(sortKeys(expected));
      expect(existsSync(settingsPath + ".corrupt")).toBe(c.corrupt);
      if (c.corrupt) expect(readFileSync(settingsPath + ".corrupt", "utf8")).toBe(readFileSync(resolve(specDir, "settings", c.input), "utf8"));

      // What the state shows for those settings.
      const want = stateFromSettings(expected, builtInIds);
      const s = (await api.get("/api/v1/state")).json;
      for (const ch of want.channels) {
        const got = s.channels.find((x: any) => x.id === ch.id);
        expect({ id: got.id, name: got.name, main: got.main, monitoring: got.monitoring, streaming: got.streaming }).toEqual(ch);
      }
      expect(s.master.monitoring.fader).toEqual(want.master.monitoring);
      expect(s.master.streaming.fader).toEqual(want.master.streaming);
      expect(s.master.streaming.name).toBe(want.master.streamingName);
      expect({ balance: s.chatMix.balance, left: s.chatMix.left, right: s.chatMix.right }).toEqual(want.chatMix);
      for (const e of want.eq) {
        const got = s.eq.find((x: any) => x.channel === e.channel);
        expect({ channel: got.channel, presetId: got.presetId, eq: got.eq }, e.channel).toEqual(e);
      }
      const { order: _o, latencyMs: _l, ...mp } = s.micProcessing;
      const { engine: _e, available: _a, active: _ac, status: _s, latencyMs: _nl, resampled: _r, ...ns } = mp.noiseSuppression;
      const { effective: _eff, ...comp } = mp.compressor;
      expect({ ...mp, noiseSuppression: ns, compressor: comp }).toEqual(want.micProcessing);
      expect(s.deviceNames.reapplyOnStart).toBe(want.reapplyOnStart);

      // Device selection: saved id, else saved name, else the Windows default (docs/BEHAVIOUR.md "Device selection").
      const pick = (id: string | null, name: string | null, list: any[], def: string) =>
        list.find((d) => id && d.id.toLowerCase() === id.toLowerCase())?.id ??
        list.find((d) => name && d.name.toLowerCase() === name.toLowerCase())?.id ?? def;
      expect(s.devices.selectedOutputId).toBe(pick(expected.master.outputDeviceId, expected.master.outputDeviceName, s.devices.outputs, FIXTURE.speakers));
      expect(s.devices.selectedInputId).toBe(pick(expected.mic.inputDeviceId, expected.mic.inputDeviceName, s.devices.inputs, FIXTURE.webcam));
    } finally {
      await inst.stop();
    }
  });

  test("no settings file: the empty case's document, and the file is created", async () => {
    const inst = await launchWith(null);
    try {
      const api = new Api(inst);
      const expected = (await expectedFor(api, { expected: "empty.expected.json", expectedV5: "empty.expected.v5.json" })).doc;
      expect(sortKeys((await api.get("/api/v1/settings")).json.document)).toEqual(sortKeys(expected));
      expect(sortKeys(await waitForRewrite(inst.settingsPath!, expected))).toEqual(sortKeys(expected));
    } finally {
      await inst.stop();
    }
  });

  test("a change is written to the file within 5 s, in the format of the implementation's version", async () => {
    const inst = await launchWith("v4.input.json");
    try {
      const api = new Api(inst);
      await api.patch("/api/v1/channels/chat", { name: "Squad", monitoring: { volume: 42 } });
      const want = (await api.get("/api/v1/settings")).json.document;
      expect(want.displayNames.Chat).toBe("Squad");
      expect(want.channels.Chat.monitor.volume).toBe(42);
      const { validate } = await expectedFor(api, { expected: "v4.input.json", expectedV5: "v4.expected.v5.json" });
      expect(validate(want), JSON.stringify(validate.errors)).toBe(true);
      expect(sortKeys(await waitForRewrite(inst.settingsPath!, want))).toEqual(sortKeys(want));
    } finally {
      await inst.stop();
    }
  });
});
