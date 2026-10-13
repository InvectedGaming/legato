import { describe, expect, test } from "vitest";
import type { Meters } from "@client";
import { stripClip, stripLevel } from "../src/lib/meters";

const idle = { active: false, input: 0, output: 0, gateOpen: true, gateReductionDb: 0, compressorReductionDb: 0, limiterReductionDb: 0, voiceProbability: null };
const base: Meters = {
  game: 0, chat: 0, media: 0.92, aux: 0, mic: 0.4, micOut: 0, monitoring: 0.6, streaming: 0.6, micProcessing: idle, sends: null, clip: null,
};
const send = (monitoring: number, streaming: number) => ({ monitoring, streaming });

describe("strip meter", () => {
  test("shows the post-fader monitoring send, not the pre-fader input", () => {
    // Brad's case: Media in at -5 dBFS (0.92), its monitoring fader at -15.5 dB: the strip reads about -20 dBFS.
    const m: Meters = {
      ...base,
      sends: { game: send(0, 0), chat: send(0, 0), media: send(0.663, 0.663), aux: send(0, 0), mic: send(0, 0) },
      clip: { game: false, chat: false, media: false, aux: false, mic: false },
    };
    expect(stripLevel(m, "media")).toBe(0.663);
    expect(stripClip(m, "media")).toBe(false);
  });

  test("clip is the server's pre-fader flag", () => {
    const m: Meters = { ...base, clip: { game: false, chat: false, media: true, aux: false, mic: false } };
    expect(stripClip(m, "media")).toBe(true);
    expect(stripClip(m, "game")).toBe(false);
  });

  test("a server without send meters falls back to the input level and never shows clip", () => {
    expect(stripLevel(base, "media")).toBe(0.92);
    expect(stripClip(base, "media")).toBe(false);
  });
});
