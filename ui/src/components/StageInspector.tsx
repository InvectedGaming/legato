// The editor for one stage, generated from the catalog's parameter schema: a slider per number parameter on its own
// scale (log for frequencies and times, linear or dB otherwise) with its unit and a reset to the default, a choice for
// enums and few-step numbers (a filter slope). Three stages get a view of their own: EQ (the channel EQ curve and
// presets, which the first EQ stage is), the compressor (mode, then one Amount knob with the manual settings tucked
// away) and the gate (its threshold drawn over the live level it is gating).
import { useEffect, useRef, useState } from "preact/hooks";
import { IconAdjustmentsHorizontal, IconArrowBackUp, IconBulb, IconCopy, IconTrash } from "@tabler/icons-preact";
import type { ChannelId } from "@client";
import { announce, defOf, describe, patchStage, stageMeter } from "../lib/chainstore";
import {
  fromSlider, inspectorLayout, isNumParam, isTemp, numParam, numValue, sliderRange, stepDigits, toSlider,
  type ChainStage, type EffectParam, type Hint, type ParamControl,
} from "../lib/chains";
import { hz, num } from "../lib/format";
import { bindMeter, onMeterFrame } from "../lib/meters";
import { eqs, limits, presets } from "../lib/store";
import { openPanel } from "../lib/view";
import { Switch } from "./Controls";
import { EqCurve } from "./EqCurve";
import { Knob } from "./Knob";

/** A number parameter in words and Mono: Hz in kHz above 1000, signed values, the unit after a space. */
export function fmtParam(p: EffectParam, v: number): string {
  if (p.unit === "Hz") return hz(v);
  return num(v, p.unit, stepDigits(numParam(p)));
}

/** Words for an enum value ("simple" reads "Simple"); compressor modes read as what they do. */
const OPTION_WORDS: Record<string, string> = { simple: "One knob", manual: "Manual" };
const optionLabel = (p: EffectParam, o: string | number) => (typeof o === "number" ? num(o, p.unit) : OPTION_WORDS[o] ?? o[0]!.toUpperCase() + o.slice(1));

function ParamSlider({ p, value, disabled, onChange }: {
  p: EffectParam;
  value: number;
  disabled: boolean;
  onChange: (v: number) => void;
}) {
  const np = numParam(p);
  const [local, setLocal] = useState<number | null>(null);
  const v = local ?? value;
  const r = sliderRange(np);
  const atDefault = Math.abs(v - np.default) < (np.step > 0 ? np.step / 2 : 1e-6);
  const set = (x: number) => {
    setLocal(x);
    onChange(x);
  };
  return (
    <div class="param param-r">
      <label class="param-main">
        <span class="param-head">
          <span class="field-label">{p.label}</span>
          <span class="param-value num">{fmtParam(p, v)}</span>
        </span>
        <input
          type="range"
          class="range"
          min={r.min}
          max={r.max}
          step={r.step}
          value={toSlider(np, v)}
          disabled={disabled}
          aria-valuetext={fmtParam(p, v)}
          onInput={(e) => set(fromSlider(np, Number((e.currentTarget as HTMLInputElement).value)))}
          onChange={() => setTimeout(() => setLocal(null), 400)}
        />
      </label>
      <button
        type="button"
        class="param-reset"
        disabled={disabled || atDefault}
        aria-label={`Reset ${p.label} to ${fmtParam(p, np.default)}`}
        title={`Reset to ${fmtParam(p, np.default)}`}
        onClick={() => {
          set(np.default);
          setTimeout(() => setLocal(null), 400);
        }}
      >
        <IconArrowBackUp size={14} stroke={1.75} aria-hidden="true" />
      </button>
    </div>
  );
}

function ParamChoice({ p, options, value, disabled, onChange }: {
  p: EffectParam;
  options: (string | number)[];
  value: unknown;
  disabled: boolean;
  onChange: (v: string | number) => void;
}) {
  return (
    <div class="param">
      <span class="field-label" id={`pc-${p.key}`}>{p.label}</span>
      <div class="seg seg-sm" role="radiogroup" aria-labelledby={`pc-${p.key}`}>
        {options.map((o) => (
          <button key={String(o)} type="button" role="radio" class="seg-btn" aria-checked={value === o} disabled={disabled} onClick={() => value !== o && onChange(o)}>
            {optionLabel(p, o)}
          </button>
        ))}
      </div>
    </div>
  );
}

/** The gate's threshold over the level it gates: a live bar of the stage input with a marker at the threshold. */
function GateMeter({ ch, stage, p, value, floorDb }: { ch: string; stage: ChainStage; p: EffectParam; value: number; floorDb: number }) {
  const bar = useRef<HTMLSpanElement>(null);
  const pill = useRef<HTMLSpanElement>(null);
  const id = useRef(stage.id);
  id.current = stage.id;
  useEffect(() => (bar.current ? bindMeter(bar.current, (m) => stageMeter(m, ch, id.current)?.in ?? 0) : undefined), [ch]);
  useEffect(
    () =>
      onMeterFrame((m) => {
        const sm = stageMeter(m, ch, id.current);
        const st = !sm || !sm.active || sm.gateOpen === undefined ? "idle" : sm.gateOpen ? "open" : "closed";
        const el = pill.current;
        if (el && el.dataset.state !== st) {
          el.dataset.state = st;
          el.textContent = st === "idle" ? "Idle" : st === "open" ? "Open" : "Closed";
        }
      }),
    [ch],
  );
  // Meter levels are 0..1 over floorDb..0 dBFS (docs/API.md): the marker sits where the threshold is on that scale.
  const at = Math.min(1, Math.max(0, 1 - value / floorDb));
  return (
    <div class="gatev">
      <div class="gatev-head">
        <span class="field-label">Level into the {stage.type === "gate" ? "gate" : "expander"}</span>
        <span ref={pill} class="cgate-pill" data-state="idle">Idle</span>
      </div>
      <span ref={bar} class="gatev-bar" role="img" aria-label={`Live level, threshold at ${fmtParam(p, value)}`}>
        <span class="gatev-fill" />
        <span class="gatev-thr" style={{ left: `${(at * 100).toFixed(2)}%` }} aria-hidden="true" />
      </span>
      <div class="gatev-scale num" aria-hidden="true">
        <span>{num(floorDb, "dB")}</span>
        <span>{stage.type === "gate" ? "Opens above the line" : "Turns down below the line"}</span>
        <span>0 dB</span>
      </div>
    </div>
  );
}

function EqView({ ch, stage, first, disabled }: { ch: ChannelId; stage: ChainStage; first: boolean; disabled: boolean }) {
  const q = eqs.value.find((e) => e.channel === ch);
  const [band, setBand] = useState(0);
  const category = ch === "mic" ? "mic" : "channel";
  const list = presets.value.filter((p) => p.category === category && (ch === "mic" || p.channel === null || p.channel === ch));
  const presetId = typeof stage.params.presetId === "string" ? stage.params.presetId : "";
  return (
    <div class="insp-eq">
      {first && q && (
        <div class="insp-eq-curve">
          <EqCurve channel={ch} q={q} selected={band} onSelect={setBand} disabled={disabled || !q.eq.enabled} />
        </div>
      )}
      <div class="insp-eq-bar">
        <label class="insp-eq-preset">
          <span class="field-label">Preset</span>
          <select
            class="select"
            value={presetId}
            disabled={disabled}
            onChange={(e) => {
              const v = (e.currentTarget as HTMLSelectElement).value;
              void patchStage(ch, stage.id, { params: { presetId: v || null } }, "presetId");
            }}
          >
            <option value="">{presetId ? "Unlink (keep values)" : "Custom"}</option>
            {list.map((p) => (
              <option key={p.id} value={p.id}>{p.name}</option>
            ))}
          </select>
        </label>
        {first ? (
          <button type="button" class="btn btn-sm" onClick={() => openPanel("eq", ch)}>
            <IconAdjustmentsHorizontal size={16} stroke={1.75} aria-hidden="true" />
            All bands
          </button>
        ) : (
          <span class="insp-note">Bands of extra EQ stages come from the preset. The first EQ stage is the one in the EQ tab.</span>
        )}
      </div>
    </div>
  );
}

export function StageInspector({ ch, stage, index, count, live, isFirstEq, hint, onToggle, onDuplicate, onRemove, onMove }: {
  ch: ChannelId;
  stage: ChainStage;
  index: number;
  count: number;
  live: boolean;
  isFirstEq: boolean;
  hint: Hint | null;
  onToggle: (on: boolean) => void;
  onDuplicate: () => void;
  onRemove: () => void;
  onMove: (to: number) => void;
}) {
  const def = defOf(stage.type);
  const saving = isTemp(stage.id);
  const dis = !live || saving;
  const floorDb = limits.value?.meterFloorDb ?? -60;
  const params = def?.params ?? [];
  const send = (key: string) => (v: unknown) => void patchStage(ch, stage.id, { params: { [key]: v } }, key);
  const render = (c: ParamControl) => {
    const p = c.param;
    if (c.control === "choice") return <ParamChoice key={p.key} p={p} options={c.options!} value={stage.params[p.key]} disabled={dis} onChange={send(p.key)} />;
    if (c.control === "knob") {
      const np = numParam(p);
      return (
        <Knob
          key={p.key}
          label={p.label}
          value={numValue(stage, p)}
          min={np.min}
          max={np.max}
          step={np.step || 1}
          disabled={dis}
          valueText={(v) => fmtParam(p, v)}
          onChange={send(p.key)}
        />
      );
    }
    return <ParamSlider key={p.key} p={p} value={numValue(stage, p)} disabled={dis} onChange={send(p.key)} />;
  };
  const changed = params.some((p) => isNumParam(p) && Math.abs(numValue(stage, p) - numParam(p).default) > 1e-9);
  const lay = inspectorLayout(stage.type, params, stage.params);
  const more = lay.more.length > 0 && (
    <details class="more insp-more">
      <summary>{lay.moreLabel}</summary>
      <div class="insp-grid">{lay.more.map(render)}</div>
    </details>
  );

  let body;
  switch (lay.view) {
    case "eq":
      body = (
        <>
          <EqView ch={ch} stage={stage} first={isFirstEq} disabled={dis} />
          {lay.main.length > 0 && <div class="insp-grid">{lay.main.map(render)}</div>}
        </>
      );
      break;
    case "compressor": {
      const knob = lay.main.find((c) => c.control === "knob");
      body = (
        <>
          {lay.mode && <div class="insp-grid">{render({ param: lay.mode, control: "choice", options: lay.mode.options ?? [] })}</div>}
          {knob ? (
            <div class="insp-comp">
              {render(knob)}
              {more}
            </div>
          ) : (
            <div class="insp-grid">{lay.main.map(render)}</div>
          )}
        </>
      );
      break;
    }
    case "gate": {
      const thr = lay.main[0]!.param;
      body = (
        <>
          <GateMeter ch={ch} stage={stage} p={thr} value={numValue(stage, thr)} floorDb={floorDb} />
          <div class="insp-grid">{lay.main.map(render)}</div>
          {more}
        </>
      );
      break;
    }
    case "generic":
      body = <div class="insp-grid">{lay.main.map(render)}</div>;
      break;
    default:
      body = <p class="insp-note">Nothing to set: this stage is on or off.</p>;
  }

  const name = def?.name ?? stage.type;
  return (
    <section class="insp" aria-labelledby="insp-title" data-off={stage.enabled ? undefined : ""}>
      <header class="insp-head">
        <div class="insp-title-row">
          <h3 id="insp-title" class="insp-title">{name}</h3>
          <span class="insp-pos num">{index + 1}/{count}</span>
          {!stage.enabled && <span class="stage-off">Bypassed</span>}
          {saving && <span class="insp-saving">Saving…</span>}
        </div>
        <p class="insp-desc">
          {def ? describe(def) : "Not in the effect catalog of this mixer."}
          {def && (
            <span class="insp-lat">
              {" "}
              {stage.latencyMs > 0 ? <>Adds <span class="num">{num(stage.latencyMs, "ms", stage.latencyMs < 10 ? 1 : 0)}</span>.</> : "No added latency."}
            </span>
          )}
        </p>
        {def?.hint && <p class="insp-advice">{def.hint}</p>}
        <div class="insp-actions">
          <Switch label="On" checked={stage.enabled} disabled={dis} onChange={onToggle} />
          <button
            type="button"
            class="btn btn-quiet btn-sm"
            disabled={dis || !changed}
            onClick={() => {
              const all: Record<string, unknown> = {};
              for (const p of params) if (isNumParam(p) || p.type === "enum") all[p.key] = p.default;
              void patchStage(ch, stage.id, { params: all }, "reset");
              announce(`${name} reset to its defaults.`);
            }}
          >
            <IconArrowBackUp size={16} stroke={1.75} aria-hidden="true" />
            Reset
          </button>
          <button type="button" class="btn btn-quiet btn-sm" disabled={!live} onClick={onDuplicate}>
            <IconCopy size={16} stroke={1.75} aria-hidden="true" />
            Duplicate
          </button>
          <button type="button" class="btn btn-danger-quiet btn-sm" disabled={!live} onClick={onRemove}>
            <IconTrash size={16} stroke={1.75} aria-hidden="true" />
            Remove
          </button>
        </div>
      </header>
      {hint && (
        <p class="insp-hint">
          <IconBulb size={16} stroke={1.75} aria-hidden="true" />
          <span>{hint.text}</span>
          {hint.suggestIndex !== index && (
            <button type="button" class="btn btn-quiet btn-sm" disabled={!live} onClick={() => onMove(hint.suggestIndex)}>
              {hint.action}
            </button>
          )}
        </p>
      )}
      <div class="insp-body">{body}</div>
    </section>
  );
}
