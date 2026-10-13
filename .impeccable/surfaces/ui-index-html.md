---
version: 1
slug: "ui-index-html"
primary_target: "ui/index.html"
related_targets: []
---

Scope: the whole Legato (formerly audiomixer) web UI: the Mixer view (mixer + work panel, IA unchanged) and a new Routing view (patch bay). Visitor mode: Operate.

Audience and job: gamers and streamers glancing at a second monitor mid-game (is the mic live, is chat over the game, what does the stream hear), then setup sessions (routing, EQ, mic chain, Windows names). Every value comes from /api/v1.

Decision process: the brief pins the world: Brad's own earlier product "Legato" (screenshots + Legato design system zip). Pinned decisions beat the roll; the roll (seed adcdc80d, assigned index 3) bound only the open dimension, the routing view's form, and supplied disciplines from the declined challengers. Unattended crew run; one question sent to the boss about view placement.

## Direction contract

THESIS: Legato, "audio in harmony": a dense, dark, precise control surface where only live signal glows. The routing view refuses the patch-bay default of free bezier spaghetti: cables run in ordered lanes like a transit map, apps sorted into their channel's lane so cables never cross, channel sends tapping two vertical mix buses.

OWN-WORLD: Navy-black graphite ramp (#060A12 app, #0A0F1A chrome, #0D1320 panel, #111827 control, #161E2E raised), cool ink #EEF2FF. One brand accent, electric blue #3D7BFF, for selection and focus. Channel inks: Game violet, Chat sky, Media pink, Aux amber, Mic teal, Master blue. Spectrum gradient (cyan, blue, violet, magenta) only in the ribbon logo. Sora for UI, JetBrains Mono for every number. 16px panels with a 1px top bevel, 8px controls, tracked uppercase eyebrows, glow only on live signal and focus.

STORY: The user reads mic state, mutes and levels from across the desk; in Routing they see every app plugged into its channel, every channel tapping the monitor and stream buses, and replug an app by dragging its cable or from its menu.

FIRST VIEWPORT: Header: ribbon mark + "legato" wordmark, Mixer/Routing switch, engine/simulated/connection chips. Mixer view: tray, Master, Game, Chat, Media, Aux, Mic strips with channel-ink fills (flat; only meters and live cables glow) and mono dB, ChatMix under the app channels, work panel right at 2000+ (below that it sits under the mixer: the strips need the width so channel names stay readable). Below 1100 px Master and Mic share the first row and the app channels wrap under them (kept from the previous design: the two strips about you, mic state included, stay at the top where they are read at a glance). Routing view: three columns (Sources, Channels, Outputs) on one canvas; cables carry meter-driven light.

FORM: Legato pinned by the brief; routing form = transit-map lanes (my grounded list position 3), seed adcdc80d. Raises: split-flap concourse (columns never move, only state restyles), cassette j-card (monitor and stream are hard halves: two buses, never one), acetate manual (depth by value only, ply is rank), labanotation (shape is state: a muted send is a dashed cable, never colour alone).

FINISH: unreviewed and undocumented is unfinished; this build ends with the finish review, the verdict, DESIGN.md, and every shipping raster carrying its provenance
