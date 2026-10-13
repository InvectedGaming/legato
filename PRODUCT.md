# Product

<!-- impeccable:product-schema 1 -->

> Written during the UI redesign (feat/ui). Brad delegated product and taste decisions; facts below come from README.md,
> docs/API.md and the redesign brief. Items marked *(inferred)* were not confirmed by Brad in an interview.

## Platform

web

## Stack

delegated: Vite + TypeScript + Preact, built into `src/AudioMixer.App/wwwroot` and committed. See DESIGN.md.

## Users

- Gamers and streamers on Windows 11 who use Virtual Audio Cable lines as Game / Chat / Media / Aux / Mic / Stream devices.
- Typical scene *(inferred)*: the mixer sits on a second monitor or behind the game; it is read at a glance mid-game
  (is the mic live, is chat drowning the game, is the stream mix hearing what it should) and touched in short bursts.
- Set-up sessions are longer and calmer: routing apps, tuning EQ, setting up the mic chain, renaming devices.

## Product Purpose

A self-hosted replacement for SteelSeries Sonar: per-app routing into channels, two independent mixes (Monitoring to
headphones, Streaming to OBS), ChatMix, per-channel EQ with presets, and a mic processing chain. Success: Brad can
uninstall Sonar and never think about audio while playing or streaming.

## Positioning

Sonar's feature set without SteelSeries GG: local only, no account, no telemetry, a documented plug-and-play API
(`/api/v1`, REST + WebSocket) that any frontend can drive. The UI in this repo is one such frontend.

## Operating Context

- Served by the app itself on `127.0.0.1`; the page receives a per-launch token in `<meta name="audiomixer-token">`.
- State arrives as a WebSocket snapshot plus versioned deltas; meters at 25 Hz.
- Optional rename helper (Windows service) may or may not be installed; capabilities come from `GET /api/v1/version`.
- Windows routing persists per app after the mixer closes; Reset all clears per-app devices set outside the mixer too.

## Capabilities and Constraints

- Channels: game, chat, media, aux (playback) and mic (microphone). Two mixes: monitoring, streaming.
- Every value, range, dB figure, EQ curve and meter comes from the API. The UI holds no audio math.
- Features can be absent (capability flags); the UI must hide or disable them.
- No CDN at runtime; fonts bundled locally.

## Brand Commitments

- The UI is branded **Legato** (Brad's own earlier product name and visual design; only the design carried over, no
  code). Window title and header say Legato; the wordmark is always lowercase "legato". The repo, binaries, API and
  settings keep the name audiomixer.
- Logo: the Legato ribbon (one twisted band, cyan to blue to violet to magenta, on near-black), redrawn as SVG in
  `ui/src/components/Logo.tsx` and `ui/public/favicon.svg`. The spectrum gradient appears only in the logo.
- Brad called Sonar's look "dogshit": do not copy it.

## Evidence on Hand

- No screenshots of real use, no users besides Brad. Do not invent testimonials or metrics.

## Product Principles

1. Glanceable first: mic state, mutes and levels readable from across a desk.
2. The API is the source of truth; the UI renders and commands, never computes.
3. Destructive or Windows-persistent actions (reset all routes, rename devices) are explicit and reversible where the API allows.
4. Missing features degrade quietly (capabilities), failures loudly (engine down, socket lost).

## Accessibility & Inclusion

- Every fader, knob and slider keyboard-operable with ARIA values; visible focus; WCAG AA contrast on the dark theme.
- Respect `prefers-reduced-motion`.
