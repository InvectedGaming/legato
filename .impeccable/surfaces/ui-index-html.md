---
version: 1
slug: "ui-index-html"
primary_target: "ui/index.html"
related_targets: []
---

Scope: the whole audiomixer web UI (one screen). Visitor mode: Operate.

Audience and job: gamers and streamers glancing at a second monitor mid-game (is the mic live, is chat over the game, what does the stream hear), then longer setup sessions (routing, EQ, mic chain, Windows names). Every value comes from /api/v1.

Decision process: Brad delegated taste; no interactive answer channel in this crew run, so the assigned direction was built unattended (seed c2cebfc1, assigned index 5). No image generation: code-led.

## Direction contract

THESIS: A console's face buttons as the channel identity system. Game, Chat, Media, Aux and Mic each own one flat, saturated hardware-button colour that follows the channel everywhere it appears (strip cap, meter ink, routed app chips, ChatMix ends, EQ curve). Refuses the category default: grey strips with one neon accent and glowing knobs.

OWN-WORLD: Night-room charcoal with a plum cast (#141318 ground, #1c1b22 panels, #25232d raised), bone text #ecebf1. Channel inks: game green #4fc98e, chat blue #6b9cff, media yellow #f2c94c, aux lavender #b49cff, mic on-air coral #ff7759. Flat colour only, no gradients or glows. Rubik (moulded-plastic softened corners) at one family, tabular figures for every number. Controls 6px radius, panels 10px, app chips full pill.

STORY: The user sees six strips and knows within a second which is loudest, what is muted and whether the mic is live; drags an app chip onto a strip to route it; opens EQ or the mic chain in the work panel without leaving the mixer.

FIRST VIEWPORT: Top bar (wordmark, engine status, connection). Below: tray of unrouted apps. Then the mixer: Master strip, Game, Chat, Media, Aux, gap, Mic; each strip = colour cap + name, routed app chips, Monitor and Stream faders with live meters in the channel ink, mutes, dB readouts, EQ preset button. ChatMix bar spans the four playback strips under them. At 1920 the work panel (EQ / Mic chain / Apps / System tabs) sits right of the mixer; narrower, it sits below.

FORM: Console hardware face-button colour coding (Super Famicom-era controller), candidate 5 of 7 on the grounded list, seed key c2cebfc1. Raises from declined challengers: one-size type discipline (timetable rack: rank by weight and case, three-step scale); one item owns the work area (vertical feed: the panel edits one channel at a time); hard halves (j-card side A/B: Monitor and Stream never share a control); flat colour only (guide map); state by form not hue (emission rail: mute = hatched fill + struck icon, never colour alone).

FINISH: unreviewed and undocumented is unfinished; this build ends with the finish review, the verdict, DESIGN.md, and every shipping raster carrying its provenance
