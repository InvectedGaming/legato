// Contract validators built from the committed spec files: api/openapi.json (REST) and api/events.schema.json (WebSocket).
// Every response the suite receives and every frame it reads is checked against them, so a test that only looks at one
// field still proves the whole payload has the documented shape.

import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import { Ajv, type ValidateFunction } from "ajv";
import { Ajv2020 } from "ajv/dist/2020.js";

const here = dirname(fileURLToPath(import.meta.url));
export const repoRoot = resolve(here, "..", "..");
export const openapiPath = resolve(repoRoot, "api", "openapi.json");
export const eventsSchemaPath = resolve(repoRoot, "api", "events.schema.json");

type Json = null | boolean | number | string | Json[] | { [k: string]: Json };
type Obj = { [k: string]: Json };

export const openapi = JSON.parse(readFileSync(openapiPath, "utf8")) as Obj;
export const eventsSchema = JSON.parse(readFileSync(eventsSchemaPath, "utf8")) as Obj;

function addFormats(ajv: Ajv | Ajv2020) {
  ajv.addFormat("int32", { type: "number", validate: (n: number) => Number.isInteger(n) && n >= -2147483648 && n <= 2147483647 });
  ajv.addFormat("int64", { type: "number", validate: (n: number) => Number.isInteger(n) });
  ajv.addFormat("double", { type: "number", validate: (n: number) => Number.isFinite(n) });
  ajv.addFormat("float", { type: "number", validate: (n: number) => Number.isFinite(n) });
}

/** OpenAPI 3.0 schema objects to plain JSON Schema: `nullable: true` becomes `anyOf [null, ...]`. */
function toJsonSchema(node: Json): Json {
  if (Array.isArray(node)) return node.map(toJsonSchema);
  if (node === null || typeof node !== "object") return node;
  const out: Obj = {};
  for (const [k, v] of Object.entries(node)) {
    if (k === "nullable" || k === "discriminator" || k === "example") continue;
    out[k] = toJsonSchema(v);
  }
  if ((node as Obj).nullable === true) return { anyOf: [{ type: "null" }, out] };
  return out;
}

const restAjv = new Ajv({ strict: false, allErrors: true });
addFormats(restAjv);
restAjv.addSchema(toJsonSchema(openapi) as object, "openapi.json");

const eventsAjv = new Ajv2020({ strict: false, allErrors: true });
addFormats(eventsAjv);
const eventValidator = eventsAjv.compile(eventsSchema as object);

const ptr = (s: string) => s.replace(/~/g, "~0").replace(/\//g, "~1");

interface Operation {
  method: string;
  template: string;
  regex: RegExp;
  operationId: string;
  responses: Obj;
  hasBody: boolean;
  /** `x-capability`: the operation exists only when GET /version reports this capability (Rust-only parts, api/openapi.overlay.json). */
  capability: string | null;
}

const operations: Operation[] = [];
for (const [template, item] of Object.entries(openapi.paths as Obj)) {
  for (const [method, op] of Object.entries(item as Obj)) {
    const o = op as Obj;
    const regex = new RegExp("^" + template.replace(/[.]/g, "\\.").replace(/\{[^}]+\}/g, "[^/]+") + "$");
    operations.push({
      method: method.toUpperCase(), template, regex, operationId: String(o.operationId), responses: o.responses as Obj,
      hasBody: o.requestBody != null, capability: typeof o["x-capability"] === "string" ? (o["x-capability"] as string) : null,
    });
  }
}
// Literal paths win over templates (/channels/mic/processing vs /channels/{channelId}).
operations.sort((a, b) => (a.template.match(/\{/g)?.length ?? 0) - (b.template.match(/\{/g)?.length ?? 0));

export function findOperation(method: string, path: string): Operation | undefined {
  const p = path.split("?")[0];
  return operations.find((o) => o.method === method.toUpperCase() && o.regex.test(p));
}

export function allOperations(): readonly Operation[] {
  return operations;
}

const cache = new Map<string, ValidateFunction>();
function validatorFor(ref: string): ValidateFunction {
  const hit = cache.get(ref);
  if (hit) return hit;
  const v = restAjv.compile({ $ref: ref });
  cache.set(ref, v);
  return v;
}

export function schemaValidator(component: string): ValidateFunction {
  return validatorFor(`openapi.json#/components/schemas/${component}`);
}

/**
 * Statuses that any route may answer although operations do not list them (docs/API.md "Errors"): 403 (Host/Origin), 405,
 * 415 and 500. They must still be problem+json.
 */
const GENERIC_STATUSES = new Set([403, 405, 415, 500]);

/** Checks a REST response against the operation in the spec. Returns a list of problems (empty = conforms). */
export function checkResponse(method: string, path: string, status: number, contentType: string | undefined, body: unknown): string[] {
  const errors: string[] = [];
  const mediaType = (contentType ?? "").split(";")[0].trim().toLowerCase();
  const op = findOperation(method, path);
  const isProblem = status >= 400;
  if (isProblem) {
    if (mediaType !== "application/problem+json") errors.push(`status ${status} must be application/problem+json, got '${mediaType}'`);
    const v = schemaValidator("ProblemDetails");
    if (!v(body)) errors.push(`problem body: ${restAjv.errorsText(v.errors)}`);
    else if ((body as { status: number }).status !== status) errors.push(`problem.status ${(body as { status: number }).status} != HTTP ${status}`);
  }
  if (!op) return errors; // unknown routes: only the problem shape applies
  const declared = op.responses[String(status)] as Obj | undefined;
  if (!declared) {
    if (!(isProblem && GENERIC_STATUSES.has(status))) errors.push(`${op.method} ${op.template} (${op.operationId}) does not document status ${status}`);
    return errors;
  }
  const content = declared.content as Obj | undefined;
  if (!content) return errors;
  const mt = Object.keys(content)[0];
  if (!isProblem && mediaType !== mt) errors.push(`expected content type ${mt}, got '${mediaType}'`);
  const ref = `openapi.json#/paths/${ptr(op.template)}/${op.method.toLowerCase()}/responses/${status}/content/${ptr(mt)}/schema`;
  const v = validatorFor(ref);
  if (!v(body)) errors.push(`${op.operationId} ${status} body does not match the spec: ${restAjv.errorsText(v.errors, { separator: "; " })}`);
  return errors;
}

/** Checks one WebSocket frame against api/events.schema.json. */
export function checkEvent(frame: unknown): string[] {
  if (eventValidator(frame)) return [];
  return [eventsAjv.errorsText(eventValidator.errors, { separator: "; " }).slice(0, 2000)];
}
