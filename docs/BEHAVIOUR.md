# audiomixer behaviour specification

[`API.md`](API.md) and the generated contract ([`api/openapi.json`](../api/openapi.json),
[`api/events.schema.json`](../api/events.schema.json)) say which requests exist and what shape every message has. This
document says what the values in them **are**: the formulas, constants, defaults, rounding, file formats and process
behaviour that a second implementation (the planned Rust engine) must reproduce so that the UI, the conformance suite and the
user's files cannot tell the two apart.

The key words MUST, MUST NOT, SHOULD and MAY are used as in RFC 2119. Where this document and the .NET code disagree, this
document is right and the code is a bug.

**Machine-readable parts.** Tables that are data, not prose, live in `spec/` and are normative. The .NET implementation loads
them or is tested against them, so there is one source of truth:

| File | What | .NET |
|---|---|---|
| [`spec/presets.builtin.json`](../spec/presets.builtin.json) | The 11 built-in EQ presets, in the API `Preset` shape | Embedded and loaded at start (`BuiltInPresets`) |
| [`spec/compressor-amount.json`](../spec/compressor-amount.json) | Simple compressor: `amount` to the effective parameters (formula, constants, a table for 0..100) | `SimpleCompressor`, tested against every row |
| [`spec/settings.v4.schema.json`](../spec/settings.v4.schema.json) | JSON Schema of `settings.json` as the .NET app writes it (version 4) | Every expected fixture validates against it |
| [`spec/settings.v5.schema.json`](../spec/settings.v5.schema.json) | JSON Schema of `settings.json` as the Rust app writes it (version 5: version 4 plus `chains`) | Not used (Rust: every `expectedV5` fixture validates against it) |
| [`spec/effects.catalog.json`](../spec/effects.catalog.json) | The effect catalog (types, params, ranges, defaults) and the default chains | Not used (effect chains are Rust only; embedded in `legato-core`) |
| [`spec/settings/`](../spec/settings) | Migration fixtures: inputs (v1, v1+eq, v1+names, v2-mic, v2, v3a, v3b, v4, v5, repair, corrupt), the expected v4 output (`expected`, .NET) and the expected v5 output (`expectedV5`, Rust) | `SpecFixtureTests` (`expected`) |
| [`conformance/fixtures/sonar-import.expected.json`](../conformance/fixtures/sonar-import.expected.json) | The Sonar import report for the fixture database | Conformance suite |

**Testing.** Items marked **[conformance]** are checked black-box by the conformance suite (`conformance/`, see its README). The
rest (audio DSP, timing) cannot be observed over HTTP with the fixture devices; the .NET unit tests cover them, and a second
implementation SHOULD port those tests.

## Contents

1. [Numbers on the wire](#1-numbers-on-the-wire)
2. [Faders, effective gain and ChatMix](#2-faders-effective-gain-and-chatmix)
3. [Meters](#3-meters)
4. [Gain changes and the audio path](#4-gain-changes-and-the-audio-path)
5. [EQ](#5-eq)
6. [Built-in presets](#6-built-in-presets)
7. [Mic processing](#7-mic-processing)
8. [User presets and presets.json](#8-user-presets-and-presetsjson)
9. [Sonar import](#9-sonar-import)
10. [Settings file](#10-settings-file)
11. [Device selection](#11-device-selection)
12. [State version and events](#12-state-version-and-events)
13. [Request bodies and problem codes](#13-request-bodies-and-problem-codes)
14. [Process: options, single instance, exit codes](#14-process-options-single-instance-exit-codes)
15. [Changes made to the .NET implementation for this spec](#15-changes-made-to-the-net-implementation-for-this-spec)
16. [Not specified](#16-not-specified)
17. [Effect chains](#17-effect-chains)

## 1. Numbers on the wire

Every derived number the server reports is computed in IEEE-754 binary64 (`double`) from the stored values (never from a
single-precision audio-thread copy), then rounded with one rule:

> `round(x, d) = round_half_away_from_zero(x * 10^d) / 10^d`, all in binary64.

This is .NET's `Math.Round(x, d, MidpointRounding.AwayFromZero)` and Rust's `(x * p).round() / p`. It is **not** banker's
rounding (.NET's default), so `round(0.125, 2) = 0.13` and `round(2.5, 0) = 3`. **[conformance]**

| Value | Formula | Rounding |
|---|---|---|
| `Fader.gainDb` | `20 log10(g(volume))`, mute ignored; `null` when `g = 0` | 1 decimal |
| `Channel.effective.*Db` | `20 log10(total)`, see [2](#2-faders-effective-gain-and-chatmix); `null` when `total = 0` | 1 decimal |
| `ChatMix.leftLevel`, `rightLevel`, `gameLevel`, `chatLevel` | `100 * amplitude` | 1 decimal |
| Meter levels (`meters` event, `micProcessing.input/output`) | [3](#3-meters) | 3 decimals |
| `micProcessing.*ReductionDb` (meters) | largest reduction in the period, `max(0, x)` | 1 decimal |
| `micProcessing.voiceProbability` | `clamp(p, 0, 1)` | 3 decimals |
| `compressor.effective.*` | [7.3](#73-compressor-amount) | 2 decimals |
| `latencyMs`, `noiseSuppression.latencyMs` | [7.2](#72-stages-and-their-dsp) | 2 decimals |
| `EqResponse.points[].frequency` / `gainDb` | [5.4](#54-response-curve) | 2 / 3 decimals |
| `limits.eq.limiterCeilingDb` | `20 log10(1) = 0` | 2 decimals |
| `EngineStream.driftPpm` | `(correction - 1) * 1e6` | whole number |
| `EngineStream.fillMs` | lowest smoothed ring fill among the playing sources, [4.1](#41-drift-correction) | 1 decimal |

Values the client sent (fader `volume`, EQ values, mic processing parameters, ChatMix `balance`) are stored and returned as
sent, unrounded, after range validation. Settings files are clamped on load (section 10), never rounded.

## 2. Faders, effective gain and ChatMix

**Fader taper.** `g(volume) = (min(volume, 100) / 100)^2` for `volume > 0`, else 0. Square law: 100 = 0 dB, 50 = -12.04 dB, 0 =
silence. Faders never boost above unity. A muted fader has gain 0 but reports `gainDb` of its position. **[conformance]**

**ChatMix amplitudes.** For `balance b` in -1..1 (a non-finite stored value counts as 0): `left = b > 0 ? 1 - b : 1`,
`right = b < 0 ? 1 + b : 1`. Linear in amplitude, exactly 0 at the ends, the favoured side always 1. Only the monitoring mix,
only the two channels of the pair. **[conformance]**

**Effective gain** (`Channel.effective`), in binary64 and in this order: **[conformance]**

| Channel | `monitoringDb` from | `streamingDb` from |
|---|---|---|
| game, chat, media, aux | `(g(monitor) * cm(channel)) * g(master.monitor)` | `g(stream) * g(master.stream)` |
| mic | `(g(main) * g(mic.monitor)) * g(master.monitor)` | `(g(main) * g(mic.stream)) * g(master.stream)` |

`cm(channel)` is the ChatMix amplitude of that side when the channel is in the pair, else 1. `g` of a muted fader is 0.

**Display names.** Trimmed; empty means the default (`Game`, `Chat`, `Media`, `Aux`, `Mic`, and `Stream` for the streaming
mix; the monitoring mix is always `Monitoring` and cannot be renamed). At most 40 characters (`limits.nameMaxLength`); longer
names and names with control characters are rejected by the API (400 `validation_failed`).

## 3. Meters

- A meter value is the largest absolute sample (over all channels) since the previous frame, `peak`, mapped to
  `clamp((20 log10(peak) + 60) / 60, 0, 1)`, rounded to 3 decimals; `peak <= 0` or non-finite gives 0. The floor is
  `limits.meterFloorDb` (-60). There is no smoothing, peak hold or decay on the server: each frame is the peak of its own
  period, and a UI that wants ballistics draws them itself.
- Frames go out at `limits.meterRateHz` (25 Hz, every 40 ms) to subscribers that asked for meters, only while at least one
  exists, and also when every level is 0: a UI decays its bars to zero and checks that the engine is alive on these
  frames, so silence is not a reason to stop. A meter frame carries the current state version and never changes it.
  (Before: one all-zero frame, then none until audio returned; a client that connected during silence got no frame at
  all.)
- Measuring points: `game`, `chat`, `media`, `aux` = the captured input before EQ and faders; `mic` = the raw mic before
  processing; `monitoring`, `streaming` = the mix output after the master fader and the final clip; `micOut` = the Mic cable
  output after processing and the main fader. `micProcessing.input` = after the input gain stage, `output` = end of the chain.
- **Sends** (`sends.<channel>.monitoring` / `.streaming`): what a channel contributes to each mix, after its processing
  (its effect chain, section 17: the EQ with its safety limiter, the mic stages, anything added) and after the channel's own
  fader (ChatMix included), before the master fader. The
  peak is that of the source as the output reads it, times the larger of the old and new gain of the buffer's ramp. This is
  the conventional channel-strip meter: it moves with the fader, so a quiet-looking strip means a quiet contribution.
- **Clip** (`clip.<channel>`): true when, in the period, the channel reached full scale *before* its faders: an input
  sample, or a sample at the end of its effect chain, at or above 0.999 (-0.01 dBFS; a safety limiter holds peaks at its
  0 dBFS ceiling, where float rounding can land a hair below 1.0; with the limiter off the final output clip will cut
  them). The frame reports the flag and clears it; a UI holds it lit.
- `sends` and `clip` are null when an implementation does not measure them (the .NET engine). A UI then shows the input
  level as before.
- The UI's channel strip meter is the monitoring send (the input meter is gone from the strip; the input is still in the
  frame and on the patch bay). A lit cap on top of the strip meter is the pre-fader clip, held for 1.5 s. The mic strip keeps
  the raw mic level (its sends usually sit at 0, sidetone muted) with the clip cap, next to the `micOut` meter on its main
  fader. The scale is the server's: 0..1 over -60..0 dBFS; the bar turns amber from 0.8 (-12 dBFS) and red from 0.93
  (-4.2 dBFS), with a peak tick held 0.9 s.
  (Before: the strip showed the pre-fader input only. Loud material, such as a YouTube video that peaks at -5 to -1 dBFS,
  sat in the amber and red segments whatever the faders did, which read as "far too hot" although the monitoring mix was
  15 dB lower.)
- A slow WebSocket client misses meter frames (a client with 4 or more unsent frames gets none until it catches up); state
  events are never dropped (an overflow of 512 unsent frames closes the socket with 1013).

## 4. Gain changes and the audio path

- Every gain change (faders, mute, ChatMix balance and pair, master) is applied by the engine as a linear ramp from the old to
  the new gain across one audio buffer (the render period, about 10 ms), per frame. The final output is hard-clipped to
  [-1, 1] after the master ramp.
- Render streams pull from per-source rings through a drift-correcting reader: target fill 25 ms on the monitor (Rust engine; the .NET engine keeps 20 ms) and 30 ms for outputs into
  a virtual cable (see [4.1](#41-drift-correction); Rust `--buffer-ms` overrides both), maximum 80 ms, rate
  correction limited to +-0.5 % ([4.1](#41-drift-correction)). `driftPpm` reports that correction, `fillMs` the smoothed
  fill and `driftSettled` whether the controller has locked.
- None of this is observable over HTTP with the fixture devices; it is SHOULD-level guidance for a second engine. The
  observable contract is the state (gains, levels), not the sample-exact ramp. Sections 4.2 and 4.3 (glitch handling and
  diagnostics) describe the Rust engine; the .NET engine reports null for their fields.

### 4.1 Drift correction

Each capture source runs on its own clock (a VAC cable on the system timer, a USB mic on its crystal) and each render
device on another, so every (source, output) pair has a ring whose fill drifts by the clock offset, typically 10 to 1000
ppm. The reader resamples by `nominal ratio * correction` and steers `correction` so the fill stays at the target. The
Rust engine's controller (`rust/crates/legato-engine/src/dsp/drift.rs`, tuned against the clock simulation in
`tests/drift_sim.rs`):

- **Fill measurement.** The raw ring fill jumps by a whole capture packet (10 ms) depending on whether the packet arrived
  just before or just after the render wake-up, and that phase walks slowly with the drift itself, so no low-pass removes
  it: a controller fed the raw fill wanders by hundreds of ppm. The producer stamps each write with its wake-up time; the
  reader measures `fill = written_at_stamp - read + (now - stamp_time) * rate` (the extrapolation clamped to 1.5
  packets) and primes the ring so that this measured fill starts at the target. A running median of 7 measurements then
  removes late wake-ups.
- **Controller.** The plant is an integrator (`d fill/dt = rate * (drift - correction)`), so a PI controller makes it a
  second-order loop with natural frequency `w` and damping 0.7: `kp = 2 * 0.7 * w / rate`, `ki = w^2 / rate` per frame of
  fill error, on the fill low-passed with a pole at `3 w`. The bandwidth is scheduled: `w = 1.5 rad/s` for the first second
  after (re)priming, then `1.5 / t` (a growing averaging window, the shape of recursive least squares) down to `0.05 rad/s`
  for tracking. A filtered fill error above half the target re-enters acquisition. The integral term (the drift estimate,
  limited to +-0.3 %) is kept when an idle source re-primes and cleared when the output stream restarts.
- **No wow.** The correction moves at most 2000 ppm per second (3.5 cents per second); while that limit holds it, the
  integral is frozen (anti-windup).
- **Virtual-cable outputs.** The streaming mix and the mic cable render into VAC lines. Live traces (`tests/data`, this
  machine, 45 s) show VAC capture and render events arriving in bursts: the raw fill of a VAC-to-VAC ring swings 30 ms
  peak to peak within 200 ms, and VAC's own clock wanders by 1 to 2 ms (standard deviation) over seconds. Those readers use
  a 30 ms target (20 ms underruns on the traces) and a gentler acquisition (`w = 0.5 rad/s`, then `0.5 / t`).
- **Settled** (`driftSettled`): 5 s after (re)entering acquisition, with the filtered fill error under 25 % of the target.
- **Simulated results** (60 s runs; producer packets of 3 ms and 10 ms; wake-up jitter half-normal 0.15 ms on both sides
  plus 1 % late wake-ups of up to 2 ms; 20 seeds per case): for +-50, +-200 and +-1000 ppm the correction stays within
  +-20 ppm of the true offset after a median 2.2 to 4.2 s (worst case 3.7 to 9.5 s; the slow cases are jitter excursions
  just past 20 ppm at +-50 ppm), the steady-state error over the last 10 s is at most 14 ppm, the fill never falls below
  8 ms and there are no underruns. The assertions in `tests/drift_sim.rs` hold every case to 5 s on three seeds.
- **Live-trace replays** (`tests/drift_sim.rs`, real producer and consumer timing): a USB mic into the Realtek output
  (two crystals) is within 19 ppm of the long-run offset from 5 s on and within 5 ppm from 10 s on. A VAC line into the
  Realtek output never settles to +-20 ppm because VAC's rate itself wanders (two VAC lines measured -91 and -126 ppm over
  the same 45 s): the median distance to the long-run offset after 10 s is 23 to 71 ppm, with no underruns. VAC into
  VAC has no underruns at the 30 ms target and several at 20 ms.
- **Monitor buffer and latency.** A 120 s live run with a 20 ms monitor target had 4 monitor underruns (3 in one stall):
  VAC's clock wanders by +-100 to 500 ppm and its capture arrives in bursts. The Rust monitor target is now 25 ms. The target fill
  is the latency a source adds on that output, so every ms of buffer is one more ms between a sound and the headphones; the
  trade is fewer dropouts against a longer delay (25 ms is 5 ms more than before; the cable outputs stay at 30 ms).
  `--buffer-ms <10..60>` (Rust only, process option, not a setting) sets the target of every output reader: raise it if the
  monitor still underruns, lower it for less delay. The maximum fill stays 80 ms. Settings schema and API are unchanged.

The .NET engine still uses the older loop (raw fill, a 0.98 one-pole smoother, fixed Kp 0.0026, Ki 8.8e-7): its loop
time constant is about 15 s, it needs about 60 s to settle and it wanders with the packet phase. It reports `fillMs` and
`driftSettled: null`.

### 4.2 Glitches: adaptive target, concealment, crossfades (Rust engine)

What a browser playing into a VAC line looks like from the capture side (`tests/data/vac_media_playing_capture.csv`, 90 s
of VAC Line 3 while Edge plays YouTube, recorded next to a running mixer): packets of 10 ms, but delivery wanders in a
sawtooth of about +-12 ms around the long-run rate (VAC's clock runs at one rate for 10 to 20 s, then corrects by 8 to 17
ms within a second), wake-up gaps of up to 22.5 ms, and the long-run rate itself moved from -412 to +437 ppm between two
recordings minutes apart. Windows also marks capture packets as discontinuities (audio lost before any client gets it)
about once a minute on each line, at different times on different lines and identically for a 20 ms and a 100 ms client
buffer, so they come from VAC / the audio engine, not from a late capture thread. Live, the 25 ms monitor target
underran about once a minute on that source (23 underruns on Media into the headphones and 49 into the stream mix in 26
minutes), and each one was audible as a pop (a hard cut to silence and a hard restart) plus a skip (the restart waited
for a full cushion, then dropped what had piled up).

- **Adaptive target.** Every reader (one per source and output) starts at its output's target (4) and raises it by
  `ADAPT_GROW_MS` = 5 ms on each underrun, up to `ADAPT_MAX_MS` = 60 ms (or the `--buffer-ms` value if that is higher).
  Every `ADAPT_CLEAN_S` = 120 s of playback without an underrun lowers it by 1 ms, back down to the configured target. The
  drop threshold follows: `max(80 ms, target + 50 ms)`. The target is the latency that source adds on that output, so a
  glitchy source buys itself a few ms of delay and earns them back after a quiet half hour; clean sources keep the
  default. On the trace above, a fixed 25 ms target underruns once at 30 s (a 17 ms step); after that the reader runs at
  30 ms with no further underrun. A fixed 40 ms would have avoided the first one too.
- **Underrun concealment.** When the ring runs dry while playing, the reader plays what is left, then the last output
  mirrored in time (so the waveform continues without a step) under a linear fade to silence over `FADE_MS` = 3 ms, then
  silence until the target cushion is back. The restart after an underrun fades in over 3 ms. A first start from idle does
  not fade (the source starts from silence anyway). The gap itself cannot be hidden: the audio did not arrive.
- **Drop crossfade.** When the fill passes the drop threshold, the reader renders the next 3 ms at the old position,
  discards down to the target, and crossfades from the old continuation to the new position over those 3 ms.
- **Interpolation.** The resampler is a 4-point cubic Hermite (Catmull-Rom), exact at the nominal rate (a sample at
  `t = 0` passes through unchanged) and for straight lines. Against linear interpolation it lowers the error of an 8 kHz
  tone resampled 44.1 to 48 kHz from about -19 dB to about -31 dB, and much more at lower frequencies.
- **Rate changes** stay bounded as in 4.1: the correction is limited to +-0.5 % and moves at most 2000 ppm/s.
- **One loop per (source, output) pair.** Each reader follows its own output's device clock; readers share no state, so
  the loops cannot interact. The monitor's readers already resample every source to the headphones' clock; the cable
  outputs must follow their own clocks anyway, so a single master clock would not remove a loop.
- **Not the cause: the audio threads.** The capture and render threads run under MMCSS "Pro Audio", wait on the device
  event (200 ms timeout), and neither lock, allocate nor log on the audio path (gains are atomics, effect chains are
  built off the audio thread and handed over lock-free, meters are atomic maxima; `tests/alloc.rs` checks the allocation side). A larger
  capture buffer does not help: the discontinuities are upstream.
- **Not the cause: the limiter.** Slammed 3.6 dB by Bass Boost on a full-scale 50 Hz tone (old preamp -2) it adds about
  1.3 % distortion (-38 dB), and 0.2 % or less at 80 to 100 Hz; it pumps no faster than its 80 ms release. Bass Boost now
  has a 4 dB preamp cut so it reaches the limiter only with full-scale sub-bass (6).

### 4.3 Glitch diagnostics

- `EngineStream.targetMs`: render streams, the largest current target among the sources that play (1 decimal), else null.
- `EngineStream.deviceGlitches`: since the stream opened, capture packets Windows marked as a data discontinuity (the first
  packet after a start is not counted), or render wake-ups that found the device buffer empty (the first 5 are not
  counted).
- `EngineStatus.recentGlitches`: the last 32 glitches, oldest first: `{ at, stream, kind, channel, count }` with `kind`
  `underrun` / `drop` (a source on an output; `channel` names the source) or `captureDiscontinuity` / `deviceStarved` (a
  device; `channel` null). The engine compares its counters every 250 ms, so `at` has that resolution and `count` says how
  many happened in that moment (drops count events, not frames). A change of the log is an `engine.status` event like any
  other engine change.
- The engine log line every 60 s shows each reader's target: `Media:+412 ppm/u3/d0/fill 31.2 of 35 ms/locked`.
- All three are null in the .NET engine.

## 5. EQ

### 5.1 Parameters and defaults

| Field | Range | Default | Notes |
|---|---|---|---|
| `enabled` | bool | true | false: the channel passes through bit-exact, limiter included |
| `preamp` | -12..12 dB | 0 | a plain gain before the filters |
| `bassBoost` | -12..12 dB | 0 | low shelf, 100 Hz, Q 0.7071 |
| `trebleBoost` | -12..12 dB | 0 | high shelf, 8000 Hz, Q 0.7071 |
| `voiceClarity` | -12..12 dB | 0 | peaking, 3000 Hz, Q 1.0 |
| `limiter` | bool | true (channels), false (mic, always) | safety limiter, ceiling 0 dBFS |
| `bands` | exactly 10 | see below | parametric bands |
| `bands[i].type` | peaking, lowShelf, highShelf, lowPass, highPass, notch | peaking | |
| `bands[i].frequency` | 20..20000 Hz | 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 | per slot |
| `bands[i].gain` | -12..12 dB | 0 | used by peaking and the shelves only |
| `bands[i].q` | 0.1..10 | 1.41 | |
| `bands[i].enabled` | bool | true | |

A new channel EQ is the `flat` preset (`mic-flat` for the mic) with `presetId` set to it. `modified` is true when any value
differs from the linked preset's by 1e-6 or more (booleans and types exactly); false when there is no preset.

### 5.2 Filters (RBJ Audio EQ Cookbook)

Processing order: preamp, bands 0..9 (enabled ones only), bass, treble, voice clarity, limiter. Every section is one biquad
from Robert Bristow-Johnson's cookbook, normalised to `a0 = 1`, run in transposed direct form II in binary64.

Design clamps (applied to every section, so any input gives a stable filter): `f` to [1 Hz, 0.49 fs], `Q` to [0.01, 100],
`gain` to [-48, 48] dB. A peaking or shelf section with exactly 0 dB gain is the identity and is skipped.

```
w0 = 2 pi f / fs     cs = cos w0     alpha = sin w0 / (2 Q)     A = 10^(gain / 40)

peaking:   b = [1 + alpha A, -2 cs, 1 - alpha A]                a = [1 + alpha/A, -2 cs, 1 - alpha/A]
lowShelf:  s = 2 sqrt(A) alpha
           b = [A((A+1) - (A-1)cs + s), 2A((A-1) - (A+1)cs), A((A+1) - (A-1)cs - s)]
           a = [(A+1) + (A-1)cs + s, -2((A-1) + (A+1)cs), (A+1) + (A-1)cs - s]
highShelf: b = [A((A+1) + (A-1)cs + s), -2A((A-1) + (A+1)cs), A((A+1) + (A-1)cs - s)]
           a = [(A+1) - (A-1)cs + s, 2((A-1) - (A+1)cs), (A+1) - (A-1)cs - s]
lowPass:   b = [(1 - cs)/2, 1 - cs, (1 - cs)/2]                  a = [1 + alpha, -2 cs, 1 - alpha]
highPass:  b = [(1 + cs)/2, -(1 + cs), (1 + cs)/2]               a = [1 + alpha, -2 cs, 1 - alpha]
notch:     b = [1, -2 cs, 1]                                     a = [1 + alpha, -2 cs, 1 - alpha]
```

**Q is the cookbook's Q for every type**, including the shelves: shelves use `alpha = sin w0 / (2Q)` (the cookbook's "Q"
form, not its shelf-slope `S` form). So Q 0.7071 on a shelf is the steepest slope without overshoot, and a band's `q` means
the same thing whatever its type. Peaking uses the cookbook's constant-Q definition (bandwidth between the half-gain points).

### 5.3 Limiter, transparency, changes

- Safety limiter (channels only, when `enabled` and `limiter`): per frame, `peak = max |x|` over channels; target gain
  `t = peak > 1 ? 1 / peak : 1`; the envelope drops to `t` at once (instant attack) and otherwise recovers as
  `env += (t - env) * (1 - exp(-1 / (0.08 fs)))` (80 ms), snapping to 1 above 0.999999; then every sample is multiplied by
  `env` and clamped to [-1, 1]. No look-ahead, no latency.
- A flat EQ (all sections identity, preamp 0) MUST be bit-transparent; the limiter does nothing below full scale.
- A change of values designs the new coefficients into a second filter bank, copies the state of matching sections, and
  crossfades linearly from the old to the new output across one buffer. Nothing allocates on the audio thread.

### 5.4 Response curve

`GET /channels/{id}/eq/response?points=N` (N 2..1024, default 128), **[conformance]**:

- `frequency[i] = exp(ln 20 + (ln 20000 - ln 20) * i / (N - 1))`, `i = 0..N-1`, rounded to 2 decimals.
- `gainDb[i] = preamp + sum over the active sections of 10 log10(|N(e^jw)|^2 / |D(e^jw)|^2)` at `w = 2 pi f / 48000`, using
  the design of 5.2 at `fs = 48000` (the frequency before rounding), rounded to 3 decimals. A section whose numerator
  magnitude squared is at most 1e-20 contributes -200 dB (an exact notch zero).
- The global `enabled` switch and the limiter are ignored: the curve shows the configured values.
- The suite allows 0.005 dB per point for libm differences.

## 6. Built-in presets

Normative data: [`spec/presets.builtin.json`](../spec/presets.builtin.json). `GET /presets` MUST list exactly these first, in
this order, with exactly these values, followed by stored presets in creation order. **[conformance]**

| id | name | category | channel hint | values (everything else flat) |
|---|---|---|---|---|
| `flat` | Flat | channel | any | |
| `bass-boost` | Bass Boost | channel | any | bass +6, preamp -4 |
| `bright` | Bright | channel | any | treble +5, band 7 +2 |
| `loudness` | Loudness | channel | any | bass +5, treble +4, preamp -3 |
| `footsteps` | Footsteps | channel | game | bands 1 -4, 2 -3, 6 +3, 7 +5, 8 +2 |
| `voice-clarity` | Voice Clarity | channel | chat | band 0 highPass 80 Hz Q 0.7071, band 3 -2, voice clarity +4 |
| `movie-dialog` | Movie Dialog | channel | media | bands 2 -2, 5 +2, 6 +3, 7 +2, bass +2, preamp -2 |
| `mic-flat` | Flat | mic | mic | (limiter off, like every mic preset) |
| `mic-broadcast` | Broadcast | mic | mic | HP 90 Hz; peak 140 Hz +2 Q1; peak 350 Hz -3 Q1.2; peak 4 kHz +3 Q1; high shelf 10 kHz +2; preamp -2 |
| `mic-warm` | Warm | mic | mic | HP 70 Hz; low shelf 200 Hz +3; peak 5 kHz -2 Q1; preamp -2 |
| `mic-clarity` | Clarity | mic | mic | HP 100 Hz; peak 250 Hz -3 Q1; voice clarity +4; high shelf 8 kHz +1.5; preamp -1 |

The table is a summary; the JSON file wins. Built-in presets cannot be changed or deleted (409 `conflict`).

## 7. Mic processing

### 7.1 Order, defaults, switches

Order (fixed, `order` in the response): `inputGain`, `highPass`, `noiseSuppression`, `gate`, `eq`, `compressor`, `limiter`.
Ranges are `limits.micProcessing`; defaults are those of `spec/settings/empty.expected.json` (`mic.processing`): chain
**off**; input gain 0 dB; high-pass 80 Hz; strength 100; gate -50 dB, hysteresis 6, attack 1 ms, hold 100 ms, release
150 ms, range -60 dB; compressor simple, amount 50 (manual: -18 dB, 3:1, 5 ms, 120 ms, knee 6, makeup 0); limiter -1 dBFS,
50 ms; every stage switch on. `POST /channels/mic/processing/reset` restores those (keeping the global switch) and applies
`mic-flat` to the mic EQ. **[conformance]**

Switching the chain or a stage on or off crossfades linearly between the unprocessed and processed signal over 10 ms
(`fade frames = floor(0.010 * fs)`). With the chain fully off the mic is passed through bit-exact. A stage switched on
starts from reset state. Any non-finite output sample silences that buffer and resets every stage.

### 7.2 Stages and their DSP

Detectors are linked across channels (frame peak = max |x| over channels). One-pole coefficients are
`c(ms) = exp(-1 / (ms * 0.001 * fs))` (0 for `ms <= 0`). `dB -> lin = 10^(dB/20)`; `lin -> dB = 20 log10(max(x, 1e-6))`.
Recursive state below 1e-15 is flushed to 0.

| Stage | Behaviour |
|---|---|
| Input gain | Gain `10^(gainDb/20)`, ramped linearly per frame from the previous buffer's gain across the buffer. |
| High-pass | RBJ high-pass, `Q = 1/sqrt(2)` (2nd-order Butterworth, 12 dB/oct), cutoff clamped to [1 Hz, 0.45 fs]; a new cutoff swaps coefficients at a buffer boundary, keeping state. |
| Noise suppression | RNNoise at 48 kHz in 480-sample frames, input scaled by 32768. Output = dry (delayed to align) + (denoised - dry) * strength/100. Latency 20 ms at 48 kHz (480 collect + 480 model). Other device rates 8000..192000 Hz are resampled with a Kaiser-windowed sinc (beta 8.6, 32 zero crossings, cutoff 0.92 of the lower Nyquist) down and back; added latency = `(down + ceil(up * fs / 48000) + 2) / fs` with `down = ceil(32 / (0.92 * min(1, 48000/fs))) + 1` and `up = ceil(32 / (0.92 * min(1, fs/48000))) + 1`. Reported `latencyMs` (stage and chain) = that total, 2 decimals, only while active (chain 0 otherwise). |
| Gate | Envelope: `env = peak > env ? peak : peak + (env - peak) * c(20 ms)`. Opens when `env >= T`; while open, `env < T - hysteresis` counts down `hold` (`floor(holdMs * 0.001 * fs)` frames) and then closes; between the two thresholds it stays open and re-arms the hold. Gain moves toward 1 (open) or `floor = rangeDb <= -90 ? 0 : 10^(min(0, rangeDb)/20)` (closed) as `g = target + (g - target) * (target > g ? c(attack) : c(release))`. |
| EQ | The channel EQ of section 5 without its limiter (the mic EQ `limiter` is always false). |
| Compressor | Feed-forward, frame-peak detector in dB. Static curve with threshold T, ratio R (>= 1), knee W (>= 0), `d = in - T`: `2d < -W`: out = in; `W > 0 and 2|d| <= W`: out = in + (1/R - 1)(d + W/2)^2 / (2W); else out = T + d/R. Gain change `gc = out - in` is smoothed in dB: `gr = gc < gr ? gc + (gr - gc) c(attack) : gc + (gr - gc) c(release)`; output gain `10^(gr/20) * makeup`, makeup ramped linearly across a buffer. Parameters are the `effective` ones (7.3). |
| Limiter | Ceiling `c = 10^(min(0, ceilingDb)/20)`. Per frame: `g = 1 + (g - 1) * c(release)`, then `g = min(g, peak > c ? c/peak : 1)` (instant attack, no look-ahead), and every sample is clamped to [-c, c]. |

Meter reductions (`gateReductionDb`, `compressorReductionDb`, `limiterReductionDb`) are the largest reduction in dB during the
period, weighted by the stage's crossfade position.

### 7.3 Compressor amount

Normative data: [`spec/compressor-amount.json`](../spec/compressor-amount.json). **[conformance]**

In `mode: "simple"`, with `a = clamp(amount, 0, 100) / 100`:

```
thresholdDb = round(-10 - 25 a, 2)          (-10 .. -35 dBFS)
ratio       = round(1.5 + 4.5 a, 2)         (1.5:1 .. 6:1)
makeupDb    = round(-thresholdDb * (1 - 1/ratio) * 0.5, 2)     using the rounded threshold and ratio
attackMs = 5, releaseMs = 150, kneeDb = 6
```

`makeupDb` is half the gain reduction a 0 dBFS peak gets, so heavier settings stay about as loud. `effective` MUST equal the
file's row for a listed amount, exactly. In `mode: "manual"`, `effective` is the stored manual values, each rounded to 2
decimals. The stored `amount` and manual values are kept whatever the mode, and the audio path uses the `effective` values.

## 8. User presets and presets.json

- Ids: built-in ids as in section 6; user and imported presets get `u-` plus 12 lower-case hex digits (random). Ids are
  opaque to clients.
- Names: trimmed, 1..40 characters, no control characters. At most 500 stored presets (409 `conflict` beyond).
- Category follows `channel`: `mic` makes a mic preset; `null` or an app channel a channel preset. Mic preset values never
  have the EQ limiter on (forced off on create, update and load).
- File: `presets.json` next to `settings.json`, written atomically (temp file, then rename) after every change:

```json
{ "version": 1, "presets": [ { "id": "u-0123456789ab", "name": "Night", "channel": "Media", "source": "User", "sourceId": null,
  "values": { ...same shape as settings.json eq values... } } ] }
```

  `channel` is `null` or a channel name (`Game` .. `Mic`), `source` is `User` or `Sonar`, `sourceId` the Sonar config id of
  an import. Enum names are written as declared and read in any letter case. On load, entries without an id, with a built-in
  id or source, or repeating an earlier id are dropped; names are trimmed and cut to 40; unknown channels become `null`;
  values are normalised like settings (section 10). An unreadable file is copied to `presets.json.corrupt` and treated as
  empty.

## 9. Sonar import

Source: `C:\ProgramData\SteelSeries\GG\apps\sonar\db\database.db` (or `--sonar-db`), copied with its `-wal`/`-shm` files to a
private temp folder and opened read-only; the folder is deleted afterwards. Missing file: 404 `not_found`. Unreadable: 409
`conflict`. Rows are read as `SELECT id, name, vad, data, is_preset FROM configs ORDER BY vad, is_preset, name`, and the
report lists them in that order. **[conformance]**, against
[`sonar-import.expected.json`](../conformance/fixtures/sonar-import.expected.json).

Per row:

1. `is_preset = 1` and not `includeBuiltIn`: counted in `builtInSkipped`, nothing else.
2. Role (`vad`) 1 game, 2 chat, 3 mic, 4 media, 5 aux; anything else: `skipped` `{ name, role, reason }`.
3. `data` that is not a JSON object: `skipped`.
4. Preset limit reached (and not a re-import): `skipped`.
5. Otherwise imported as preset `"Sonar <Role>: <name>"` (`Role` = Game, Chat, Mic, Media, Aux; empty name = `Unnamed`;
   control characters removed; cut to 40 characters), `origin: "sonar"`, `channel` = the role's channel, category mic for
   role 3. A row whose Sonar id was imported before replaces that preset in place (same id, `replaced: true`).

Mapping (from flat values of the category):

| Sonar | EQ value |
|---|---|
| `globalEnableState` (bool) | `enabled` |
| `generalGain` (number) | `preamp`, clamped to -12..12 |
| `bassBoostState` / `trebleBoostState` / `voiceClarityState` `{ enabled, value }` | `bassBoost` / `trebleBoost` / `voiceClarity` = value when enabled is not false, else 0; clamped to -12..12 |
| `parametricEQ.filterN` (N 1..10) | band N-1: `enabled` (not false), `frequency` (default: the slot's), `gain` (default 0), `qFactor` as `q` (default 0.7071), `type`: `peakingEQ` peaking, `lowShelving` lowShelf, `highShelving` highShelf, `lowPass`, `highPass`, `notchFilter` notch (missing: peakingEQ) |
| `parametricEQ.enabled: false` | all ten bands disabled |

Numbers outside a range are clamped. Non-numbers and non-finite numbers are ignored (the default is used).

**`ignoredFields`** (a set; the .NET order is document order): every top-level key other than the six above, as its name;
`parametricEQ.<key>` for a key that is not `enabled` or `filter1`..`filter10` (or a filter that is not an object);
`parametricEQ.filterN.<key>` for a filter key other than `enabled`, `frequency`, `gain`, `qFactor`, `type`; and
`parametricEQ.filterN.type (<type>)` for an unknown filter type (that band is disabled).

**`warnings`**: one per changed value. Each MUST start with the field path and `": "`; the rest is display text:
`<path>: <value> clamped to <min>..<max>.` with `<path>` = `generalGain`, `bassBoostState.value` (etc.) or
`parametricEQ.filterN.<key>`, and `parametricEQ.filterN: unknown filter type '<type>', band disabled.` Numbers are formatted
culture-invariantly. `skipped[].reason` is display text.

## 10. Settings file

### 10.1 Location and writing

- Default path `%APPDATA%\audiomixer\settings.json`; `--settings <path>` / `AUDIOMIXER_SETTINGS` override it.
- Written as UTF-8 JSON (indented), atomically: write `<path>.tmp`, then rename over `<path>`. A write whose content equals
  the file's current content is skipped.
- When: during start-up the loaded and normalised settings are written back (so an old or hand-edited file is stored as
  version 4 at once; the suite allows 5 s after `/health` answers) **[conformance]**; after each change, debounced (0.5 s after the last change)
  **[conformance: within 5 s]**; and on a clean shutdown.
- Before a file written by an older version (its `version` is below 4) is rewritten at start, its original bytes are copied
  once to `<path>.bak-v<old>` (for example `settings.json.bak-v1`). An existing backup is never overwritten, a failed copy
  does not stop the start, and a version 4, missing or unreadable file makes no backup (an unreadable one is kept as
  `.corrupt`, 10.3).

### 10.2 Format (version 4)

The written document is described by [`spec/settings.v4.schema.json`](../spec/settings.v4.schema.json); every property is
always written; [`spec/settings/empty.expected.json`](../spec/settings/empty.expected.json) is the default document.
Conventions: property names camelCase; enum values and enum-keyed dictionary keys as the declared names (`Game`, `Peaking`,
`HighShelf`, `Simple`, `Manual`); `windowsDeviceNames` keys are line numbers as strings. `GET /settings` returns the same
document (API clients treat it as opaque).

### 10.3 Reading and normalisation

A reader MUST accept every earlier format and normalise, by the **fields present** rather than by `version` (version 3 was
written by two builds with different fields):

| Version / build | Has | Missing gets |
|---|---|---|
| 1 | names, faders, master, mic faders, ChatMix balance, devices, appAssignments; `eq` null | flat EQ everywhere, mic `mic-flat`; mic processing defaults with the chain **off**; no device names; re-apply on |
| 1 (EQ build) | + `eq` for some app channels | the rest flat |
| 1 (rename build) | + `windowsDeviceNames`, `reapplyDeviceNames` | |
| 2 (mic build) | + `mic.processing`, no `eq` | flat EQ |
| 2 (merged) | + `eq` (app channels), `mic.processing`, maybe `chatMixLeft/Right` | mic `mic-flat`, rename defaults |
| 3a (rename) | + names | mic `mic-flat` |
| 3b (mic EQ) | + `eq.Mic` | rename defaults |
| 4 | everything | |

Rules, applied to every file (fixtures `repair` and the rest, **[conformance]**):

- Unknown properties are ignored (and not written back). `null` for an object means its defaults. A missing property means
  its default (a band without `frequency` gets its slot's default frequency).
- Property names are matched exactly (camelCase). Enum values and enum-keyed dictionary keys match in any letter case
  (`"game"`, `"manual"`, `"notch"`). An enum given as a number, or any value of the wrong JSON type, makes the whole file
  invalid.
- Numbers are clamped to their ranges (fader volume 0..100, ChatMix -1..1, every EQ and mic processing range); a
  non-finite number gets the default.
- Display names: trimmed; empty, whitespace-only or containing a control character means the default; cut to 40
  characters (then trimmed again).
- `channels`: exactly Game, Chat, Media, Aux (others dropped, missing ones default). `eq`: exactly Game, Chat, Media, Aux,
  Mic (others dropped). Bands: `null` entries dropped, cut to 10, missing ones appended with their slot defaults. The mic EQ
  `limiter` is forced to false. An empty or whitespace `presetId` becomes null; an id that does not exist is kept in the
  file but reported as `presetId: null` (and `modified: false`) by the API.
- ChatMix pair: two different app channels, else Game/Chat.
- `appAssignments`: entries with an empty key or a channel other than Game..Aux dropped; keys compare case-insensitively
  (of two keys differing only in case, the later value wins under the first spelling).
- `windowsDeviceNames`: keys outside 1..64, names that break the Windows name rules (1..32 characters after trimming; see
  API.md "Windows device names") and driver labels such as `Line 3` are dropped; names are trimmed.
- `version` is written as 4 (.NET) or 5 (Rust, 10.4). A file with a higher version is read the same way (unknown fields are lost):
  the .NET app reading a version 5 file keeps the mirrored version 4 fields and drops `chains` (10.4).
- A file that is not valid JSON or has a wrong type is copied byte-for-byte to `<path>.corrupt` (overwriting) and the
  defaults are used (and written, per 10.1). A missing file means the defaults.

### 10.4 Version 5 (effect chains, Rust)

The Rust implementation (capability `effectChains`) writes version 5: the complete version 4 document plus `chains`
([`spec/settings.v5.schema.json`](../spec/settings.v5.schema.json), default document
[`spec/settings/empty.expected.v5.json`](../spec/settings/empty.expected.v5.json)). **[conformance]** (`expectedV5` of every
fixture, and the `v5` case.)

```json
"chains": {
  "Game": { "enabled": true, "stages": [
    { "id": "game-eq", "type": "Eq", "enabled": true, "params": { "presetId": "flat", "preamp": 0, "bassBoost": 0, "trebleBoost": 0, "voiceClarity": 0, "bands": [ ...10 bands, settings shape... ] } },
    { "id": "game-limiter", "type": "Limiter", "enabled": true, "params": { "ceilingDb": 0, "releaseMs": 80 } } ] },
  "Chat": { ... }, "Media": { ... }, "Aux": { ... },
  "Mic": { "enabled": false, "stages": [ { "id": "mic-gain", "type": "Gain", "enabled": true, "params": { "gainDb": 0 } }, ... ] }
}
```

- Keys `Game`..`Mic`; stage `type` is the declared name (`Gain`, `HighPass`, `LowPass`, `Denoiser`, `Gate`, `Expander`, `Eq`,
  `Compressor`, `Limiter`, `DeEsser`, `Saturation`), read in any letter case like every enum. `params` has every param of the
  type: numbers by catalog key, the compressor `mode` as `Simple`/`Manual`, the eq stage's `presetId`, tone values and `bands`
  (the settings band shape of 10.2).
- **Mirror.** The version 4 fields `eq` and `mic.processing` are still written, derived from the chains with the legacy mapping
  of API.md "Legacy endpoints on chains": `eq.<Channel>` is the first eq stage (`values.enabled` = the stage switch,
  `values.limiter` = the channel's first limiter stage is present and on, always false for the mic) or, without one, flat values
  with `enabled: false` and `presetId: null`; `mic.processing` is the mic chain switch and the first stage of each legacy type
  (a missing stage: its defaults with `enabled: false`). A version 5 reader ignores them whenever `chains` has the channel.
- **Reading** (by the fields present, as 10.3): a channel in `chains` takes its chain from there; a channel missing from
  `chains` (and every channel of a file without `chains`, which is every file of version 4 or older) gets the chain migrated from
  its version 4 fields (17.4). Within a chain: a stage of an unknown type, a type not allowed on the channel or a second stage of
  a singleton type is dropped; stages beyond 16 are dropped; an `id` that is missing, not 1..64 characters of `A-Z a-z 0-9 - _`
  or repeated in the chain is replaced by `<channel>-<type>` (lower case), or `<channel>-<type>-<n>` with the smallest free
  `n >= 2`; unknown params are ignored, missing ones get the catalog default, numbers are clamped to the catalog range
  (non-finite: the default), the eq stage's values are normalised as EQ values (10.3) and its `limiter` is not stored. A value
  of the wrong JSON type makes the whole file invalid, as everywhere.
- **Downgrade.** The .NET app (version 4) reading a version 5 file ignores `chains` (unknown property) and uses the mirrored
  fields, so it sounds as close as its fixed chains allow; it then rewrites the file as version 4, without `chains` and without
  a backup (its backup rule only covers versions below 4). Starting the Rust app on that file again migrates the version 4
  fields to the default chain shapes, so stages added, removed or reordered meanwhile are lost. The `v5` fixture's `expected` is
  what .NET writes for a version 5 file.
- A file of version 4 or older is backed up once as `settings.json.bak-v<old>` before the Rust app rewrites it as version 5
  (10.1).

## 11. Device selection

The monitoring output and the mic are chosen from the real (non-virtual-cable, active) devices, sorted by name. Resolution
order: the saved id (case-insensitive), the saved name (case-insensitive), the saved name ignoring Windows' instance prefix
(`"Headphones (2- Arctis)"` matches `"Headphones (Arctis)"`: the pattern `\(\s*\d+\s*-\s*` is replaced by `(`), the Windows
default device, the first device. A new settings file saves neither (both null), so the Windows default is used until the
user picks a device; picking one stores its id and name. **[conformance]** (id, name and default steps).

## 12. State version and events

- The version is a 64-bit counter that starts at **0 in each process** (the first published state is the baseline, not a
  change). It is not persisted: clients MUST NOT compare versions across a restart (a new snapshot replaces everything).
- After every change the server diffs the state section by section, in this order: channels game, chat, media, aux, mic;
  master; chatMix; devices; sessions; engine; eq game, chat, media, aux, mic; presets; micProcessing; deviceNames; with
  effect chains also chains game, chat, media, aux, mic (`chain.updated`). Each
  section whose serialised JSON changed produces one delta event with version + 1, in that order. A section that did not
  change produces nothing, so a request that changes nothing does not change the version.
- `X-State-Version` on a 2xx response and `Health.version` are the version after the request's own deltas. The `snapshot`
  carries the version it reflects; the first delta after it is exactly that + 1. `meters` frames carry the current version.
- The engine section is re-checked about once per second, app sessions every 2 s while a WebSocket client is connected (see
  API.md), so those deltas can appear without a request.

## 13. Request bodies and problem codes

Request bodies are matched exactly **[conformance]**:

- Property names are case-sensitive camelCase; an unknown property (including a wrong-case one) is 400 `bad_request`.
- A property may appear only once per object (400 `bad_request` otherwise).
- Numbers MUST be JSON numbers (`"10"` is a wrong type); booleans JSON booleans.
- Enum values are case-sensitive lower-camelCase strings (`"peaking"`, not `"Peaking"`, never `2`).

The rule for the two 400 codes:

- **`bad_request`**: the request cannot be read as the documented shape. Empty body, `null`, malformed JSON, a non-object
  where an object is expected, a wrong JSON type, an unknown or repeated property, an unknown enum value (in the body or the
  query, e.g. `?channel=stream`), a malformed path or query value (`/sessions/abc`, `?points=abc`), a WebSocket route without
  an upgrade. No `errors` member.
- **`validation_failed`**: the request has the right shape, but a value is not allowed: out of range, a required field
  missing or `null`, an empty string where text is required, a known enum value that is not allowed there (`mic` as a ChatMix
  side), a disallowed combination, or a name that breaks the name rules (also when the name is derived, as in a rename
  without `name`). Always has `errors`, a map from field path (`monitoring.volume`, `bands[0].gain`, `document`) to messages.

The full list of codes is in [API.md "Errors"](API.md#errors).

## 14. Process: options, single instance, exit codes

Options (precedence low to high: `appsettings.json`, `AUDIOMIXER_*` environment variables, command line): `--port`
(default 47800), `--settings`, `--token`, `--no-browser`, `--no-audio`, `--fake-routing`, `--buffer-ms` (Rust engine only: drift-reader target fill in ms, 10 to 60, see 4.1; invalid values exit 2), and the dev/test flags
`--fixture-devices`, `--fixture-silent`, `--no-rename-helper`, `--sonar-db` (conformance/README.md) and `--allow-rename-helper` (lets a `--no-audio`
or `--fake-routing` instance use the rename helper, which those flags otherwise disable). Environment booleans are on for any
non-empty value except `0`.

**Order at start**: (1) validate options; (2) the single-instance check; (3) start the engine and the server.

**Exit codes** **[conformance]**:

| Code | When | Output |
|---|---|---|
| 0 | Normal shutdown. Or another audiomixer already serves the port: the new process hands over and exits at once, without opening any audio stream. | stdout: `audiomixer is already running at http://127.0.0.1:<port>/`, plus ` - opening it` when it opens the browser on the running instance (not with `--no-browser`). Nothing else. |
| 1 | The port is held by a program that is not audiomixer. | stderr: `audiomixer cannot start: port <port> is in use by another program. Free it, or pick another port with --port <number>.` |
| 2 | Invalid options: `--port` not an integer in 1..65535, `--buffer-ms` outside 10..60, or a `--token` / `AUDIOMIXER_TOKEN` override that is not 16..200 characters of `A-Z a-z 0-9 - _`. Checked first, so this wins over 0 and 1. | stderr: one line starting `audiomixer cannot start: `. The rejected token is never printed. |

**Single instance** (one per port): take the per-user named mutex `Local\audiomixer-<port>`; probe
`GET http://127.0.0.1:<port>/api/v1/health` (2 s timeout): a 200 whose JSON object has `status`, `version`, `backend` and
`uptimeSeconds` is audiomixer, so exit 0. If the mutex was held by another process, retry the probe 6 times at 500 ms; then
exit 0 if the port is free (the peer is still starting) or 1 if it is not. If the mutex was ours: start if the port is free,
else exit 1. Different ports are independent.

**Token**: without an override, 32 random bytes from the OS CSPRNG, base64url without padding (43 characters). Logs show only
the first 4 characters and the length.

## 15. Changes made to the .NET implementation for this spec

Behaviour that was accidental and was changed so the spec could pick the right behaviour:

| Change | Why |
|---|---|
| Reported numbers use round-half-away-from-zero and binary64 (fader `gainDb`, effective dB, ChatMix levels, meters, compressor effective, latency, EQ response). Before: banker's rounding of single-precision values. | Banker's rounding and float32 intermediates are .NET accidents a Rust port would not reproduce at midpoints. |
| Simple compressor mapping computed in binary64; makeup from the rounded threshold and ratio. | Same; the published parameters are now self-consistent. |
| Built-in presets loaded from `spec/presets.builtin.json`. | One source of truth for the UI, the conformance suite and every engine. |
| Request bodies are matched exactly: case-sensitive property names and enum values, no numbers in strings, no repeated properties. Before: ASP.NET's web defaults accepted `"Monitoring"`, `"Peaking"`, `"50"` and silently kept the last duplicate. | Typos must fail loudly (API.md promises it), and serde-style parsers reject these anyway. |
| `PUT /settings` with `document` of a wrong JSON type is `bad_request` (was `validation_failed`); `GET /presets?channel=<unknown>` is `bad_request` (was `validation_failed`); a rename whose derived name is invalid, or a name the helper rejects, is `validation_failed` with `errors.name` (was `bad_request`). | One rule for the two 400 codes (section 13). |
| Bass Boost's preamp is -4 dB (was -2). The low shelf adds up to +6 dB, so with -2 a loud bass line went 2 to 4 dB over full scale and rode the safety limiter; now a tone at -3 dBFS never reaches it, and only full-scale content below about 60 Hz does (4.2). A channel that had the old preset applied keeps its stored values and shows "modified" until the preset is applied again. | Boosts should not slam the limiter. |
| Meter frames keep coming at 25 Hz during silence. Before: one all-zero frame, then none until audio returned (and none at all for a client that subscribed during silence). | The UI decays its bars and checks liveness on meter frames. |
| Invalid `--port` / `--token` exit with code 2 and one line on stderr. Before: an unhandled exception and a crash code. The "already running" line no longer contains a mojibake character. | Exit codes were unspecified and the crash dumped a stack trace. |
| The settings file is rewritten at start (when its normalised form differs). Before: only after the first change. | A migrated file is persisted in the current format at once. |
| A new settings file has no preferred devices (was the author's "Headphones (2- Arctis Nova 7 Gen 2)" and "Microphone (3- HyperX SoloCast)"). | Hardware-specific defaults; existing files keep their saved devices. |
| Display names are normalised on load (trim, defaults for empty or control characters, 40 characters); `appAssignments` keep app channels only and no longer fail on keys differing only in case; a band without `frequency` gets its slot's default (was 1000 Hz); enum numbers in the file make it invalid (were accepted). | A hand-edited file could carry values the API rejects or crash the load. |
| Sonar warnings format numbers culture-invariantly. | `2,5` on a German system. |
| A file from an older version is backed up once to `settings.json.bak-v<old>` before the start-up rewrite (10.1). | The rewrite at start replaces the user's original file; a backup lets them go back to an older build. |

## 16. Not specified

These are deliberately left to the implementation (the UI and the suite do not depend on them):

- `title`, `detail` and every `errors` message text, `skipped[].reason`, the text after the path in Sonar `warnings`,
  `noiseSuppression.status`, `deviceRenameError` and `EngineStatus.problems` texts (display only).
- Log output, except that the token is never logged in full.
- Sample-exact DSP output (section 4, 7.2): the formulas are the reference; a second engine SHOULD match them and port the
  .NET DSP tests, but the suite cannot check audio.
- The exact debounce of settings writes (0.5 s in .NET); only "within 5 s" is tested.
- The order of `ignoredFields` (a set).
- The random part of new stage ids (`<channel>-<type>-<6 hex>`); clients treat stage ids as opaque.
- Behaviour with a settings file from a newer version than the reader's beyond "read what is known" (10.4 defines the 5 to 4
  downgrade: the .NET app reads the mirrored fields).

## 17. Effect chains

Capability `effectChains` (the Rust implementation only). API shapes and the legacy mapping: [API.md "Effect
chains"](API.md#effect-chains). Normative data: [`spec/effects.catalog.json`](../spec/effects.catalog.json) (types, params,
ranges, defaults, `maxStages`, default chains); `GET /effects` returns its `effects` exactly. **[conformance]**

### 17.1 Running a chain

- A chain runs on a source's captured stereo buffer before the rings to the outputs (the place of the old channel EQ and mic
  chain), in pieces of at most 4096 frames, never allocating. Its own meters are taken before and after every stage.
- **Chain switch.** As 7.1: off and fully faded out, the buffer is untouched (bit-exact); switching crossfades linearly
  between the unprocessed and the processed signal over `floor(0.010 fs)` frames, and a chain coming back from bypass starts
  every stage from reset state.
- **Stage switch.** As 7.1: each stage crossfades between its input and its output over `floor(0.010 fs)` frames; a stage
  switched on starts from reset state. A stage that is off costs nothing.
- **Parameter changes** move targets only (gains ramp, filters swap coefficients at a buffer boundary keeping their state, the
  EQ crossfades its filter banks across one buffer, envelopes keep their state): no rebuild, no click.
- **Structure changes** (another stage list, order or type) build the new chain on the control thread (all buffers allocated
  there), hand it to the audio thread through a lock-free slot, and run it next to the old one, fed the same input, for
  `W = L + floor(0.005 fs)` frames (`L` = the new chain's latency in frames, so the denoiser's frame buffer is full); the output
  stays the old chain's. Then the output crossfades linearly from the old to the new chain over `floor(0.015 fs)` frames
  (`out = old + (new - old) * k / n`), the old chain goes back to the control thread to be freed, and the new one carries on.
  A further structure change waits until the transition in progress has finished (only the newest one is kept). When the two
  chains' latencies differ, the crossfade blends two time-shifted signals for 15 ms; that is smooth but not phase-aligned.
- Any non-finite output sample silences that buffer and resets every stage (7.1). Detectors are linked across channels (frame
  peak = max |x|), one-pole coefficients are `c(ms)`, dB conversions and denormal flushing as 7.2.
- **Latency.** A stage's `latencyMs` is the denoiser's (7.2, at the source's current rate; 20 ms at 48 kHz) and 0 for every
  other type. The chain's `latencyMs` is the sum over stages that run now: chain on, stage on, the source running (for the
  denoiser also a supported rate). 2 decimals.

### 17.2 Stages

`fs` is the source rate; `g`, `c(ms)`, `lin -> dB` as in 7.2.

| Type | Behaviour |
|---|---|
| `gain` | `10^(gainDb/20)`, ramped linearly per frame from the previous buffer's gain across the buffer (7.2 input gain). |
| `highPass` | Butterworth high-pass from RBJ high-pass sections (5.2) at `frequencyHz` clamped to [1 Hz, 0.45 fs]: `slope` 12 = one section with `Q = 1/sqrt(2)`; 24 = two sections with `Q = 0.5411961` and `Q = 1.3065630` (4th-order Butterworth). A slope below 18 counts as 12, otherwise 24. New values swap coefficients at a buffer boundary, keeping the state. |
| `lowPass` | The same with RBJ low-pass sections. |
| `denoiser` | 7.2 noise suppression (RNNoise, strength blend, resampling at rates other than 48 kHz, fixed latency). Works at any position in the chain; one per chain. The mic chain denoises the mono downmix and writes it to both channels (7.2). App channels (stereo) run two suppressors, one per channel, each fed its own channel, so the stereo image is kept; this costs twice the CPU of the mono case (RNNoise is about 1 to 2 % of one core per instance at 48 kHz). `voiceProbability` is the larger of the two. RNNoise's input is limited to +12 dBFS (4x full scale; the dry path is not), because far louder input overflows its band energies. |
| `gate` | 7.2 gate (detector linked across the channels: one gain for both, so a stereo image does not shift). `gateOpen` = the gate state; `gainReductionDb` = `-20 log10(lowest gain in the period)`. |
| `expander` | Detector `env` as the gate's (peak, 20 ms decay). `L = 20 log10(max(env, 1e-6))`; target gain `t = L < T ? max(rangeDb, (L - T)(ratio - 1)) : 0` dB; smoothed in dB as `gdb = t + (gdb - t) * (t > gdb ? c(attack) : c(release))`; output `x * 10^(gdb/20)`. `gateOpen` = `L >= T`; `gainReductionDb` = the largest `-gdb` in the period. |
| `eq` | Section 5 (preamp, bands, shelves, voice clarity) without a limiter, crossfading new values across one buffer. |
| `compressor` | 7.2 compressor with the `effective` parameters of 7.3 (`mode` simple: from `amount`; manual: the manual values). |
| `limiter` | 7.2 limiter (`ceilingDb`, `releaseMs`). With ceiling 0 dB and release 80 ms it is the former EQ safety limiter (5.3). |
| `deEsser` | Split band: `high = HP(x)` (RBJ high-pass, `frequencyHz`, `Q = 1/sqrt(2)`, TDF-II in binary64), `low = x - high`. Detector on the high band's frame peak `p`: `env = p + (env - p) * (p > env ? c(1) : c(50))`. Over the threshold the band is reduced 4:1, at most by `rangeDb`: `R = clamp(0.75 * (20 log10(max(env, 1e-6)) - thresholdDb), 0, rangeDb)`; output `low + high * 10^(-R/20)` (with `R = 0` that is `x` up to rounding). `gainReductionDb` = the largest `R`. |
| `saturation` | `d = 10^(driveDb/20)`; `w = tanh(d x) / tanh(d)` per sample (so a full-scale input stays at full scale and `|w| < 1 / tanh(d) <= 1.32`); tone: a one-pole high-pass of `w` at 3 kHz, `h[n] = a (h[n-1] + w[n] - w[n-1])` with `a = exp(-2 pi 3000 / fs)`, and `w' = w + (10^(toneDb/20) - 1) h` (a first-order tilt: up to `toneDb` above 3 kHz); output `x + (w' - x) * mix/100`. Non-finite input samples count as 0. |

Stage meters (`meters.stages`): `in`/`out` are the peak of the buffer entering and leaving the stage in the period (3), on every
stage that ran; `gainReductionDb` the largest reduction in the period weighted by the stage's crossfade position (7.2), 1
decimal; `voiceProbability` as 7.2; `active` whether the stage processed audio in the period. The server lists every stage of
every chain in every frame (zeros and `active: false` for stages with no data).

### 17.3 Validation

Requests are checked as documented in API.md: shape errors are `bad_request`; then types, ids, params (unknown key, wrong
JSON type, outside the catalog range, an enum value not in `options`, `slope` other than 12 or 24, eq bands as for
`PATCH /eq`) and the stage count are `validation_failed` with field paths (`stages[i].type`, `stages[i].params.<key>`,
`params.bands[2].gain`, `stages`); then `stage_not_allowed` (409); then preset problems (404 unknown, 409 other category).
Nothing changes unless the whole request is valid.

### 17.4 Default chains and migration

Defaults (`defaultChains` in the catalog): mic = `mic-gain` gain, `mic-highpass` highPass, `mic-denoiser` denoiser,
`mic-gate` gate, `mic-eq` eq (`mic-flat`), `mic-compressor` compressor, `mic-limiter` limiter, chain off; game, chat, media,
aux = `<channel>-eq` eq (`flat`), `<channel>-limiter` limiter (ceiling 0 dB, release 80 ms), chain on. Every param not listed is
the catalog default, and every stage is on.

A channel without a stored chain (every file of version 4 or older) migrates from its version 4 values, so it sounds the
same:

- **Mic**: chain switch = `mic.processing.enabled`; the default mic stages with `inputGain.gainDb`, `highPass.frequencyHz`
  (slope 12), `noiseSuppression.strength`, the gate values, the mic EQ (`eq.Mic`: values, `presetId`; stage switch =
  `values.enabled`), the compressor values (mode, amount, manual values) and the limiter values; each stage switch from its
  stage's `enabled`.
- **Game..Aux**: chain on; the eq stage gets `eq.<Channel>` (values, `presetId`; stage switch = `values.enabled`), the limiter
  stage (ceiling 0 dB, release 80 ms) is on when `values.limiter` is true. (The old EQ switch also bypassed its safety limiter;
  now the limiter stage keeps running when the eq stage is off. Below full scale the limiter does nothing, so this only
  matters for clipping input.)

Writing the mirror (10.4) from a migrated chain gives back exactly the version 4 values it came from.
