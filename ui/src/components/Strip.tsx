import type { ComponentChildren } from "preact";
import type { Channel, MasterMix } from "@client";
import { IconAdjustmentsHorizontal, IconAlertTriangle, IconDots, IconRefresh, IconWaveSine } from "@tabler/icons-preact";
import * as cmd from "../lib/commands";
import { db } from "../lib/format";
import { caps, renameState, deviceNames, engine, eqs, interactive, limits, micProcessing, sessions } from "../lib/store";
import { windowsNameEntries } from "../lib/rename";
import { openPanel } from "../lib/view";
import { chainsEnabled } from "../lib/chainstore";
import { AppChip, dropTarget, routableIds } from "./Apps";
import { ChannelIcon } from "./ChannelIcon";
import { InlineName, useRenameTrigger } from "./Controls";
import { DeviceSelect } from "./DeviceSelect";
import { Fader } from "./Fader";
import { Menu, type MenuItem } from "./Menu";
import { Meter } from "./Meter";
import { stripClip, stripLevel } from "../lib/meters";

/** Menu entries for the Windows name of a cable line (helper service). */
function windowsNameItems(target: string, displayName: string): MenuItem[] {
  const line = deviceNames.value?.lines.find((l) => l.target === target);
  if (!line) return [];
  const run = {
    rename: () => cmd.renameDevice(target, {}),
    restore: () => cmd.renameDevice(target, { restore: true }),
    "open-system": () => openPanel("system"),
  };
  return [
    { kind: "separator" },
    ...windowsNameEntries(renameState.value, line, displayName).map((e): MenuItem =>
      e.kind === "note" ? e : { label: e.label, hint: e.hint, disabled: e.disabled, onSelect: run[e.action] },
    ),
  ];
}

function LineNote({ v, id }: { v: Channel["virtualDevice"]; id?: string }) {
  if (!v.mapped) {
    return (
      <p class="strip-line is-warn" title="The virtual cable for this channel was not found or is disabled.">
        <IconAlertTriangle size={14} stroke={2} aria-hidden="true" />
        {v.line ? `Line ${v.line} missing` : "No cable"}
      </p>
    );
  }
  return (
    <p class="strip-line" title={v.appEndpoint ? `In Windows: ${v.appEndpoint}` : undefined}>
      {id && <ChannelIcon id={id} size={14} />}
      {v.line ? `Line ${v.line}` : v.appEndpoint}
      {v.appEndpoint && <span class="sr-only">, shown in Windows as {v.appEndpoint}</span>}
    </p>
  );
}

function EqButton({ id }: { id: Channel["id"] }) {
  const q = eqs.value.find((e) => e.channel === id);
  const enabledCap = id === "mic" ? caps.value?.micEq : caps.value?.eq;
  if (!q || !enabledCap) return null;
  const label = q.presetName ?? "Custom";
  return (
    <button type="button" class="strip-eq" data-off={q.eq.enabled ? undefined : ""} onClick={() => openPanel("eq", id)}>
      <IconAdjustmentsHorizontal size={15} stroke={1.75} aria-hidden="true" />
      <span class="strip-eq-name">{q.eq.enabled ? label : "EQ off"}</span>
      {q.modified && q.eq.enabled && <span class="mod-mark" title="Changed since the preset was applied">edited</span>}
      <span class="sr-only">. Open {id} EQ</span>
    </button>
  );
}

/**
 * Whether the mic reaches apps right now, in words. "On air" only when the server says the mic capture stream is
 * running, the engine is up and the socket is live; muted shows as a hatched pill; anything else is "Mic idle".
 */
function OnAir({ muted }: { muted: boolean }) {
  const e = engine.value;
  const capturing = !!e && e.status !== "down" && e.streams.some((s) => s.target === "mic" && s.direction === "capture" && s.state === "running");
  const state = muted ? "muted" : interactive.value && capturing ? "live" : "idle";
  return (
    <span class="on-air" data-state={state} role="status" title={state === "idle" ? "The mic is not being captured right now" : undefined}>
      {state === "muted" ? "Mic muted" : state === "live" ? "On air" : "Mic idle"}
    </span>
  );
}

export function ChannelStrip({ c }: { c: Channel }) {
  const lim = limits.value!;
  const live = interactive.value;
  const isMic = c.kind === "microphone";
  const routable = routableIds().has(c.id);
  const apps = routable ? sessions.value.filter((s) => s.route === "channel" && s.channel === c.id) : [];
  const [renameReq, rename] = useRenameTrigger();
  const canRename = (caps.value?.channelRename ?? false) && live;
  const mp = micProcessing.value;

  const fx = chainsEnabled.value;
  const items: MenuItem[] = [
    ...(fx ? [{ label: "Effects…", onSelect: () => openPanel("fx", c.id) }, { kind: "separator" } as MenuItem] : []),
    { label: "Rename", onSelect: rename, disabled: !canRename },
    { label: "Reset name", hint: c.defaultName, disabled: !canRename || c.name === c.defaultName, onSelect: () => cmd.renameChannel(c.id, "") },
    ...windowsNameItems(c.id, c.name),
  ];

  const fader = (mix: "main" | "monitoring" | "streaming", label: string, extra?: { meter?: ComponentChildren; hint?: string; hintTitle?: string }) => {
    const f = mix === "main" ? c.main! : c[mix];
    return (
      <Fader
        label={label}
        name={`${c.name}, ${label.toLowerCase()} volume`}
        volume={f.volume}
        muted={f.muted}
        gainDb={f.gainDb}
        min={lim.volumeMin}
        max={lim.volumeMax}
        disabled={!live || !caps.value?.channels}
        onVolume={(v) => cmd.setChannelFader(c.id, mix, v)}
        onMute={(m) => cmd.setChannelMute(c.id, mix, m)}
        meter={extra?.meter}
        hint={extra?.hint === db(f.gainDb) && !f.muted ? undefined : extra?.hint}
        hintTitle={extra?.hintTitle}
      />
    );
  };

  return (
    <section
      class={`strip ${isMic ? "strip-mic" : ""}`}
      style={{ "--ink": `var(--ink-${c.id})` }}
      aria-label={`${c.name} channel`}
      {...(routable && caps.value?.appRouting ? dropTarget(c.id) : {})}
    >
      <header class="strip-cap">
        <InlineName value={c.name} label={`${c.name} channel`} maxLength={lim.nameMaxLength} disabled={!canRename} editRequest={renameReq} onSave={(n) => cmd.renameChannel(c.id, n)} />
        {isMic && c.main && <OnAir muted={c.main.muted} />}
        <Menu class="icon-btn" label={`${c.name} options`} trigger={<IconDots size={18} stroke={2} aria-hidden="true" />} items={items} align="end" />
      </header>
      <div class="strip-top">
      <LineNote v={c.virtualDevice} id={c.id} />

      {isMic && <DeviceSelect kind="input" label="Microphone" />}

      {routable && (
        <div class="strip-apps" role="group" aria-label={`Apps on ${c.name}`} tabIndex={live && caps.value?.appRouting ? undefined : 0 /* chips have no menus while paused: keep the list scrollable by keyboard */}>
          {apps.length === 0 ? <p class="strip-apps-empty">Drop apps here</p> : apps.map((s) => <AppChip key={s.pid} s={s} />)}
        </div>
      )}
      {isMic && mp && caps.value?.micProcessing && (
        <button type="button" class="strip-chain" data-on={mp.enabled ? "" : undefined} onClick={() => (fx ? openPanel("fx", "mic") : openPanel("mic"))}>
          <IconWaveSine size={15} stroke={1.75} aria-hidden="true" />
          <span>{mp.enabled ? "Processing on" : "Processing off"}</span>
          {mp.enabled && mp.latencyMs > 0 && <span class="num strip-chain-ms">{Math.round(mp.latencyMs)} ms</span>}
        </button>
      )}
      </div>

      <div class="strip-faders">
        {isMic ? (
          <Meter source={c.id} clip={(m) => stripClip(m, c.id)} label="Raw microphone level" class="strip-meter" />
        ) : (
          <Meter
            source={(m) => stripLevel(m, c.id)}
            clip={(m) => stripClip(m, c.id)}
            label={`${c.name} level into the monitoring mix, after the fader`}
            class="strip-meter"
          />
        )}
        {isMic && c.main && fader("main", "Mic", { meter: <Meter source="micOut" label="Level sent to apps" />, hint: "to apps", hintTitle: "What apps such as Discord receive" })}
        {fader("monitoring", isMic ? "Sidetone" : "Monitor", { hint: db(c.effective.monitoringDb), hintTitle: "Total gain into the monitoring mix" })}
        {fader("streaming", "Stream", { hint: db(c.effective.streamingDb), hintTitle: "Total gain into the streaming mix" })}
      </div>
      <EqButton id={c.id} />
    </section>
  );
}

export function MasterStrip({ mon, str }: { mon: MasterMix; str: MasterMix }) {
  const lim = limits.value!;
  const live = interactive.value;
  const [renameReq, rename] = useRenameTrigger();
  const canRename = (caps.value?.channelRename ?? false) && live && str.renameable;
  const mf = (m: MasterMix, label: string, meter: "monitoring" | "streaming") => (
    <Fader
      label={label}
      name={`${m.name} master volume`}
      volume={m.fader.volume}
      muted={m.fader.muted}
      gainDb={m.fader.gainDb}
      min={lim.volumeMin}
      max={lim.volumeMax}
      disabled={!live}
      onVolume={(v) => cmd.setMasterFader(m.id, v)}
      onMute={(x) => cmd.setMasterMute(m.id, x)}
      meter={<Meter source={meter} label={`${m.name} output level`} />}
    />
  );
  const items: MenuItem[] = [
    { label: `Rename ${str.name}`, onSelect: rename, disabled: !canRename },
    { label: "Reset name", hint: str.defaultName, disabled: !canRename || str.name === str.defaultName, onSelect: () => cmd.renameStreamMix("") },
    ...windowsNameItems("streaming", str.name),
  ];
  return (
    <section class="strip strip-master" style={{ "--ink": "var(--ink-master)" }} aria-label="Master">
      <header class="strip-cap">
        <h2 class="strip-title">Master</h2>
        <Menu class="icon-btn" label="Master options" trigger={<IconDots size={18} stroke={2} aria-hidden="true" />} items={items} align="end" />
      </header>
      <div class="strip-top">
      <DeviceSelect kind="output" label={`${mon.name} output`} />
      <div class="master-stream">
        <span class="field-label">Stream mix name</span>
        <InlineName value={str.name} label="streaming mix" maxLength={lim.nameMaxLength} disabled={!canRename} editRequest={renameReq} onSave={(n) => cmd.renameStreamMix(n)} />
        {str.virtualDevice && <LineNote v={str.virtualDevice} />}
      </div>
      </div>
      <div class="strip-faders">
        {mf(mon, "Monitor", "monitoring")}
        {mf(str, "Stream", "streaming")}
      </div>
      <button type="button" class="strip-eq" disabled={!live} onClick={() => cmd.refreshDevices()}>
        <IconRefresh size={15} stroke={1.75} aria-hidden="true" />
        <span class="strip-eq-name">Refresh</span>
        <span class="sr-only"> device list</span>
      </button>
    </section>
  );
}
