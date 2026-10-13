import { describe, expect, it } from "vitest";
import type { Meters, MicStageId } from "@client";
import { grFraction, wireLevel } from "../src/lib/micchain";

const ORDER: MicStageId[] = ["inputGain", "highPass", "noiseSuppression", "gate", "eq", "compressor", "limiter"];
const frame = (active = true): Meters => ({
  game: 0, chat: 0, media: 0, aux: 0, mic: 0.5, micOut: 0.4, monitoring: 0, streaming: 0,
  micProcessing: {
    active, input: 0.6, output: 0.7, gateOpen: true,
    gateReductionDb: 0, compressorReductionDb: 4, limiterReductionDb: 0, voiceProbability: 0.9,
  },
  sends: null,
  clip: null,
});

describe("mic chain wires", () => {
  it("feeds the first stage with the raw mic", () => {
    expect(wireLevel(ORDER, 0, true, frame())).toBe(0.5);
  });
  it("carries the chain input up to and into the gate, the chain output after it", () => {
    expect([1, 2, 3].map((i) => wireLevel(ORDER, i, true, frame()))).toEqual([0.6, 0.6, 0.6]);
    expect([4, 5, 6, 7].map((i) => wireLevel(ORDER, i, true, frame()))).toEqual([0.7, 0.7, 0.7, 0.7]);
  });
  it("passes the raw mic through every wire when the chain is off", () => {
    expect([0, 3, 7].map((i) => wireLevel(ORDER, i, false, frame(false)))).toEqual([0.5, 0.5, 0.5]);
  });
  it("is dark inside the chain when it processed nothing", () => {
    expect(wireLevel(ORDER, 4, true, frame(false))).toBe(0);
  });
});

describe("gain-reduction bars", () => {
  it("scales 24 dB to a full bar and clamps", () => {
    expect(grFraction(12)).toBe(0.5);
    expect(grFraction(60)).toBe(1);
    expect(grFraction(-1)).toBe(0);
    expect(grFraction(Number.NaN)).toBe(0);
  });
});
