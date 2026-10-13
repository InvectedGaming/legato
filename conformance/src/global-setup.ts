// Operation coverage: every request the suite makes records its OpenAPI operation (src/http.ts). When the whole suite runs
// (AM_CHECK_COVERAGE=1, set by scripts/conformance.ps1 without -Filter), teardown fails the run if an operation in
// api/openapi.json was never exercised, so a new endpoint cannot be added to the spec without a conformance test.

import { mkdtempSync, readdirSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { allOperations } from "./spec.js";

export default function setup() {
  const dir = mkdtempSync(join(tmpdir(), "am-conformance-coverage-"));
  process.env.AM_COVERAGE_DIR = dir;
  return () => {
    const hit = new Set<string>();
    for (const f of readdirSync(dir)) for (const line of readFileSync(join(dir, f), "utf8").split("\n")) if (line) hit.add(line);
    rmSync(dir, { recursive: true, force: true });
    // Operations of a capability the implementation reports false (gated:<capability>) are not required.
    const missing = allOperations()
      .filter((o) => !hit.has(o.operationId) && !(o.capability && hit.has(`gated:${o.capability}`)))
      .map((o) => `${o.method} ${o.template} (${o.operationId})`);
    const total = allOperations().length;
    console.log(`\nOperation coverage: ${total - missing.length}/${total} operations of api/openapi.json exercised.`);
    if (missing.length && process.env.AM_CHECK_COVERAGE === "1")
      throw new Error(`These operations have no conformance test:\n  ${missing.join("\n  ")}`);
  };
}
