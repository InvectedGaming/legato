// Which server level each wire of the mic chain view shows. Display mapping only: every value is the server's.
import type { Meters, MicStageId } from "@client";

/** Display scale for gain-reduction bars: a full bar is 24 dB of reduction. */
export const GR_FULL_DB = 24;

/**
 * The level on the wire entering position `i` of the chain (0 = the first stage, order.length = the output).
 * The raw mic feeds the first stage; the chain input (after the input gain) runs up to and into the gate; after the
 * gate the wire shows the chain output. With the chain off the mic passes untouched, so every wire shows the raw mic.
 * While the chain is on but processed nothing in the period, the wires inside it are dark.
 */
export function wireLevel(order: readonly MicStageId[], i: number, chainOn: boolean, m: Meters): number {
  if (i === 0 || !chainOn) return m.mic;
  if (!m.micProcessing.active) return 0;
  const gateAt = order.indexOf("gate");
  return gateAt >= 0 && i <= gateAt ? m.micProcessing.input : m.micProcessing.output;
}

/** Gain reduction (dB) as a 0..1 bar length. */
export const grFraction = (db: number): number => (Number.isFinite(db) ? Math.min(1, Math.max(0, db / GR_FULL_DB)) : 0);
