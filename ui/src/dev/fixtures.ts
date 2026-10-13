// DEV ONLY (imported behind import.meta.env.DEV; never in the production bundle).
// Worst-case data for break testing. `npm run dev` with ?data=worst | empty | one, and optionally
// ?link=reconnecting | unreachable | unauthorized. The fixture enters at the data boundary: it starts from the real
// GET /state of the dev mixer and swaps in hostile values, so every shape stays contract-valid.
// Commands are not sent while a fixture is active (see lib/api.ts).
import type { AppSession, Device, State } from "@client";
import { api } from "../lib/api";
import { info, link, mixer, settingsPath, type LinkStatus } from "../lib/store";
import { pushMeters } from "../lib/meters";

const NAMES = [
  "Call of Duty\u00ae: Modern Warfare\u00ae III - Multiplayer",
  "Discord",
  "Spotify Premium",
  "Microsoft Edge WebView2 Runtime (Teams meeting)",
  "Steam",
  "OBS",
  "vlc",
  "Counter-Strike 2",
  "\u30b9\u30c8\u30ea\u30fc\u30c8\u30d5\u30a1\u30a4\u30bf\u30fc6",
  "Overwolf",
  "NVIDIA Broadcast",
  "Firefox",
  "Elite Dangerous: Odyssey (64-bit, DirectX 12)",
  "Wallpaper Engine",
  "x",
  "Google Chrome",
  "Teamspeak 3 Client",
  "FL Studio 21 (ASIO bridge)",
  "Baldur's Gate 3 - Vulkan",
  "\u00c9lite Dang\u00e9reux Fran\u00e7ais",
  "Windows Media Player Legacy",
  "Battle.net",
  "EpicGamesLauncher",
  "Zoom Workplace",
  "foobar2000 v2.1.5 [x64]",
  "Microsoft Flight Simulator 2024",
  "WhatsApp",
  "Slack",
  "Twitch Studio",
  "NotepadThatPlaysSounds_9f2c1e7a44b04e2b9d1d7a5c",
];

function sessions(n: number, ids: string[]): AppSession[] {
  return Array.from({ length: n }, (_, i) => {
    const displayName = NAMES[i % NAMES.length]!;
    const routed = i % 3 !== 2;
    const ch = ids[i % ids.length] as AppSession["channel"];
    const other = i % 7 === 6;
    return {
      pid: 1200 + i * 137,
      processName: displayName.replace(/[^A-Za-z0-9]/g, "").slice(0, 24) || "app",
      displayName,
      active: i % 4 === 0,
      route: other ? "otherDevice" : routed ? "channel" : "default",
      channel: other || !routed ? null : ch,
      pinnedDevice: other ? "Speakers (Realtek(R) High Definition Audio with a very long name)" : null,
      playingOn: other
        ? [{ name: "Speakers (Realtek(R) High Definition Audio)", channel: null }]
        : routed
          ? [{ name: ch ?? "game", channel: ch }]
          : i % 2
            ? []
            : [{ name: "Headphones (Arctis Nova 7 Wireless Gaming Headset)", channel: null }],
    } as AppSession;
  });
}

const dev = (id: string, name: string, def = false, sel = false): Device => ({ id, name, isWindowsDefault: def, selected: sel });

function worst(s: State): State {
  const ids = s.channels.filter((c) => c.routable).map((c) => c.id);
  const names: Record<string, string> = {
    game: "Games & Launchers (all of them)",
    chat: "Discord",
    media: "Spotify + YouTube Music + Twitch",
    aux: "x",
  };
  const outputs = [
    dev("o1", "Headphones (Arctis Nova 7 Wireless Gaming Headset - Game) [USB Audio Class 2.0]", true, true),
    dev("o2", "Speakers (Realtek(R) High Definition Audio)"),
    dev("o3", "LG ULTRAGEAR (NVIDIA High Definition Audio)"),
    dev("o4", "Digital Audio (S/PDIF) (High Definition Audio Device)"),
  ];
  const inputs = [
    dev("i1", "Microphone (Shure MV7+ Podcast Microphone with Very Long Firmware Name)", true, true),
    dev("i2", "Headset Microphone (Arctis Nova 7 Wireless Gaming Headset)"),
  ];
  return {
    ...s,
    channels: s.channels.map((c) => ({
      ...c,
      name: names[c.id] ?? c.name,
      main: c.main ? { ...c.main, muted: true } : null,
      monitoring: { volume: c.id === "chat" ? 7 : 63, muted: c.id === "media", gainDb: c.id === "chat" ? -46.2 : -8 },
      streaming: { volume: c.id === "aux" ? 0 : 88, muted: false, gainDb: c.id === "aux" ? null : -2.2 },
      effective: { monitoringDb: c.id === "media" ? null : -14.4, streamingDb: c.id === "aux" ? null : -9.95 },
      virtualDevice: c.id === "aux" ? { ...c.virtualDevice, mapped: false } : c.virtualDevice,
    })),
    master: {
      ...s.master,
      streaming: { ...s.master.streaming, name: "OBS Studio (Twitch + YouTube simulcast)" },
    },
    chatMix: { ...s.chatMix, balance: -0.62, leftLevel: 100, rightLevel: 38, left: "chat", right: "media" },
    devices: { outputs, inputs, selectedOutputId: "o1", selectedInputId: "i1" },
    sessions: sessions(30, ids),
    engine: {
      ...s.engine,
      status: "degraded",
      problems: [
        "Line 4 (Aux) is not mapped: the Virtual Audio Cable endpoint 'Line 4' was not found or is disabled in Windows Sound settings.",
        "Mic capture failed: device in use by another application in exclusive mode (AUDCLNT_E_DEVICE_IN_USE).",
      ],
      streams: s.engine.streams.map((x, i) => ({
        ...x,
        state: i === 1 ? "failed" : "running",
        error: i === 1 ? "AUDCLNT_E_DEVICE_IN_USE: the device is already in use in exclusive mode" : null,
        underruns: i * 1287,
        droppedFrames: i * 48211,
        driftPpm: x.direction === "render" ? 4870 - i * 10 : null,
        fillMs: x.direction === "render" ? 19.4 : null,
        driftSettled: x.direction === "render" ? i % 2 === 0 : null,
        targetMs: x.direction === "render" ? 60 : null,
        deviceGlitches: i * 31,
        sampleRate: 44100,
      })),
    },
    eq: s.eq.map((q) => ({ ...q, presetId: q.channel === "game" ? "u-long" : q.presetId, presetName: q.channel === "game" ? "Footsteps for Tarkov at night (loud)" : q.presetName, modified: q.channel !== "mic" })),
    presets: [
      ...s.presets,
      { id: "u-long", name: "Footsteps for Tarkov at night (loud)", builtIn: false, origin: "user", channel: null, eq: s.eq[0]!.eq, category: "channel" },
      ...Array.from({ length: 40 }, (_, i) => ({
        id: `u-sonar-${i}`,
        name: `Sonar: ${NAMES[i % NAMES.length]}`,
        builtIn: false,
        origin: "sonar" as const,
        channel: null,
        eq: s.eq[0]!.eq,
        category: "channel" as const,
      })),
    ],
    micProcessing: {
      ...s.micProcessing,
      enabled: true,
      latencyMs: 21.7,
      noiseSuppression: { ...s.micProcessing.noiseSuppression, active: false, status: "The mic runs at 8000 Hz, below the 8 kHz the denoiser needs after resampling (unsupported format)." },
    },
    deviceNames: {
      ...s.deviceNames,
      helperAvailable: false,
      helperVersion: null,
      method: null,
      helperError: "The helper service AudioMixerHelper is not installed (OpenService failed: 1060).",
      lines: s.deviceNames.lines.map((l, i) => ({ ...l, appliedName: i === 0 ? "Games" : null, upToDate: i !== 0, playbackName: i === 3 ? null : l.playbackName })),
    },
  };
}

function empty(s: State): State {
  return {
    ...s,
    sessions: [],
    devices: { outputs: [], inputs: [], selectedOutputId: null, selectedInputId: null },
    master: { ...s.master, monitoring: { ...s.master.monitoring, outputDevice: null } },
    engine: { ...s.engine, status: "down", problems: ["No output device is available."], streams: s.engine.streams.map((x) => ({ ...x, state: "stopped" })) },
    channels: s.channels.map((c) => ({ ...c, virtualDevice: { ...c.virtualDevice, mapped: false } })),
    deviceNames: { ...s.deviceNames, helperAvailable: false, helperVersion: null, method: null, helperError: "Not installed" },
  };
}

function one(s: State): State {
  const ids = s.channels.filter((c) => c.routable).map((c) => c.id);
  return {
    ...s,
    sessions: sessions(1, ids),
    devices: { outputs: [dev("o1", "Speakers", true, true)], inputs: [dev("i1", "Mic", true, true)], selectedOutputId: "o1", selectedInputId: "i1" },
  };
}

export const fixtureActive = { value: false };

export async function bootFixture(kind: string, linkState: string | null): Promise<void> {
  fixtureActive.value = true;
  const v = await api.GET("/api/v1/version");
  const st = await api.GET("/api/v1/state");
  if (!v.data || !st.data) {
    link.value = "unreachable";
    return;
  }
  info.value = v.data;
  settingsPath.value = "C:\\Users\\Aleksandra Wi\u015bniewska-Kowalczyk\\AppData\\Roaming\\audiomixer\\settings.json";
  const s = st.data;
  mixer.value = kind === "worst" ? worst(s) : kind === "empty" ? empty(s) : kind === "one" ? one(s) : s;
  link.value = (linkState as LinkStatus) || "live";
  // Synthetic meters so the bars can be judged; levels are made up.
  let t = 0;
  setInterval(() => {
    t += 0.04;
    const w = (p: number, a = 0.8) => Math.max(0, a * (0.62 + 0.3 * Math.sin(t * 3 + p) + 0.08 * Math.sin(t * 17 + p * 3)));
    pushMeters({
      game: w(0), chat: w(1, 0.7), media: kind === "empty" ? 0 : w(2, 0.5), aux: 0, mic: w(3, 0.75), micOut: w(3.2, 0.82),
      monitoring: w(0.5, 0.86), streaming: w(0.7, 0.8),
      sends: {
        game: { monitoring: w(0, 0.7), streaming: w(0, 0.65) },
        chat: { monitoring: w(1, 0.6), streaming: 0 },
        media: { monitoring: kind === "empty" ? 0 : w(2, 0.42), streaming: kind === "empty" ? 0 : w(2, 0.4) },
        aux: { monitoring: 0, streaming: 0 },
        mic: { monitoring: 0, streaming: w(3.2, 0.8) },
      },
      clip: { game: Math.sin(t * 0.7) > 0.97, chat: false, media: false, aux: false, mic: false },
      micProcessing: {
        active: true, input: w(3, 0.74), output: w(3.2, 0.8), gateOpen: Math.sin(t * 2) > -0.3,
        gateReductionDb: Math.sin(t * 2) > -0.3 ? 0 : 42, compressorReductionDb: Math.max(0, 7 * Math.sin(t * 3)),
        limiterReductionDb: Math.max(0, 2 * Math.sin(t * 5)), voiceProbability: 0.5 + 0.45 * Math.sin(t),
      },
    });
  }, 40);
}
