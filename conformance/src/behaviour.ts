// Reference formulas and spec data for the behaviour tests (docs/BEHAVIOUR.md). Implementation-neutral: everything here is
// written from the spec, never from one implementation's code, so a test that compares against it checks the spec.

import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { Ajv2020 } from "ajv/dist/2020.js";
import { repoRoot } from "./spec.js";

export const specDir = resolve(repoRoot, "spec");
export const readSpec = (...parts: string[]) => JSON.parse(readFileSync(resolve(specDir, ...parts), "utf8"));
export const readFixture = (name: string) => JSON.parse(readFileSync(resolve(repoRoot, "conformance", "fixtures", name), "utf8"));

/** docs/BEHAVIOUR.md "Numbers on the wire": round half away from zero, as round_half_away(x * 10^d) / 10^d in binary64. */
export function roundAway(x: number, digits: number): number {
  const p = 10 ** digits;
  const y = x * p;
  let t = Math.trunc(y);
  if (Math.abs(y - t) >= 0.5) t += Math.sign(y);
  return t / p;
}

/** Fader position to linear gain: square law, 100 = 1. */
export const faderGain = (volume: number) => (volume <= 0 ? 0 : (Math.min(volume, 100) / 100) ** 2);
/** Gain to reported dB (0.1 dB), null for silence. */
export const gainDb = (gain: number): number | null => (gain <= 0 ? null : roundAway(20 * Math.log10(gain), 1));
/** ChatMix amplitudes (left, right) for a balance. */
export const chatMixGains = (b: number): [number, number] => [b > 0 ? 1 - b : 1, b < 0 ? 1 + b : 1];

// ---------- EQ (RBJ cookbook) ----------

export type BandType = "peaking" | "lowShelf" | "highShelf" | "lowPass" | "highPass" | "notch";
export interface Band { enabled: boolean; type: BandType; frequency: number; gain: number; q: number }
export interface EqParams { enabled: boolean; preamp: number; bassBoost: number; trebleBoost: number; voiceClarity: number; limiter: boolean; bands: Band[] }
type Coefs = [number, number, number, number, number]; // b0 b1 b2 a1 a2, a0 = 1

/** docs/BEHAVIOUR.md "EQ filters": one RBJ section with the design clamps. Null = identity. */
export function design(type: BandType, fs: number, f: number, gainDb: number, q: number): Coefs | null {
  f = Math.min(Math.max(f, 1), fs * 0.49);
  q = Math.min(Math.max(q, 0.01), 100);
  gainDb = Math.min(Math.max(gainDb, -48), 48);
  if (gainDb === 0 && (type === "peaking" || type === "lowShelf" || type === "highShelf")) return null;
  const w0 = (2 * Math.PI * f) / fs;
  const cos = Math.cos(w0);
  const alpha = Math.sin(w0) / (2 * q);
  const A = 10 ** (gainDb / 40);
  let b0: number, b1: number, b2: number, a0: number, a1: number, a2: number;
  switch (type) {
    case "peaking":
      [b0, b1, b2, a0, a1, a2] = [1 + alpha * A, -2 * cos, 1 - alpha * A, 1 + alpha / A, -2 * cos, 1 - alpha / A];
      break;
    case "lowShelf": {
      const s = 2 * Math.sqrt(A) * alpha;
      b0 = A * (A + 1 - (A - 1) * cos + s);
      b1 = 2 * A * (A - 1 - (A + 1) * cos);
      b2 = A * (A + 1 - (A - 1) * cos - s);
      a0 = A + 1 + (A - 1) * cos + s;
      a1 = -2 * (A - 1 + (A + 1) * cos);
      a2 = A + 1 + (A - 1) * cos - s;
      break;
    }
    case "highShelf": {
      const s = 2 * Math.sqrt(A) * alpha;
      b0 = A * (A + 1 + (A - 1) * cos + s);
      b1 = -2 * A * (A - 1 + (A + 1) * cos);
      b2 = A * (A + 1 + (A - 1) * cos - s);
      a0 = A + 1 - (A - 1) * cos + s;
      a1 = 2 * (A - 1 - (A + 1) * cos);
      a2 = A + 1 - (A - 1) * cos - s;
      break;
    }
    case "lowPass":
      [b0, b1, b2, a0, a1, a2] = [(1 - cos) / 2, 1 - cos, (1 - cos) / 2, 1 + alpha, -2 * cos, 1 - alpha];
      break;
    case "highPass":
      [b0, b1, b2, a0, a1, a2] = [(1 + cos) / 2, -(1 + cos), (1 + cos) / 2, 1 + alpha, -2 * cos, 1 - alpha];
      break;
    case "notch":
      [b0, b1, b2, a0, a1, a2] = [1, -2 * cos, 1, 1 + alpha, -2 * cos, 1 - alpha];
      break;
  }
  return [b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0];
}

/** |H| in dB at f; -200 for an exact zero. */
export function magnitudeDb(c: Coefs, f: number, fs: number): number {
  const w = (2 * Math.PI * f) / fs;
  const [b0, b1, b2, a1, a2] = c;
  const nr = b0 + b1 * Math.cos(w) + b2 * Math.cos(2 * w);
  const ni = -(b1 * Math.sin(w) + b2 * Math.sin(2 * w));
  const dr = 1 + a1 * Math.cos(w) + a2 * Math.cos(2 * w);
  const di = -(a1 * Math.sin(w) + a2 * Math.sin(2 * w));
  const num = nr * nr + ni * ni;
  const den = dr * dr + di * di;
  if (num <= 1e-20 || den <= 0) return -200;
  return 10 * Math.log10(num / den);
}

/** The documented sections: the enabled bands, then bass (low shelf 100 Hz), treble (high shelf 8 kHz), voice clarity (peak 3 kHz). */
export function sections(eq: EqParams, fs: number): Coefs[] {
  const out: (Coefs | null)[] = eq.bands.filter((b) => b.enabled).map((b) => design(b.type, fs, b.frequency, b.gain, b.q));
  out.push(design("lowShelf", fs, 100, eq.bassBoost, 0.7071));
  out.push(design("highShelf", fs, 8000, eq.trebleBoost, 0.7071));
  out.push(design("peaking", fs, 3000, eq.voiceClarity, 1.0));
  return out.filter((c): c is Coefs => c !== null);
}

/** Expected EqResponse points (unrounded): log-spaced 20 Hz..20 kHz at 48 kHz, preamp + every section. */
export function response(eq: EqParams, points: number, fs = 48000): { frequency: number; gainDb: number }[] {
  const lo = Math.log(20);
  const hi = Math.log(20000);
  const secs = sections(eq, fs);
  return Array.from({ length: points }, (_, i) => {
    const f = Math.exp(lo + ((hi - lo) * i) / (points - 1));
    return { frequency: f, gainDb: secs.reduce((db, c) => db + magnitudeDb(c, f, fs), eq.preamp) };
  });
}

// ---------- settings file ----------

const ajv = new Ajv2020({ allErrors: true, strict: false });
export const validateSettingsV4 = ajv.compile(readSpec("settings.v4.schema.json"));
/** Version 5 (effect chains, BEHAVIOUR.md 10.4): what an implementation with capabilities.effectChains writes. */
export const validateSettingsV5 = ajv.compile(readSpec("settings.v5.schema.json"));

const camel = (s: string) => s[0].toLowerCase() + s.slice(1);

/** The parts of GET /state that a settings document determines (docs/BEHAVIOUR.md "Settings file", "State from settings"). */
export function stateFromSettings(doc: any, builtInIds: Set<string>) {
  const fader = (f: any) => ({ volume: f.volume, muted: f.muted, gainDb: gainDb(faderGain(f.volume)) });
  const eqValues = (v: any) => ({ ...v, bands: v.bands.map((b: any) => ({ ...b, type: camel(b.type) })) });
  const comp = doc.mic.processing.compressor;
  return {
    channels: [
      ...["Game", "Chat", "Media", "Aux"].map((k) => ({
        id: camel(k), name: doc.displayNames[k], monitoring: fader(doc.channels[k].monitor), streaming: fader(doc.channels[k].stream), main: null,
      })),
      { id: "mic", name: doc.displayNames.Mic, main: fader(doc.mic.main), monitoring: fader(doc.mic.monitor), streaming: fader(doc.mic.stream) },
    ],
    master: { monitoring: fader(doc.master.monitor), streaming: fader(doc.master.stream), streamingName: doc.displayNames.Stream },
    chatMix: { balance: doc.chatMix, left: camel(doc.chatMixLeft), right: camel(doc.chatMixRight) },
    eq: ["Game", "Chat", "Media", "Aux", "Mic"].map((k) => ({
      channel: camel(k),
      presetId: doc.eq[k].presetId !== null && builtInIds.has(doc.eq[k].presetId) ? doc.eq[k].presetId : null,
      eq: eqValues(doc.eq[k].values),
    })),
    micProcessing: {
      ...doc.mic.processing,
      compressor: { ...comp, mode: camel(comp.mode) },
    },
    reapplyOnStart: doc.reapplyDeviceNames,
  };
}
