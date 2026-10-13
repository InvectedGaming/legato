// Builds a SteelSeries-Sonar-shaped SQLite database from conformance/fixtures/sonar-configs.json, for --sonar-db.
// Table `configs (id, name, vad, data, is_preset)`, the columns the importer reads (docs/API.md "Sonar import").
// sql.js is SQLite compiled to WebAssembly, so no native module or binary fixture is needed.

import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { join, resolve, dirname } from "node:path";
import { fileURLToPath } from "node:url";
import initSqlJs from "sql.js";

const here = dirname(fileURLToPath(import.meta.url));
export const sonarFixtureJson = resolve(here, "..", "fixtures", "sonar-configs.json");

interface Row {
  id: string;
  name: string;
  role: number;
  isPreset: boolean;
  data: unknown;
}

export function sonarRows(): Row[] {
  return JSON.parse(readFileSync(sonarFixtureJson, "utf8")) as Row[];
}

export async function buildSonarFixture(dir: string): Promise<string> {
  const SQL = await initSqlJs();
  const db = new SQL.Database();
  db.run("CREATE TABLE configs (id TEXT PRIMARY KEY, name TEXT NOT NULL, vad INTEGER NOT NULL, data TEXT NOT NULL, is_preset INTEGER NOT NULL)");
  const stmt = db.prepare("INSERT INTO configs (id, name, vad, data, is_preset) VALUES (?, ?, ?, ?, ?)");
  for (const r of sonarRows())
    stmt.run([r.id, r.name, r.role, typeof r.data === "string" ? r.data : JSON.stringify(r.data), r.isPreset ? 1 : 0]);
  stmt.free();
  const bytes = db.export();
  db.close();
  mkdirSync(dir, { recursive: true });
  const path = join(dir, "database.db");
  writeFileSync(path, bytes);
  return path;
}
