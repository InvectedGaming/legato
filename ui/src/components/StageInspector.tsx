// The editor for one stage, generated from the catalog's parameter schema: a slider per parameter on its own scale
// (log for frequencies and times, linear or dB otherwise), its unit, a reset to the default. Three stages get a view of
// their own: EQ (the channel EQ curve, which the first EQ stage edits), the compressor (one Amount knob, the rest under
// Advanced) and the gate (its threshold drawn over the live level it is gating).
import { useEffect, useRef, useState } from "preact/hooks";
import { IconAdjustmentsHorizontal, IconArrowBackUp, IconBulb, IconCopy, IconTrash } from "@tabler/icons-preact";
import type { ChannelId } from "@client";
import { announce, defOf, patchStage, stageMeter } from "../lib/chainstore";
import { fromSlider, inspectorLayout, isTemp, sliderRange, stepDigits, toSlider, type ChainStage, type EffectParam, type Hint } from "../lib/chains";
import { hz, num } from "../lib/format";
import { bindMeter, onMeterFrame } from "../lib/meters";
import { eqs, limits } from "../lib/store";
import { openPanel } from "../lib/view";
import { Switch } from "./Controls";
import { EqCurve } from "./EqCurve";
import { Knob } from "./Knob";

/** A parameter value in words and Mono: Hz in kHz above 1000, signed dB, the unit after a space. */
export function fmtParam(p: EffectParam, v: number): string {
  if (p.unit === "Hz") return hz(v);
  return num(v, p.unit, stepDigits(p));
}

function ParamSlider({ p, value, disabled, onChange }: {
  p: EffectParam;
  value: number;
  disabled: boolean;
  onChange: (v: number) => void;
}) {
  const [local, setLocal] = useState<number | null>(null);
  const v = local ?? value;
  const r = sliderRange(p);
  const atDefault = Math.abs(v - p.default) < (p.step > 0 ? p.step / 2 : 1e-6);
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
          value={toSlider(p, v)}
          disabled={disabled}
          aria-valuetext={fmtParam(p, v)}
          onInput={(e) => set(fromSlider(p, Number((e.currentTarget as HTMLInputElement).value)))}
          onChange={() => setTimeout(() => setLocal(null), 400)}
        />
      </label>
      <button
        type="button"
        class="param-reset"
        disabled={disabled || atDefault}
        aria-label={`Reset ${p.label} to ${fmtParam(p, p.default)}`}
        title={`Reset to ${fmtParam(p, p.default)}`}
        onClick={() => {
          set(p.default);
          setTimeout(() => setLocal(null), 400);
        }}
      >
        <IconArrowBackUp size={14} stroke={1.75} aria-hidden="true" />
      </button>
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
        const st = !sm || sm.active === false || sm.gateOpen === undefined ? "idle" : sm.gateOpen ? "open" : "closed";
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
        <span class="field-label">Level into the gate</span>
        <span ref={pill} class="cgate-pill" data-state="idle">Idle</span>
      </div>
      <span ref={bar} class="gatev-bar" role="img" aria-label={`Live level into the gate, threshold at ${fmtParam(p, value)}`}>
        <span class="gatev-fill" />
        <span class="gatev-thr" style={{ left: `${(at * 100).toFixed(2)}%` }} aria-hidden="true" />
      </span>
      <div class="gatev-scale num" aria-hidden="true">
        <span>{num(floorDb, "dB")}</span>
        <span>Opens above the line</span>
        <span>0 dB</span>
      </div>
    </div>
  );
}

function EqView({ ch, first }: { ch: ChannelId; first: boolean }) {
  const q = eqs.value.find((e) => e.channel === ch);
  const [band, setBand] = useState(0);
  if (!first || !q) {
    return <p class="insp-note">This EQ stage has no settings of its own here. The first EQ stage in the chain is the channel EQ, with its presets.</p>;
  }
  return (
    <div class="insp-eq">
      <div class="insp-eq-curve">
        <EqCurve channel={ch} q={q} selected={band} onSelect={setBand} disabled={!q.eq.enabled} />
      </div>
      <div class="insp-eq-bar">
        <span class="insp-eq-preset">
          {q.presetName ?? "Custom"}
          {q.modified ? <span class="badge badge-warn">Edited</span> : null}
        </span>
        <button type="button" class="btn btn-sm" onClick={() => openPanel("eq", ch)}>
          <IconAdjustmentsHorizontal size={16} stroke={1.75} aria-hidden="true" />
          Bands and presets
        </button>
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
  const floorDb = (limits.value as { meterFloorDb?: number } | null)?.meterFloorDb ?? -60;
  const params = def?.params ?? [];
  const value = (p: EffectParam) => stage.params[p.key] ?? p.default;
  const send = (p: EffectParam) => (v: number) => void patchStage(ch, stage.id, { params: { [p.key]: v } }, p.key);
  const slider = (p: EffectParam) => <ParamSlider key={p.key} p={p} value={value(p)} disabled={dis} onChange={send(p)} />;
  const changed = params.some((p) => Math.abs(value(p) - p.default) > 1e-9);

  const lay = inspectorLayout(stage.type, params);
  const more = lay.more.length > 0 && (
    <details class="more insp-more">
      <summary>{lay.moreLabel}</summary>
      <div class="insp-grid">{lay.more.map((c) => slider(c.param))}</div>
    </details>
  );
  let body;
  switch (lay.view) {
    case "eq":
      body = (
        <>
          <EqView ch={ch} first={isFirstEq} />
          {lay.main.length > 0 && <div class="insp-grid">{lay.main.map((c) => slider(c.param))}</div>}
        </>
      );
      break;
    case "compressor": {
      const amount = lay.main[0]!.param;
      body = (
        <div class="insp-comp">
          <Knob
            label={amount.label}
            value={value(amount)}
            min={amount.min}
            max={amount.max}
            step={amount.step || 1}
            disabled={dis}
            valueText={(v) => fmtParam(amount, v)}
            onChange={send(amount)}
          />
          {more}
        </div>
      );
      break;
    }
    case "gate": {
      const thr = lay.main[0]!.param;
      body = (
        <>
          <GateMeter ch={ch} stage={stage} p={thr} value={value(thr)} floorDb={floorDb} />
          <div class="insp-grid">{slider(thr)}</div>
          {more}
        </>
      );
      break;
    }
    case "generic":
      body = <div class="insp-grid">{lay.main.map((c) => slider(c.param))}</div>;
      break;
    default:
      body = <p class="insp-note">Nothing to set: this stage is on or off.</p>;
  }

  return (
    <section class="insp" aria-labelledby="insp-title" data-off={stage.enabled ? undefined : ""}>
      <header class="insp-head">
        <div class="insp-title-row">
          <h3 id="insp-title" class="insp-title">{def?.name ?? stage.type}</h3>
          <span class="insp-pos num">{index + 1}/{count}</span>
          {!stage.enabled && <span class="stage-off">Bypassed</span>}
          {saving && <span class="insp-saving">Saving…</span>}
        </div>
        <p class="insp-desc">
          {def?.description ?? "Not in the effect catalog of this mixer."}
          {def && <span class="num insp-lat"> {stage.latencyMs > 0 ? `Adds ${num(stage.latencyMs, "ms", stage.latencyMs < 10 ? 1 : 0)}.` : "No added latency."}</span>}
        </p>
        <div class="insp-actions">
          <Switch label="On" checked={stage.enabled} disabled={dis} onChange={onToggle} />
          <button
            type="button"
            class="btn btn-quiet btn-sm"
            disabled={dis || !changed}
            onClick={() => {
              const all: Record<string, number> = {};
              for (const p of params) all[p.key] = p.default;
              void patchStage(ch, stage.id, { params: all }, "reset");
              announce(`${def?.name ?? stage.type} reset to its defaults.`);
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
