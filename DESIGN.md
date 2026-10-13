# audiomixer UI design

The web UI served by the app (`ui/` → `src/AudioMixer.App/wwwroot`). Product facts live in [PRODUCT.md](PRODUCT.md);
the API contract in [docs/API.md](docs/API.md). Brad delegated the taste decisions; this file records them.

## Who it is for, and when

Gamers and streamers on Windows. Two modes of use:

- **At a glance, mid-game**, often on a second monitor across the desk: is the mic live, is anything muted, is chat
  drowning the game, does the stream hear what it should. Everything that answers those questions is on the first
  screen, large, and readable without hovering.
- **Setup sessions**: routing apps, EQ, the mic chain, Windows device names. These live one tab away in the work panel
  and may be dense.

Surface mode: Operate. The tool should disappear into the task; the world shows only in type, colour, density and one
signature move.

## Direction: console face buttons

Every channel owns one flat, saturated colour taken from the face buttons of a 90s console controller, and that colour
follows the channel everywhere it appears: the cap on its strip, its live meters, the chips of the apps
routed to it, the ends of the ChatMix track, its EQ curve and handles, its swatch in pickers and tables. You learn
"green is Game, coral is Mic" once and then read the whole screen by colour.

What it refuses: Sonar's grey strips with glowing accents, and the category default of neon-on-black with one accent.

Signature move: **routing by colour**. Apps live inside the strip they are routed to, as chips in that strip's colour;
unrouted apps wait in the "Not routed" tray. Drag a chip onto a strip to route it (the strip lights up in its colour
while you hover), or onto the tray to send it back to the Windows default. Every chip also has a menu with the same
choices, and the Apps tab lists all apps with a route picker per row, so nothing depends on dragging.

Raises taken from the challengers the direction was weighed against (impeccable concept roll `c2cebfc1`):

- one-size type discipline: rank by weight and colour, a short scale (11 / 12 / 13 / 14 / 15 / 17 / 20 px);
- one item owns the work area: the work panel edits one thing at a time (one channel's EQ, the mic chain);
- hard halves: Monitor and Stream are always two separate faders, never one control with a mode;
- flat colour only: no gradients, glows or glass;
- state by form, not by hue: a muted fader turns into a hatched rail with a grey cap, its button inverts to a
  bone-white "Muted" with a struck speaker; a disabled EQ band gets a dashed handle; an unmapped cable gets an icon
  and text. Colour is never the only signal.
- the set level is neutral, the live level is coloured: fader rails fill in a neutral grey, so the 9 px meters in
  the channel ink are the strongest colour in each strip and "what is loud right now" reads first.
- the mic says whether it is live in words: an "On air" coral pill in the Mic strip head, or a hatched "Mic muted"
  pill when the mic's main fader is muted.

## Layout

- **Top bar**: wordmark, engine status chip (healthy / degraded / down, plus the largest drift correction; opens the
  System tab), connection chip (Connected / Reconnecting / Offline / No access; not "Live", which reads as "mic live"),
  and a dashed "Routing simulated" chip when `/version` says `routingSimulated` (a `--no-audio` or `--fake-routing` dev
  instance; opens Apps, whose note says Windows is not changed).
- **Banner** under the bar only when something is wrong: socket lost (controls pause and dim, last state stays
  visible), engine degraded or down (first problem, "Details" opens System).
- **Mixer**: tray, then Master, Game, Chat, Media, Aux, a wider gap, Mic. ChatMix spans the four app channels under
  them. Strip names are 17 px semibold, readable across a desk.
  Each strip: colour cap, name (double-click, Enter or F2 to rename; empty resets), dots menu (rename, reset name,
  rename in Windows and restore, gated by `capabilities.deviceRename`; without it, the reason from `deviceRenameError`
  and a link to System, which shows the two-step install when the helper is missing), a fixed-height block (cable line, routed apps or device pickers), then the
  faders. Strips line up: faders, values, mutes and footers sit at the same height in every strip.
- **Fader column**: label, vertical fader with the meter beside it, the fader's dB, the channel's total gain into that
  mix (only when it differs), mute. Channel strips also show the pre-fader input meter on the left; Master shows each
  mix's output meter; the Mic strip shows the raw mic on the left and the level sent to apps beside the Mic fader.
- **Work panel** (tabs EQ, Mic chain, Apps, System; the mic chain is one ruled row per stage in processing order,
  the EQ bands one ruled grid): right of the mixer at 1560 px and wider (sticky, scrolls on its
  own), under the mixer below that.
- Narrower than 1100 px: Master and Mic share the first row, the app channels and ChatMix take the full width below.
  Narrower than 760 px (a mixer snapped to a third of a monitor): strips wrap, faders stay vertical and full height,
  mute buttons become icon-only with the same accessible name. Phones are out of scope (the app serves 127.0.0.1).

## Tokens

All in `ui/src/styles.css` `:root`. Dark only: the scene is a night room with a game on the main screen.

| Role | Token | Value |
|---|---|---|
| Ground | `--ground` | `#141318` (charcoal with a plum cast) |
| Panel / strip | `--panel` | `#1c1b22` |
| Raised (buttons, menus) | `--raised` | `#26242e` |
| Sunken (tracks, inputs) | `--sunken` | `#0e0d12` |
| Lines | `--line` / `--line-strong` | `#322f3b` / `#4a4656` |
| Text | `--text` / `--text-2` / `--text-3` | `#ecebf1` / `#b4b0c2` / `#8e8a9c` (all AA on panel) |
| Game | `--ink-game` | `#4fc98e` |
| Chat | `--ink-chat` | `#6b9cff` |
| Media | `--ink-media` | `#f2c94c` |
| Aux | `--ink-aux` | `#b49cff` |
| Mic | `--ink-mic` | `#ff7759` (on-air coral) |
| Master / streaming | `--ink-master` | `#ecebf1` |
| States | `--ok` / `--warn` / `--bad` | `#4fc98e` / `#f5a524` / `#ff5c6c` |

- Type: Rubik variable (SIL OFL, bundled locally, Latin + Latin Extended), one family for everything; tabular figures
  (`.num`) on every number. Its softened corners echo moulded plastic without being a costume.
- Shape: controls 6 px, strips and panels 10 px, app chips and tags full pill. Menus 8 px, dialogs 12 px.
- Icons: Tabler (stroke 1.75, 2 for small glyphs). No emoji, no unicode glyphs as icons.
- Depth: strips are flat on the ground with a 1 px line; only floating layers (menus, dialogs, notices) cast shadows.
- Focus: 2 px white outline, 2 px offset, on `:focus-visible` everywhere.

## Motion

Motion only says that something changed. Curve `--ease-out: cubic-bezier(0.23, 1, 0.32, 1)`.

- Fader, knob and EQ handle drags: no animation; the control follows the pointer 1:1 from where it was grabbed (the cap
  never jumps to the click, so a stray click cannot blast a channel). Shift drags fine.
- Press feedback `scale(0.97)` 120 ms on buttons; switch thumb 150 ms; menus grow from their trigger in 150 ms
  (`@starting-style`, exit 100 ms); dialogs 200 ms; notices rise 8 px in 200 ms.
- Tab switches and keyboard actions are instant.
- Meters: one `requestAnimationFrame` loop writes CSS variables on the meter elements directly (no component renders at
  25 Hz); bars fall at 1.6 full-scales/s between frames with a 0.9 s peak tick; the loop stops when everything is at
  zero.
- `prefers-reduced-motion`: no transforms (fades only), meters snap without release, skeleton stops pulsing.

## Interaction rules

- **Contract only.** Every value shown is the server's: dB, total gain, ChatMix levels, EQ curve (`GET .../eq/response`),
  compressor settings in use, latency, drift, health. Ranges come from `GET /version` `limits`; features from
  `capabilities` (tabs and controls hide or disable). The UI does display formatting only.
- Continuous controls send at most one request per control at a time and then the latest value
  (`ui/src/lib/api.ts`, `createLatest`). The control shows its local value while dragging and until the server echoes it.
- State: snapshot + versioned deltas; a version gap closes the socket and reconnects for a fresh snapshot; unknown
  event types are ignored but still count towards the version (`ui/src/lib/sync.ts`, unit-tested).
- Errors: the problem's `detail` plus field errors in a notice (bottom right, polite live region).
- Destructive or Windows-persistent actions confirm in a dialog: reset all apps, delete preset, reset the mic chain,
  restore settings. Renaming a preset and the Sonar import report also use dialogs. Nothing else is modal.
- Keyboard: every fader and knob is a `role=slider` with arrows (Shift = 5), Page keys, Home/End and `M` to mute;
  EQ handles move with the arrow keys; tabs use arrow keys; menus use arrows/Home/End and close on Escape.

## Tech

- **Vite + TypeScript + Preact + @preact/signals.** Preact keeps the bundle small (about 100 kB of JS including icons)
  with the React model; signals let each state section (`channels`, `sessions`, `engine`, ...) re-render only its own
  components, because `applyEvent` keeps untouched sections by reference. Meters bypass rendering entirely.
- Types and the REST client come from `clients/ts` (generated from `api/openapi.json`, resolved through a Vite alias),
  so a contract change shows up as a type error.
- Build: `npm run build` writes hashed assets into `src/AudioMixer.App/wwwroot`, and the built files are committed, so
  `dotnet run` needs no Node. `scripts/build-ui.ps1` (npm ci, typecheck, tests, build) or
  `dotnet build -p:BuildUi=true` rebuilds them. Builds are reproducible (same hashes from the same lockfile).
- Tests: `npm test` (Vitest) covers the event reducer, the request coalescer, problem formatting and number
  formatting; `npm run typecheck` runs `tsc`. The .NET suite checks that served assets never contain the token.
- Dev: `npm run dev` proxies `/api` to a dev mixer and injects `AUDIOMIXER_TOKEN`; `?data=worst|empty|one` and
  `&link=...` show dev-only fixtures (`ui/src/dev/fixtures.ts`, excluded from production builds; writes are blocked).
