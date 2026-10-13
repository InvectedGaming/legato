import { useState } from "preact/hooks";
import type { ChannelId, EqParameters, Preset, components } from "@client";
import { IconArrowBackUp, IconDeviceFloppy, IconDots, IconFileImport } from "@tabler/icons-preact";
import * as cmd from "../lib/commands";
import { db, hz } from "../lib/format";
import { caps, channelName, eqs, interactive, limits, presets } from "../lib/store";
import { eqChannel } from "../lib/view";
import { inkOf } from "./Apps";
import { Switch } from "./Controls";
import { Dialog } from "./Dialog";
import { EqCurve } from "./EqCurve";
import { Menu } from "./Menu";

type Report = components["schemas"]["SonarImportReport"];
const BAND_TYPES: { id: EqParameters["bands"][number]["type"]; label: string }[] = [
  { id: "peaking", label: "Peak" },
  { id: "lowShelf", label: "Low shelf" },
  { id: "highShelf", label: "High shelf" },
  { id: "lowPass", label: "Low pass" },
  { id: "highPass", label: "High pass" },
  { id: "notch", label: "Notch" },
];
const GAIN_TYPES = new Set(["peaking", "lowShelf", "highShelf"]);

function ToneSlider({ id, k, label, hint, value, disabled }: {
  id: ChannelId;
  k: "preamp" | "bassBoost" | "trebleBoost" | "voiceClarity";
  label: string;
  hint: string;
  value: number;
  disabled: boolean;
}) {
  const r = limits.value!.eq;
  const [local, setLocal] = useState<number | null>(null);
  const v = local ?? value;
  return (
    <label class="tone">
      <span class="tone-head">
        <span class="field-label">{label}</span>
        <span class="tone-value num">{db(v)}</span>
      </span>
      <input
        type="range"
        class="range"
        min={r.toneMin}
        max={r.toneMax}
        step={0.5}
        value={v}
        disabled={disabled}
        aria-valuetext={db(v)}
        onInput={(e) => {
          const x = Number((e.currentTarget as HTMLInputElement).value);
          setLocal(x);
          cmd.patchEqLatest(id, k, { [k]: x }).then(() => setTimeout(() => setLocal(null), 300));
        }}
      />
      <span class="field-hint">{hint}</span>
    </label>
  );
}

function NumberCell({ value, min, max, step, label, onCommit, disabled, unit }: {
  value: number;
  min: number;
  max: number;
  step: number;
  label: string;
  unit: string;
  onCommit: (v: number) => void;
  disabled?: boolean;
}) {
  return (
    <span class="numcell">
      <input
        type="number"
        class="input input-num num"
        key={value}
        defaultValue={String(value)}
        min={min}
        max={max}
        step={step}
        disabled={disabled}
        aria-label={label}
        onChange={(e) => {
          const el = e.currentTarget as HTMLInputElement;
          const x = Number(el.value);
          if (el.value === "" || !Number.isFinite(x)) {
            el.value = String(value);
            return;
          }
          onCommit(x); // out-of-range values go to the server, which answers with validation_failed and the field
        }}
      />
      <span class="numcell-unit">{unit}</span>
    </span>
  );
}

function presetGroups(list: Preset[]) {
  const groups: [string, Preset[]][] = [
    ["Built in", list.filter((p) => p.origin === "builtIn")],
    ["Yours", list.filter((p) => p.origin === "user")],
    ["From Sonar", list.filter((p) => p.origin === "sonar")],
  ];
  return groups.filter(([, l]) => l.length > 0);
}

function ImportReport({ report }: { report: Report }) {
  const mic = report.imported.filter((i) => i.preset.category === "mic").length;
  const replaced = report.imported.filter((i) => i.replaced).length;
  return (
    <div class="report">
      <p>
        Read <code class="path">{report.source}</code>.
      </p>
      <ul class="report-stats num">
        <li><b>{report.imported.length}</b> imported{mic ? `, ${mic} as mic presets` : ""}</li>
        {replaced > 0 && <li><b>{replaced}</b> replaced an earlier import</li>}
        <li><b>{report.skipped.length}</b> skipped</li>
        {report.builtInSkipped > 0 && <li><b>{report.builtInSkipped}</b> SteelSeries presets not requested</li>}
      </ul>
      {report.imported.some((i) => i.ignoredFields.length || i.warnings.length) && (
        <details class="report-more">
          <summary>What did not carry over</summary>
          <ul>
            {report.imported
              .filter((i) => i.ignoredFields.length || i.warnings.length)
              .map((i) => (
                <li key={i.preset.id}>
                  <b>{i.preset.name}</b>
                  {i.ignoredFields.length > 0 && <span> not supported: {i.ignoredFields.join(", ")}.</span>}
                  {i.warnings.length > 0 && <span> Adjusted: {i.warnings.join("; ")}.</span>}
                </li>
              ))}
          </ul>
        </details>
      )}
      {report.skipped.length > 0 && (
        <details class="report-more">
          <summary>Skipped configs</summary>
          <ul>
            {report.skipped.map((s, i) => (
              <li key={i}><b>{s.name}</b>: {s.reason}</li>
            ))}
          </ul>
        </details>
      )}
    </div>
  );
}

type DialogState =
  | { kind: "save"; name: string }
  | { kind: "rename"; preset: Preset; name: string }
  | { kind: "delete"; preset: Preset }
  | { kind: "import" }
  | { kind: "importing" }
  | { kind: "report"; report: Report }
  | null;

export function EqPanel() {
  const lim = limits.value!;
  const r = lim.eq;
  const ids = r.channelIds.filter((id) => (id === "mic" ? caps.value?.micEq : caps.value?.eq));
  const id: ChannelId = ids.includes(eqChannel.value) ? eqChannel.value : ids[0]!;
  const q = eqs.value.find((e) => e.channel === id);
  const [band, setBand] = useState(0);
  const [dlg, setDlg] = useState<DialogState>(null);
  const live = interactive.value;
  if (!ids.length) return <p class="empty">This mixer has no EQ.</p>;
  if (!q) return <p class="empty">Waiting for the EQ state.</p>;

  const isMic = id === "mic";
  const category = isMic ? "mic" : "channel";
  const list = presets.value.filter((p) => p.category === category && (isMic || p.channel === null || p.channel === id));
  const current = presets.value.find((p) => p.id === q.presetId) ?? null;
  const canPresets = (caps.value?.presets ?? false) && live;
  const eq = q.eq;
  const b = eq.bands[band] ?? eq.bands[0]!;
  const nameMax = r.presetNameMaxLength;

  const closeDlg = () => setDlg(null);
  const submitName = async () => {
    if (!dlg || (dlg.kind !== "save" && dlg.kind !== "rename")) return;
    const name = dlg.name.trim();
    if (!name) return;
    const ok = dlg.kind === "save" ? await cmd.savePresetFrom(id, name) : await cmd.renamePreset(dlg.preset.id, name);
    if (ok) setDlg(null);
  };

  return (
    <div class="eq" style={{ "--ink": inkOf(id) }}>
      <div class="seg" role="tablist" aria-label="EQ channel">
        {ids.map((c) => (
          <button
            key={c}
            type="button"
            role="tab"
            class="seg-btn"
            aria-selected={c === id}
            style={{ "--ink": inkOf(c) }}
            onClick={() => (eqChannel.value = c)}
          >
            <span class="seg-swatch" aria-hidden="true" />
            {channelName(c)}
            {eqs.value.find((e) => e.channel === c)?.eq.enabled === false && <span class="seg-off">off</span>}
          </button>
        ))}
      </div>

      <div class="eq-bar">
        <Switch label={`${channelName(id)} EQ`} checked={eq.enabled} disabled={!live} onChange={(v) => cmd.patchEq(id, { enabled: v })} />
        <div class="eq-preset">
          <label class="sr-only" for="eq-preset">Preset</label>
          <select
            id="eq-preset"
            class="select"
            value={q.presetId ?? ""}
            disabled={!canPresets}
            onChange={(e) => {
              const v = (e.currentTarget as HTMLSelectElement).value;
              if (v) cmd.applyPreset(id, v);
            }}
          >
            {!q.presetId && <option value="">Custom</option>}
            {q.presetId && !current && <option value={q.presetId}>{q.presetName ?? q.presetId}</option>}
            {presetGroups(list).map(([g, l]) => (
              <optgroup key={g} label={g}>
                {l.map((p) => (
                  <option key={p.id} value={p.id}>{p.name}</option>
                ))}
              </optgroup>
            ))}
          </select>
          {q.modified && (
            <span class="badge badge-warn" title="Values differ from the preset">Edited</span>
          )}
        </div>
        <div class="eq-actions">
        <button
          type="button"
          class="btn btn-quiet"
          disabled={!canPresets || !q.presetId || !q.modified}
          onClick={() => q.presetId && cmd.applyPreset(id, q.presetId)}
        >
          <IconArrowBackUp size={16} stroke={1.75} aria-hidden="true" />
          Revert
        </button>
        <button
          type="button"
          class="btn"
          disabled={!canPresets}
          onClick={() => setDlg({ kind: "save", name: q.presetName && q.modified ? `${q.presetName} edit`.slice(0, nameMax) : "" })}
        >
          <IconDeviceFloppy size={16} stroke={1.75} aria-hidden="true" />
          Save as preset
        </button>
        <Menu
          class="icon-btn"
          label="Preset options"
          align="end"
          trigger={<IconDots size={18} stroke={2} aria-hidden="true" />}
          items={[
            {
              label: "Rename preset",
              hint: current && current.builtIn ? "built in" : undefined,
              disabled: !canPresets || !current || current.builtIn,
              onSelect: () => current && setDlg({ kind: "rename", preset: current, name: current.name }),
            },
            {
              label: "Delete preset",
              tone: "danger",
              disabled: !canPresets || !current || current.builtIn,
              onSelect: () => current && setDlg({ kind: "delete", preset: current }),
            },
            { kind: "separator" },
            { label: "Import from Sonar", disabled: !canPresets, onSelect: () => setDlg({ kind: "import" }) },
          ]}
        />
        </div>
      </div>

      <EqCurve channel={id} q={q} selected={band} onSelect={setBand} disabled={!live} />

      <div class="eq-tones">
        <ToneSlider id={id} k="preamp" label="Preamp" hint="Before the filters" value={eq.preamp} disabled={!live} />
        <ToneSlider id={id} k="bassBoost" label="Bass" hint={`Shelf at ${hz(r.bassFrequency)}`} value={eq.bassBoost} disabled={!live} />
        <ToneSlider id={id} k="trebleBoost" label="Treble" hint={`Shelf at ${hz(r.trebleFrequency)}`} value={eq.trebleBoost} disabled={!live} />
        <ToneSlider id={id} k="voiceClarity" label="Voice clarity" hint={`Peak at ${hz(r.voiceClarityFrequency)}`} value={eq.voiceClarity} disabled={!live} />
        {isMic ? (
          <p class="tone-note">No limiter here: the mic chain ends in its own limiter.</p>
        ) : (
          <div class="tone tone-switch">
            <Switch label="Safety limiter" checked={eq.limiter} disabled={!live} onChange={(v) => cmd.patchEq(id, { limiter: v })} />
            <span class="field-hint">Keeps the channel at or below {db(r.limiterCeilingDb)}FS</span>
          </div>
        )}
      </div>

      <div class="bands" role="group" aria-label="Bands">
        {eq.bands.map((x, i) => {
          const gainType = GAIN_TYPES.has(x.type);
          return (
            <div
              key={i}
              class="band"
              data-selected={band === i ? "" : undefined}
              data-off={x.enabled ? undefined : ""}
              onFocusIn={() => setBand(i)}
              onClick={() => setBand(i)}
            >
              <div class="band-head">
                <span class="band-no num">{i + 1}</span>
                <Switch size="sm" hideLabel label={`Band ${i + 1}`} checked={x.enabled} disabled={!live} onChange={(v) => cmd.patchEq(id, { bands: [{ index: i, enabled: v }] })} />
              </div>
              <select
                class="select select-compact"
                aria-label={`Band ${i + 1} type`}
                value={x.type}
                disabled={!live}
                onChange={(e) => cmd.patchEq(id, { bands: [{ index: i, type: (e.currentTarget as HTMLSelectElement).value as typeof x.type }] })}
              >
                {BAND_TYPES.map((t) => (
                  <option key={t.id} value={t.id}>{t.label}</option>
                ))}
              </select>
              <NumberCell label={`Band ${i + 1} frequency`} unit="Hz" value={x.frequency} min={r.frequencyMin} max={r.frequencyMax} step={1} disabled={!live} onCommit={(v) => cmd.patchEq(id, { bands: [{ index: i, frequency: v }] })} />
              <NumberCell label={`Band ${i + 1} gain`} unit="dB" value={x.gain} min={r.gainMin} max={r.gainMax} step={0.5} disabled={!live || !gainType} onCommit={(v) => cmd.patchEq(id, { bands: [{ index: i, gain: v }] })} />
              <NumberCell label={`Band ${i + 1} Q`} unit="Q" value={x.q} min={r.qMin} max={r.qMax} step={0.1} disabled={!live} onCommit={(v) => cmd.patchEq(id, { bands: [{ index: i, q: v }] })} />
            </div>
          );
        })}
      </div>
      <p class="eq-foot field-hint">
        Band {band + 1}: {BAND_TYPES.find((t) => t.id === b.type)?.label}, {hz(b.frequency)}
        {GAIN_TYPES.has(b.type) ? `, ${db(b.gain)}` : ""}, Q {b.q}. Drag the numbered handles on the curve, or focus one and use the arrow keys (Shift for fine steps).
      </p>

      <Dialog
        open={dlg?.kind === "save" || dlg?.kind === "rename"}
        onClose={closeDlg}
        title={dlg?.kind === "rename" ? "Rename preset" : `Save ${channelName(id)} EQ as a preset`}
        actions={
          <>
            <button type="button" class="btn btn-quiet" onClick={closeDlg}>Cancel</button>
            <button type="submit" form="preset-name-form" class="btn btn-primary">{dlg?.kind === "rename" ? "Rename" : "Save"}</button>
          </>
        }
      >
        {(dlg?.kind === "save" || dlg?.kind === "rename") && (
          <form
            id="preset-name-form"
            onSubmit={(e) => {
              e.preventDefault();
              submitName();
            }}
          >
            <label class="field">
              <span class="field-label">Name</span>
              <input
                class="input"
                autoFocus
                required
                maxLength={nameMax}
                value={dlg.name}
                onInput={(e) => setDlg({ ...dlg, name: (e.currentTarget as HTMLInputElement).value })}
              />
              <span class="field-hint">
                {dlg.kind === "save"
                  ? `${isMic ? "A mic preset" : "A channel preset"}, linked to ${channelName(id)}. Up to ${nameMax} characters.`
                  : `Up to ${nameMax} characters.`}
              </span>
            </label>
          </form>
        )}
      </Dialog>

      <Dialog
        open={dlg?.kind === "delete"}
        onClose={closeDlg}
        title="Delete preset"
        actions={
          <>
            <button type="button" class="btn btn-quiet" onClick={closeDlg}>Keep it</button>
            <button
              type="button"
              class="btn btn-danger"
              onClick={async () => {
                if (dlg?.kind === "delete" && (await cmd.deletePreset(dlg.preset.id))) setDlg(null);
              }}
            >
              Delete
            </button>
          </>
        }
      >
        {dlg?.kind === "delete" && (
          <p>
            Delete <b>{dlg.preset.name}</b>? Channels using it keep their current values and become Custom.
          </p>
        )}
      </Dialog>

      <Dialog
        open={dlg?.kind === "import" || dlg?.kind === "importing" || dlg?.kind === "report"}
        onClose={closeDlg}
        wide={dlg?.kind === "report"}
        title={dlg?.kind === "report" ? "Imported from Sonar" : "Import presets from SteelSeries Sonar"}
        actions={
          dlg?.kind === "report" ? (
            <button type="button" class="btn btn-primary" onClick={closeDlg}>Done</button>
          ) : (
            <>
              <button type="button" class="btn btn-quiet" onClick={closeDlg} disabled={dlg?.kind === "importing"}>Cancel</button>
              <button
                type="button"
                class="btn"
                disabled={dlg?.kind === "importing"}
                onClick={async () => {
                  setDlg({ kind: "importing" });
                  const rep = await cmd.importSonar(true);
                  setDlg(rep ? { kind: "report", report: rep } : null);
                }}
              >
                Mine and SteelSeries'
              </button>
              <button
                type="button"
                class="btn btn-primary"
                disabled={dlg?.kind === "importing"}
                onClick={async () => {
                  setDlg({ kind: "importing" });
                  const rep = await cmd.importSonar(false);
                  setDlg(rep ? { kind: "report", report: rep } : null);
                }}
              >
                <IconFileImport size={16} stroke={1.75} aria-hidden="true" />
                {dlg?.kind === "importing" ? "Importing" : "Only mine"}
              </button>
            </>
          )
        }
      >
        {dlg?.kind === "report" ? (
          <ImportReport report={dlg.report} />
        ) : (
          <p>
            Reads a private read-only copy of Sonar's database; Sonar's files are never changed. Your own configs become presets
            (mic configs become mic presets). SteelSeries ships several hundred presets of its own; import those too only if you want them in the list.
          </p>
        )}
      </Dialog>
    </div>
  );
}
