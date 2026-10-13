---
name: Legato
description: "Audio in harmony: a dense, dark, precise control surface where only live signal glows."
colors:
  ground: "#060A12"
  chrome: "#0A0F1A"
  panel: "#0D1320"
  control: "#111827"
  raised: "#161E2E"
  raised-2: "#1C2536"
  sunken: "#04070D"
  line-solid: "#1F2838"
  text: "#EEF2FF"
  text-2: "#A5B0C6"
  text-3: "#8F9BB3"
  accent: "#3D7BFF"
  accent-strong: "#2F63D9"
  accent-text: "#8FB3FF"
  on-accent: "#FFFFFF"
  ink-game: "#8B5CF6"
  ink-chat: "#38BDF8"
  ink-media: "#EC4899"
  ink-aux: "#FBBF24"
  ink-mic: "#2DD4BF"
  ink-master: "#5B90FF"
  ink-game-text: "#A78BFA"
  ink-media-text: "#F472B6"
  ok: "#34D399"
  warn: "#FBBF24"
  bad: "#FB6B6B"
  focus: "#5B90FF"
  meter-high: "#FBBF24"
  meter-clip: "#FB6B6B"
typography:
  title:
    fontFamily: "Sora, system-ui, Segoe UI, sans-serif"
    fontSize: "28px"
    fontWeight: 600
    lineHeight: 1.15
    letterSpacing: "-0.02em"
  strip-name:
    fontFamily: "Sora, system-ui, Segoe UI, sans-serif"
    fontSize: "16px"
    fontWeight: 600
    lineHeight: 1.45
    letterSpacing: "-0.015em"
  body:
    fontFamily: "Sora, system-ui, Segoe UI, sans-serif"
    fontSize: "13px"
    fontWeight: 400
    lineHeight: 1.45
  control:
    fontFamily: "Sora, system-ui, Segoe UI, sans-serif"
    fontSize: "12px"
    fontWeight: 500
    lineHeight: 1.45
  label:
    fontFamily: "Sora, system-ui, Segoe UI, sans-serif"
    fontSize: "10px"
    fontWeight: 600
    lineHeight: 1.45
    letterSpacing: "0.1em"
  numeral:
    fontFamily: "JetBrains Mono, ui-monospace, Cascadia Mono, Consolas, monospace"
    fontSize: "12px"
    fontWeight: 500
    lineHeight: 1.45
    letterSpacing: "-0.02em"
    fontFeature: "tabular-nums"
  wordmark:
    fontFamily: "Sora, system-ui, Segoe UI, sans-serif"
    fontSize: "23px"
    fontWeight: 300
    lineHeight: 1
    letterSpacing: "-0.01em"
rounded:
  control: "8px"
  chip: "12px"
  panel: "16px"
  pill: "999px"
spacing:
  xs: "4px"
  sm: "8px"
  md: "12px"
  lg: "16px"
  xl: "20px"
components:
  button:
    backgroundColor: "{colors.control}"
    textColor: "{colors.text}"
    rounded: "{rounded.control}"
    height: "32px"
    padding: "0 13px"
  button-hover:
    backgroundColor: "{colors.raised}"
  button-primary:
    backgroundColor: "{colors.accent-strong}"
    textColor: "{colors.on-accent}"
    rounded: "{rounded.control}"
    height: "32px"
    padding: "0 13px"
  button-danger:
    textColor: "{colors.bad}"
    rounded: "{rounded.control}"
    height: "32px"
  mute:
    backgroundColor: "{colors.control}"
    textColor: "{colors.text-2}"
    rounded: "{rounded.control}"
    height: "30px"
  field:
    backgroundColor: "{colors.sunken}"
    textColor: "{colors.text}"
    rounded: "{rounded.control}"
    height: "32px"
    padding: "0 10px"
  view-switch:
    backgroundColor: "{colors.sunken}"
    rounded: "{rounded.chip}"
    padding: "3px"
  view-switch-active:
    textColor: "{colors.text}"
    rounded: "9px"
    height: "32px"
  status-chip:
    backgroundColor: "{colors.panel}"
    textColor: "{colors.text-2}"
    rounded: "{rounded.pill}"
    height: "30px"
    padding: "0 12px"
  app-chip:
    backgroundColor: "{colors.control}"
    textColor: "{colors.text}"
    rounded: "{rounded.pill}"
    height: "28px"
  strip:
    backgroundColor: "{colors.panel}"
    textColor: "{colors.text}"
    rounded: "{rounded.panel}"
    padding: "14px 10px 10px"
  work-panel:
    backgroundColor: "{colors.panel}"
    rounded: "{rounded.panel}"
  patch-node:
    backgroundColor: "{colors.panel}"
    textColor: "{colors.text}"
    rounded: "{rounded.chip}"
    padding: "0 14px"
  patch-canvas:
    backgroundColor: "{colors.chrome}"
    rounded: "{rounded.panel}"
    padding: "14px 18px 18px"
  menu:
    textColor: "{colors.text}"
    rounded: "{rounded.chip}"
    padding: "5px"
---

# Design System: Legato

## Overview

**Creative North Star: "Audio in Harmony"**

Legato is a dense, dark control surface for people who read it from across a desk. It is Brad's own earlier product, brought across as design only: a navy-black graphite ramp, one electric-blue accent, six channel inks, Sora for words and JetBrains Mono for every number. Depth comes from value, never from spread shadow. The one thing allowed to glow is live signal.

The identity is read by colour and by shape together. Each channel keeps its ink everywhere it appears (strip identity line, fader fill, meter, app chip, cable, EQ curve, swatch), so "violet is Game, teal is Mic" is learned once. State is never colour alone: a muted thing is hatched or dashed and says "Muted", simulated routing is a dashed amber outline with an icon and words.

The Routing view applies the same discipline to a patch bay. It does not draw free bezier spaghetti. Cables run in ordered lanes like a transit map: apps are sorted into their channel's lane so app cables never cross, channel nodes sit centred on their lane, and sends tap two vertical mix buses (Monitor bus, Stream bus) drawn once.

**Who it is for, and when.** Gamers and streamers on Windows, in two modes. At a glance, mid-game, often on a second monitor across the desk: is the mic live, is anything muted, is chat over the game, what does the stream hear. Everything that answers those is on the first screen, large, readable without hovering. And setup sessions: routing apps, EQ, the mic chain, Windows names; these are one view or tab away and may be dense. Surface mode is Operate: the tool disappears into the task and the world shows in colour, type, density and the live-signal glow.

**Key Characteristics:**
- Navy-black ramp: depth is value (ground, chrome, panel, control, raised), plus a 1px top bevel on raised things and an inner shadow on recessed ones.
- Glow means live signal and nothing else. Fills and identity lines are flat.
- One accent (#3D7BFF) for selection, focus and the primary action. The spectrum gradient exists only in the ribbon logo.
- Shape is state: hatched fader rail, struck speaker, dashed muted cable, hatched "Mic muted" pill, dashed EQ handle.
- Radii by role: 8px controls, 12px chips and nodes, 16px panels, full pill for app chips and tags.
- Every number is Mono with tabular figures, so levels do not jitter.
- Dark only: the scene is a night room with a game on the main screen.

## Colors

A navy-black graphite ground with one electric-blue accent and six saturated channel inks, each of which follows its channel across every surface.

### Primary
- **Electric Blue** (#3D7BFF, `--accent`): selection wash, the view-switch witness bar, active tab bar, accent washes, drop-target tray border. Fills behind white text use **Deep Electric Blue** (#2F63D9, `--accent-strong`, primary button). Small accent text uses **Pale Electric Blue** (#8FB3FF, `--accent-text`: current menu item, fader value while dragging, active view icon).
- **Focus Blue** (#5B90FF, `--focus`): the focus ring, and also the Master channel ink.

### Secondary (channel inks)
- **Game Violet** (#8B5CF6, `--ink-game`; text tint #A78BFA).
- **Chat Sky** (#38BDF8, `--ink-chat`).
- **Media Pink** (#EC4899, `--ink-media`; text tint #F472B6).
- **Aux Amber** (#FBBF24, `--ink-aux`).
- **Mic Teal** (#2DD4BF, `--ink-mic`): also the on-air pill, open gate state and gain-reduction fill.
- **Master Blue** (#5B90FF, `--ink-master`, also `--ink-streaming` and `--ink-monitoring`): Master strip, the monitor and stream outputs and buses.

Inks are used for identity lines, fills, meters, jacks, cables and swatches. Where an ink is set as small text, the lighter tint is used (Game and Media).

### Neutral
- **Ground** (#060A12): the page.
- **Chrome** (#0A0F1A): top bar, patch-bay canvas, cable halo.
- **Panel** (#0D1320): strips, work panel, nodes, dialogs.
- **Control** (#111827): buttons, mute, EQ and chain buttons, app chips.
- **Raised** (#161E2E) and **Raised 2** (#1C2536): hover and selected segment, scrollbar thumb, glass fallback.
- **Sunken** (#04070D): tracks, inputs, meters, the view-switch trough.
- **Line** (white at 7%), **Line strong** (white at 14%), **Line solid** (#1F2838, where a hairline must be opaque, the grid gaps).
- **Text** #EEF2FF, **Text 2** #A5B0C6, **Text 3** #8F9BB3. Measured on panel (#0D1320): 16.6:1, 8.5:1, 6.6:1.

### State
- **OK** #34D399, **Warn** #FBBF24 (also Aux ink and the meter's near-zero amber), **Bad** #FB6B6B (also meter clip). Destructive actions and muted buttons use a Bad wash (14%) with red text (#FF9A9A or #FFB1B1), never a solid red fill.

### Named Rules
**The Live Signal Rule.** Glow means live signal and nothing else: meters, cables carrying audio (driven by meter level), the on-air mic and open gate, drag and hover targets, the view-switch and tab witness, and focus. Fills and identity lines are flat.

**The One Accent Rule.** Electric blue is selection, focus and the primary action. It is not a decoration. The spectrum gradient (cyan, blue, violet, magenta) appears in the ribbon logo only.

**The Ink Follows Rule.** A channel's ink stays on that channel on every surface. Never reassign an ink to another meaning; never tint a neighbour with it.

## Typography

**UI Font:** Sora (variable, SIL OFL, bundled locally via @fontsource-variable/sora, with system-ui, Segoe UI)
**Number Font:** JetBrains Mono (variable, SIL OFL, bundled locally, with ui-monospace, Cascadia Mono, Consolas)

**Character:** Sora is round and open, readable at distance in a dark room. Mono is reserved for numbers the engine produces (dB, ms, Hz, counts, EQ axis); it is never used for words.

### Hierarchy
- **Title** (600, 28px, 1.15, -0.02em): the Routing view heading. Dialog titles 17px, full-state titles 22px.
- **Strip name** (600, 16px, -0.015em): channel names on strips and inline-rename input; patch channel name 15px.
- **Body** (400, 13px, 1.45): base text, node names (13px, 600 for nodes, 500 for app nodes).
- **Control** (500, 12px): buttons, selects, chips, tabs (13px 500 for tabs and segments), menu hints.
- **Label** (600, 10px, 0.1em, uppercase): labels bound to a control or axis: fader labels, patch column heads, bus tags and send labels, table column heads. Section-style titles on the tray and ChatMix are 11px with the same treatment (see the defect line in Do's and Don'ts).
- **Numeral** (Mono 500, 12px, tabular, -0.02em): fader values and every figure; `.num` class applies it.
- **Wordmark** (300, 23px, lowercase "legato", 20px under 960px, hidden under 760px).
- Scale in use: 10 / 11 / 12 / 13 / 14 / 15 / 16 / 17 / 22 / 23 / 28 px (14px is the full-state body). Root size 13px, line-height 1.45.

### Named Rules
**The Mono Numbers Rule.** Every number the engine produces is Mono with tabular figures; no proportional digits where values move. Words are never Mono.

**The Lowercase Wordmark Rule.** The brand is always written "legato", lowercase, beside the ribbon mark.

## Layout

Dense and aligned: a 20px page margin, 20px between major blocks, 12-14px between strips and panels. The first viewport is a header and one mixer row, nothing else.

- **Top bar** (sticky, 60px, 20px side padding): ribbon logo and lowercase wordmark; the Mixer / Routing view switch; at the right, status chips: engine health (with largest drift correction; opens System), connection (Connected / Reconnecting / Offline / No access; never "Live", which reads as mic live), and a dashed amber "Routing simulated" chip (opens Apps) when `/version` says routing is simulated. The Routing switch appears only when the server reports channels (`showRoutingView`).
- **Banners** sit under the bar only when something is wrong: socket lost (controls pause, view dims to 80% opacity and desaturates, last state stays visible), engine degraded or down (first problem, Details opens System).
- **Mixer view**: the not-routed tray, then Master, the app channels Game, Chat, Media, Aux (strips flex 184px, min 176, no maximum: the app strips share the row, so Mic sits at its end with no dead space), ChatMix under them, then a 12px-wider gap and Mic. Strips line up: everything between the name and the faders sits in one fixed 132px block, so faders, values, mutes and footers share heights. Fader height is `clamp(150px, max(29vh, 100dvh - 720px), 360px)`; fader column 58px (50px under 760px); strip widths derive from it (Master 164px, Mic 226px, channels 158px base).
- **Work panel**: tabs EQ, Mic chain (Effects when the server offers editable chains), Apps, System (tabs hide when the capability is off; System always stays). Beside the mixer only at 2000px and wider (right column 520-640px, sticky at top 80px, scrolls on its own), otherwise below it. Inside, EQ bands are one ruled grid (5 columns, 10 above a 980px container, 2 below 520px); the mic chain is one ruled row per stage in processing order.
- **Fallbacks**: at 1100px and narrower, Master and Mic share the first row and the app channels and ChatMix take the full width under them; ChatMix wraps with its track on its own line. At 960px chips and the wordmark shrink. At 760px and narrower (a mixer snapped to a third of a monitor), strips wrap, faders stay vertical and full height, mute buttons become icon-only with the same accessible name, the top bar wraps and the wordmark hides. Phones are out of scope.
- **Routing view**: a title, one-line help, a patch-bay canvas on the dot-grid chrome ground. Three columns on one canvas, labelled Sources, Channels, Outputs. Canvas minimum 760px (below that it scrolls sideways); source column 200-320px, channel 176-236px, output 184-260px; gutters stop growing past a comfortable cable length (340px app cables, 360px buses), so a very wide window centres the canvas.
  - **Sources**: apps in transit-map lane order (one lane per routable channel in channel order, playing apps first inside a lane, then name, then pid; apps on the Windows default or pinned to another device last), app nodes 40px tall on a 46px pitch with 14px extra between groups. The microphone source node (56px) is aligned to the Mic channel.
  - **Channels**: channel nodes (126px; Mic 152px with a third send) centred on their app group, pushed apart only as far as they must not overlap. Each carries name, app count, meter and one labelled send per mix.
  - **Outputs**: monitor mix, stream mix, mic out (92px). Sends do not fly to outputs one by one: each channel taps a vertical mix bus drawn once, at 34% (Monitor bus) and 66% (Stream bus) of the channel-output gutter. Bus heads read "Monitor bus" and "Stream bus", each tag hanging off the top of its line (the line runs through the tag's left end, so a narrow gutter never puts a tag over the send jacks); the stream bus is a double rail (wider body with a gap cut through it and a double-bordered tag), so the two buses are told apart by shape.
  - **Windows default drop node**: a dashed node, the target for letting an app go.
  - **Cables reflect only API state**; channel to output cables are fixed and never draggable.
- **Spacing rhythm**: 4 / 6 / 8 / 10 / 12 / 14 / 16 / 20 / 24px.

## Elevation & Depth

A value ramp with light on top edges: app < chrome < panel < control < raised. Depth is conveyed by value first; shadows are small and dark.

### Shadow Vocabulary
- **Bevel** (`inset 0 1px 0 rgb(255 255 255 / 0.07)`; strong 0.12): a 1px light on the top edge of every raised thing (strips, buttons, nodes, selected segment).
- **Inset** (`inset 0 1px 2px rgb(0 0 0 / 0.55)`): recessed things: tracks, inputs, meters, view-switch and segmented troughs, patch canvas, mic live box. Pressed buttons also take it.
- **Shadow 1-4** (`0 1px 2px / 0 2px 8px / 0 8px 24px / 0 18px 48px`, black at 0.4 / 0.45 / 0.5 / 0.6): rest (buttons), strips and nodes, full-state card, floating menus, dialogs and notices.
- **Glass** (`rgb(17 24 39 / 0.78)` with `blur(24px) saturate(150%)`): only floating menus and notices; the top bar uses `rgb(10 15 26 / 0.92)` with `blur(16px) saturate(140%)`. Under reduced transparency these become solid (raised, chrome).

### Named Rules
**The Value Not Spread Rule.** Rank is told by surface value and a 1px top bevel. Do not add larger or coloured shadows to raise a surface.

**The Glass Floats Rule.** Glass belongs to what floats over content (menus, notices, the top bar). Panels, strips and nodes are opaque.

## Shapes

Radii by role: 8px for controls (buttons, selects, inputs, mute), 12px for chips and nodes (patch nodes, menus, EQ curve box, status groups), 16px for panels and strips, full pill for app chips, tags, badges and status chips; small details 3-6px (meters 3px, fader cap 5px, inline code 6px). Segmented troughs are 11-12px around 8-9px selections.

Mute and off states change geometry, not just colour: hatched rails (135 degree 2px stripes), dashed outlines and cables, struck speaker icons. Jacks are 18px recessed circles (28px hit area) that light in the channel ink when something is plugged in. Cables are rounded orthogonal or S-curve strokes with a chrome-coloured halo, so a crossing reads as over and under.

## Components

### Buttons
- **Shape:** 8px radius, 32px high (small 26px), 1px line border.
- **Default:** control fill (#111827) with bevel and shadow 1; hover raises to #161E2E with stronger line; active presses 1px with inset.
- **Primary:** #2F63D9 with white text and a strong bevel; hover adds a blue glow (hover target). One per context.
- **Quiet / icon:** transparent, text-2, hover wash white at 4.5-6%; icon button 30px.
- **Danger:** a red wash with red text and a named action; never a solid red button.
- **Disabled:** 42% opacity, no shadow, not-allowed cursor.

### Chips and Tags
- **App chip:** pill, 28px, fill and border mixed from the channel ink (14% and 42%), draggable, with a menu button; dashed border when pinned to another device.
- **Tag / badge / status chip:** pill, 22-30px; status chips carry a status light (OK, warn, bad); simulated is dashed amber with an icon and words.

### Fields
- **Style:** sunken fill, line-strong border, 8px, inset shadow, 32px (28px compact). Number inputs are Mono, right aligned. Range and switch: recessed track, white thumb ringed in the ink; the switch thumb is the one spring (`--ease-spring`).
- **Focus:** the global ring (below).

### Navigation
- **View switch:** a sunken trough with 32px segments; the current view gets an accent wash, accent-text icon and a 2px accent witness bar with glow under it. Tabs: 46px, 2px accent underline with glow on the selected one. Menus: glass, 12px, items 32px.

### Strip
Panel-filled 16px card with a 2px identity line in the channel ink along the top edge (flat), channel icon in the ink, name (double-click, Enter or F2 renames), fixed block, faders. Fader: notched track, 8px recessed rail, flat ink fill, 30x20px graphite cap with an ink tick; dragging adds a soft ink halo. Muted: hatched grey fill and grey tick, value reads "Muted" in Sora, mute button turns to a red wash with a struck speaker and the word. The Mic strip carries a pill: teal "On air" (glowing), "Mic idle" (outline), or a hatched "Mic muted".

### Meter
8px vertical (6px horizontal) sunken bar, scale painted once: channel ink to 80%, amber to 93%, red above; vertical is segmented like LEDs; a peak tick in text colour. A cover in the track colour slides off by transform; the peak is a transformed layer. No repaint per frame.

### Patch node and cable (signature)
Nodes are 12px panel cards with a bevel; channel and output nodes carry the ink identity line (hatched dashes when the output is muted). Cable anatomy: chrome halo, ink body (62% opacity at rest; bus 75-90%), a soft glow whose opacity is the meter level, and travelling dots whose dash offset is the flow. Hover or focus on an app, channel or output lights that cable and both of its ends and dims everything else to 16% (nodes 45%); leaving clears it after 70ms, so sliding from one node to the next does not flash everything back. A muted send or bus is a dashed grey cable (5 6 dash), no light, with its send label "muted" in red text. Output nodes read "Muted" in red.

**Routing by drag.** Drag a jack or the cable itself: a live cable follows the pointer; over a valid channel or the Windows default node the tip snaps magnetically to that node's input jack and the target takes its ink (dashed outline for valid targets, 40% opacity for invalid, a glowing solid outline when hovered). Releasing on a target routes via the API and the cable stays plugged into that target until the API reports the new route (then the real cable glides into place; a failed request retracts it; it lets go after 1.5s at most); releasing on a miss, pressing Escape, or a cancelled pointer retracts the cable to where it was plugged (180ms). The left half of the canvas never counts as a target. Touch drags start from the jack only (the node body scrolls); a second finger is ignored. The cable then reflects only what the API reports.

**Keyboard and screen readers.** Every app node has a route menu button ("Route [app]": Tab, Enter, pick a channel), and the Apps tab lists every app with a route picker, so nothing depends on dragging. Drag results are announced in a live region.

### Work panel
A 16px panel with sticky tabs. EQ: sunken curve box, ink curve with soft glow, 24px handles (selected: filled with halo; band off: dashed grey outline), band grid with ruled gaps. Mic chain: a live signal chain on top, then one settings row per stage. The chain is a sunken tray of nodes in processing order (Mic, Gain, High-pass, Denoiser, Gate, EQ, Compressor, Limiter, Out), one row left to right when the panel is 960px or wider, stacked with the wire running down the left otherwise. Each node carries its stage switch, one live readout and its key setting in words and Mono: Gain shows the level after the trim, High-pass a schematic slope at its cutoff, Denoiser RNNoise's voice estimate and its latency, Gate a pill (teal glowing "Open", dashed "Closed", outline "Idle") with its reduction, EQ the server's curve, Compressor and Limiter a gain-reduction bar that grows from the right with its dB. The wire between nodes is a hairline that lights in Mic teal with the level it carries (the raw mic into Gain, the chain input up to the gate, the chain output after it, the raw mic everywhere when the chain is off) and, while signal flows, dots travel along it. A bypassed stage, or every stage when the chain is off, turns its node dashed and swaps its readout for a straight through-line. Readout text refreshes at most every 120ms, holding the largest value seen; it is plain text (no live region), so screen readers read it on demand. The settings rows keep a title, a "Bypassed" tag and the controls; off rows dim only sliders and the knob dial, never text.

**Effects (editable chains, capability `effectChains`).** The Mic chain tab becomes Effects: a channel switch (like the EQ tab's) and one editor per channel, mic and app channels alike; each strip menu has "Effects…" and the Mic strip's processing button opens it on Mic. The editor is the same live tray in the channel's ink, with fixed In (Mic) and Out caps, then an ordering-hints line and one stage inspector below. The editor lays out as a row only when the panel is 1240px or wider (nodes 150-220px; a chain wider than the panel scrolls sideways inside the tray, thin scrollbar), stacked below that. Names wrap to two lines before they cut off; a footer lets the setting name give way (ellipsis) but never its value. Each node: a grip, the name (a button: Enter selects it, Alt+arrows move it, Delete removes it), the stage switch, its live readout, the key parameter and a ••• menu (Edit, Bypass, Move earlier/later, Duplicate, Remove). The selected node takes the accent outline. A "+" (24px circle on the wire, quiet until the tray is hovered, always there for keyboard and touch) sits before every node, and a dashed "Add effect" card sits before Out; both open the picker, a glass popover that grows from its "+", grouped by catalog category, each row the effect name, its latency in Mono and one sentence; rows that cannot be added stay in the list in Text 3 with the reason in amber ("Already in this chain", "Only on the mic", "The chain is full"). Drag: a mouse drags the whole card after 4px, touch drags the grip after 8px (the card body scrolls); the lifted card follows 1:1 from where it was grabbed, scales to 1.03 on the Raised surface with shadow 3, the others step aside (transform, 200ms ease-out), a dashed accent slot with a soft glow marks where it lands, the wires fade while it is up, and the tray or the page auto-scrolls near an edge. Drop, Escape and a lost connection all end it; a drop glides everything into place (FLIP, 260ms ease-out), Escape and a lost connection glide it back (the latter with a notice). Every structural edit is optimistic: shown at once, sent as one PUT, rolled back with a notice ("Move Limiter failed … The chain is back as it was") when the server refuses. Remove shows an Undo notice for 8 s (Ctrl+Z works too). Ordering hints are advice with a one-click fix (a line under the tray with a Warn bulb), never a block. The inspector is generated from the catalog schema: a slider per number on its scale (log for Hz and ms) with a reset arrow that appears once the value moved, a segmented choice for enums and few-step numbers (filter slope), the EQ curve and preset for the first EQ stage, the compressor's mode with one Amount knob (manual settings tucked away), and the gate's threshold drawn as a line over the live level into it. Moves, adds and removes are announced in one polite live region.

### Motion
- Press 140ms (`--ease-out`), hover and colour 140ms (`--ease-standard`), switch 200ms, menus 150ms in / 100ms out and dialogs 200ms with `@starting-style`, notices rise 8px in 200ms.
- Rows and cables glide 260ms on `--ease-in-out` (`cubic-bezier(0.77, 0, 0.175, 1)`) when they reroute. Effect-chain nodes step aside during a drag in 200ms and settle after an edit in 260ms, both `--ease-out`; keyboard moves do not animate; a new node grows in from 0.94 with `@starting-style`. The spring (`cubic-bezier(0.34, 1.4, 0.5, 1)`) is used on switch thumbs only.
- Fader, knob and EQ handle drags are 1:1 with the pointer, no animation; a click never jumps the cap.
- Meters, cable light and the mic chain wires come from `requestAnimationFrame` loops that write CSS variables (`--level`, `--peak`, `--lvl`, `--flow`) straight to elements, no component re-render at the 25Hz frame rate; bars fall 1.6 full scales per second with a 0.9s peak hold; meter covers move by transform only (compositor). Nothing runs while the tab is hidden or when every meter is at rest.
- Reduced motion: no glides (rows and cables jump), no travelling dots (cables and mic chain wires), no press transforms, menus and dialogs fade only, meters snap without release.

### Interaction rules
- **Contract only.** Every value shown comes from `/api/v1`: dB, gains, ChatMix, EQ curve, limits, capabilities. The UI formats, never computes audio. Cables reflect only API state.
- **Coalesced requests**: at most one request per control in flight, then the latest value. **State** is a snapshot plus versioned deltas; a version gap reconnects.
- **Confirm dialogs** for destructive or Windows-persistent actions (reset all apps, delete preset, reset the mic chain, restore settings); nothing else is modal. Errors appear in a polite bottom-right notice.
- **Capability gating** (pure functions in `gating.ts`): tabs and controls hide or disable by capability; routing needs `appRouting` and a live connection, and says why when blocked.
- **Keyboard**: faders and knobs are sliders (arrows, Shift = 5, Page keys, Home/End, M to mute); EQ handles move with arrows; tabs and menus use arrows, Escape closes menus.
- **Focus ring**: 2px solid #5B90FF, offset 2px, on `:focus-visible` everywhere.
- **Accessibility media queries**: reduced transparency makes glass solid; more contrast raises line (20% / 36%), text-3 becomes #B4BDD0 and cable bodies go full opacity.

### Logo
The Legato ribbon, redrawn as SVG (`Logo.tsx`, `favicon.svg`): one twisted band on a spectrum gradient (#22D3EE, #3B6CFF, #8B5CF6, #E24BD6), a darker back face and a soft halo, 32px beside the lowercase wordmark. It is the only place the gradient appears.

## Do's and Don'ts

### Do:
- **Do** let only live signal glow: meters, audio-carrying cables, the on-air mic, drag and hover targets, the view and tab witness, focus.
- **Do** keep a channel's ink on that channel everywhere, and use the lighter text tint (#A78BFA, #F472B6) when Game or Media ink is small text.
- **Do** tell state by shape as well as colour: hatched rail, struck speaker with the word "Muted", dashed muted cable, hatched "Mic muted", dashed EQ handle, dashed simulated chip.
- **Do** set every engine number in Mono with tabular figures.
- **Do** use 8px for controls, 12px for chips and nodes, 16px for panels, a pill for app chips and tags.
- **Do** keep fills and identity lines flat, and carry depth with the value ramp and the 1px top bevel (inset for recessed things).
- **Do** keep a non-drag route for every drag (route menu per app, Apps tab list) and keep channel to output cables fixed.
- **Do** keep text at AA or better on panel: #EEF2FF 16.6:1, #A5B0C6 8.5:1, #8F9BB3 6.6:1.

### Don't:
- **Don't** put the spectrum gradient anywhere but the ribbon logo.
- **Don't** glow a fill, a strip's identity line or a resting control; glow is not decoration.
- **Don't** draw free bezier cables or let two app cables cross; sort apps into their channel's lane.
- **Don't** merge Monitor and Stream into one control or bus; they are two, told apart by shape (double rail for stream).
- **Don't** use a solid red button; destructive actions are a red wash, red text and a named action.
- **Don't** use glass on panels, strips or nodes; glass floats.
- **Don't** use colour alone for mute, off, simulated or error.
- **Don't** copy Sonar's look.

### Defects carried by the build (recorded, not rules)
The following exist in the build and are not part of the system: the tracked uppercase row titles on the tray and ChatMix (11px, 0.1em), and tracked uppercase labels beyond the control-bound ones listed in Typography. Future surfaces should not inherit them. (The EQ curve, knob arc and selected EQ handle glows and the hardcoded retract curve noted at documentation time were removed after review: those are not live signal, and the retract now uses `--ease-out`.)

## Tech

Vite + TypeScript + Preact + @preact/signals (Tabler icons, stroke 1.5 to 2; no emoji, no glyph icons), built into `src/AudioMixer.App/wwwroot` and committed. All tokens live in `ui/src/styles.css` `:root`. Patch layout is pure geometry in `ui/src/lib/patch.ts`, the meter loop is `lib/meters.ts`, capability gating is `lib/gating.ts`, view state (view, tab, EQ channel; remembered per browser) is `lib/view.ts`. Effect chains: the pure edits, picker gating, ordering hints, parameter scales and inspector layout are `lib/chains.ts`, drag geometry `lib/reorder.ts`, state and the optimistic PUT/rollback `lib/chainstore.ts`. Vitest covers the event reducer, formatting, rename, gating, the effect-chain edits, undo, picker gating, hints, scales, inspector layout, drag geometry and optimistic rollback, the mic chain wire mapping (`lib/micchain.ts`) and the patch layout (lane order, no app-cable crossings, node overlap, bus taps, jack spacing, drop targets, highlight relations). Dev fixtures: `?data=worst|empty|one` (excluded from production builds; writes blocked), and `?chains=mock` (an in-memory effect-chain server with the real catalog; `&stages=16`, `&long=1`, `&bypass=all`, `&fail=409|random`).
