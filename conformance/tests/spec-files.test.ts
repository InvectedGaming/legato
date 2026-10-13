// Self-consistency of the spec data files (no implementation involved): every settings fixture's expected documents
// validate against the schema of their version, and the effect catalog is well-formed.

import { describe, expect, test } from "vitest";
import { readSpec, validateSettingsV4, validateSettingsV5 } from "../src/behaviour.js";

describe("spec files", () => {
  test("settings fixtures: expected validates as v4, expectedV5 as v5, and the v4 mirror of expectedV5 is expected", () => {
    const m = readSpec("settings", "fixtures.json");
    const bad: string[] = [];
    for (const c of m.cases) {
      const e4 = readSpec("settings", c.expected);
      const e5 = readSpec("settings", c.expectedV5);
      if (!validateSettingsV4(e4)) bad.push(`${c.name} v4: ${JSON.stringify(validateSettingsV4.errors).slice(0, 300)}`);
      if (!validateSettingsV5(e5)) bad.push(`${c.name} v5: ${JSON.stringify(validateSettingsV5.errors).slice(0, 600)}`);
      const { chains: _c, ...mirror } = e5;
      expect({ ...mirror, version: 4 }, c.name).toEqual(e4);
    }
    expect(bad).toEqual([]);
  });

  test("effect catalog: numeric defaults in range, enum defaults are options, default chains use known types", () => {
    const cat = readSpec("effects.catalog.json");
    const types = new Set<string>(cat.effects.map((e: any) => e.type));
    expect(types.size).toBe(cat.effects.length);
    for (const e of cat.effects) {
      for (const p of e.params) {
        if (p.type === "number") {
          expect(p.min, `${e.type}.${p.key}`).toBeLessThanOrEqual(p.default);
          expect(p.default, `${e.type}.${p.key}`).toBeLessThanOrEqual(p.max);
        }
        if (p.type === "enum") expect(p.options).toContain(p.default);
      }
    }
    for (const kind of ["mic", "app"]) for (const s of cat.defaultChains[kind].stages) expect(types.has(s.type)).toBe(true);
  });
});
