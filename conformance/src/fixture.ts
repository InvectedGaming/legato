// What --fixture-devices must provide (conformance/README.md, "The device fixture"). Tests that rely on these exact values
// are tagged [fixture] in their names; everything else asserts only the documented contract.

export const FIXTURE = {
  /** Real outputs (VAC endpoints are never listed). Windows' default is the speakers, so a fresh settings file selects them. */
  headphones: "{0.0.0.00000000}.{fixture-headphones}",
  speakers: "{0.0.0.00000000}.{fixture-speakers}",
  speakersName: "Speakers (Fixture Realtek)",
  /** Real inputs. Windows' default (and the mixer's pick) is the webcam. */
  solocast: "{0.0.1.00000000}.{fixture-solocast}",
  webcam: "{0.0.1.00000000}.{fixture-webcam}",
  vacRender: (line: number) => `{0.0.0.00000000}.{00000000-0000-0000-0000-00000000000${line}}`,
  vacCapture: (line: number) => `{0.0.1.00000000}.{00000000-0000-0000-0000-00000000010${line}}`,
  /** App sessions: 1111 active on the speakers; 2222 inactive, playing on VAC Line 3 (Media). */
  gamePid: 1111,
  browserPid: 2222,
  /** Engine: every stream running at 48 kHz; Game pre-fader and monitoring output at linear peak 0.5 (-6.02 dBFS). */
  meterHalf: (60 + 20 * Math.log10(0.5)) / 60,
} as const;

export const CHANNELS = ["game", "chat", "media", "aux", "mic"] as const;
export const ROUTABLE = ["game", "chat", "media", "aux"] as const;
export const BUILTIN_CHANNEL_PRESETS = ["flat", "bass-boost", "bright", "loudness", "footsteps", "voice-clarity", "movie-dialog"];
export const BUILTIN_MIC_PRESETS = ["mic-flat", "mic-broadcast", "mic-warm", "mic-clarity"];
