import { useState } from "preact/hooks";
import type { ComponentChildren } from "preact";
import type { MicProcessing, MicStageId, components } from "@client";
import { IconAdjustmentsHorizontal, IconRefresh } from "@tabler/icons-preact";
import * as cmd from "../lib/commands";
import { num } from "../lib/format";
import { caps, eqs, interactive, limits, micProcessing } from "../lib/store";
import { openPanel } from "../lib/view";
import { Switch } from "./Controls";
import { Dialog } from "./Dialog";
import { Knob } from "./Knob";
import { MicChain } from "./MicChain";

type Lim = components["schemas"]["MicProcessingLimits"];
type Range = components["schemas"]["MicParamRange"];

function Param({ label, value, range, step, unit, digits = 0, disabled, onChange }: {
  label: string;
  value: number;
  range: Range;
  step: number;
  unit: string;
  digits?: number;
  disabled: boolean;
  onChange: (v: number) => void;
}) {
  const [local, setLocal] = useState<number | null>(null);
  const v = local ?? value;
  return (
    <label class="param">
      <span class="param-head">
        <span class="field-label">{label}</span>
        <span class="param-value num">{num(v, unit, digits)}</span>
      </span>
      <input
        type="range"
        class="range"
        min={range.min}
        max={range.max}
        step={step}
        value={v}
        disabled={disabled}
        aria-valuetext={num(v, unit, digits)}
        onInput={(e) => {
          const x = Number((e.currentTarget as HTMLInputElement).value);
          setLocal(x);
          onChange(x);
        }}
        onChange={() => setTimeout(() => setLocal(null), 400)}
      />
    </label>
  );
}

const TITLES: Record<MicStageId, string> = {
  inputGain: "Input gain",
  highPass: "High-pass",
  noiseSuppression: "Noise suppression",
  gate: "Noise gate",
  eq: "EQ",
  compressor: "Compressor",
  limiter: "Limiter",
};
const BLURB: Record<MicStageId, string> = {
  inputGain: "Trim before anything else.",
  highPass: "Cuts rumble and desk thumps.",
  noiseSuppression: "AI denoiser (RNNoise).",
  gate: "Silences the mic between words.",
  eq: "Tone, with mic presets.",
  compressor: "Evens out loud and quiet speech.",
  limiter: "Stops the mic from clipping.",
};

function Stage({ id, mp, lim, live }: { id: MicStageId; mp: MicProcessing; lim: Lim; live: boolean }) {
  const patch = (key: string, body: Parameters<typeof cmd.patchMic>[0]) => cmd.patchMicLatest(`${id}/${key}`, body);

  if (id === "eq") {
    const q = eqs.value.find((e) => e.channel === "mic");
    if (!q || !caps.value?.micEq) return null;
    return (
      <li class="stage" data-off={q.eq.enabled ? undefined : ""}>
        <div class="stage-head">
          <h3 class="stage-title">{TITLES.eq}</h3>
          {!q.eq.enabled && <span class="stage-off">Bypassed</span>}
          <span class="stage-blurb">{BLURB.eq}</span>
        </div>
        <div class="stage-body">
          <button type="button" class="btn" onClick={() => openPanel("eq", "mic")}>
            <IconAdjustmentsHorizontal size={16} stroke={1.75} aria-hidden="true" />
            {q.presetName ?? "Custom"}
            {q.modified ? " (edited)" : ""}
          </button>
        </div>
      </li>
    );
  }

  const st = mp[id];
  const head = (extra?: ComponentChildren) => (
    <div class="stage-head">
      <h3 class="stage-title">{TITLES[id]}</h3>
      {!st.enabled && <span class="stage-off">Bypassed</span>}
      {extra}
      <span class="stage-blurb">{BLURB[id]}</span>
    </div>
  );
  const dis = !live;

  switch (id) {
    case "inputGain":
      return (
        <li class="stage" data-off={st.enabled ? undefined : ""}>
          {head()}
          <div class="stage-body">
            <Param label="Gain" unit="dB" digits={1} step={0.5} range={lim.inputGainDb} value={mp.inputGain.gainDb} disabled={dis} onChange={(v) => patch("gainDb", { inputGain: { gainDb: v } })} />
          </div>
        </li>
      );
    case "highPass":
      return (
        <li class="stage" data-off={st.enabled ? undefined : ""}>
          {head()}
          <div class="stage-body">
            <Param label="Cutoff" unit="Hz" step={1} range={lim.highPassHz} value={mp.highPass.frequencyHz} disabled={dis} onChange={(v) => patch("hz", { highPass: { frequencyHz: v } })} />
          </div>
        </li>
      );
    case "noiseSuppression": {
      const ns = mp.noiseSuppression;
      return (
        <li class="stage" data-off={st.enabled ? undefined : ""}>
          {head(
            <span class={`stage-status ${ns.active ? "is-ok" : ""}`}>
              {ns.active ? `Active, ${num(ns.latencyMs, "ms", 1)}${ns.resampled ? ", resampled" : ""}` : ns.status ?? "Inactive"}
            </span>,
          )}
          <div class="stage-body">
            <Param label="Strength" unit="%" step={1} range={lim.noiseSuppressionStrength} value={ns.strength} disabled={dis || !ns.available} onChange={(v) => patch("strength", { noiseSuppression: { strength: v } })} />
          </div>
        </li>
      );
    }
    case "gate": {
      const g = mp.gate;
      return (
        <li class="stage" data-off={st.enabled ? undefined : ""}>
          {head()}
          <div class="stage-body">
            <Param label="Threshold" unit="dB" step={1} range={lim.gateThresholdDb} value={g.thresholdDb} disabled={dis} onChange={(v) => patch("thr", { gate: { thresholdDb: v } })} />
            <details class="more">
              <summary>Timing and range</summary>
              <div class="more-grid">
                <Param label="Hysteresis" unit="dB" digits={1} step={0.5} range={lim.gateHysteresisDb} value={g.hysteresisDb} disabled={dis} onChange={(v) => patch("hys", { gate: { hysteresisDb: v } })} />
                <Param label="Attack" unit="ms" digits={1} step={0.1} range={lim.gateAttackMs} value={g.attackMs} disabled={dis} onChange={(v) => patch("att", { gate: { attackMs: v } })} />
                <Param label="Hold" unit="ms" step={10} range={lim.gateHoldMs} value={g.holdMs} disabled={dis} onChange={(v) => patch("hold", { gate: { holdMs: v } })} />
                <Param label="Release" unit="ms" step={5} range={lim.gateReleaseMs} value={g.releaseMs} disabled={dis} onChange={(v) => patch("rel", { gate: { releaseMs: v } })} />
                <Param label="Range" unit="dB" step={1} range={lim.gateRangeDb} value={g.rangeDb} disabled={dis} onChange={(v) => patch("range", { gate: { rangeDb: v } })} />
              </div>
            </details>
          </div>
        </li>
      );
    }
    case "compressor": {
      const c = mp.compressor;
      const manual = c.mode === "manual";
      return (
        <li class="stage" data-off={st.enabled ? undefined : ""}>
          {head()}
          <div class="stage-body stage-comp">
            <div class="seg seg-sm" role="radiogroup" aria-label="Compressor mode">
              {(["simple", "manual"] as const).map((m) => (
                <button key={m} type="button" role="radio" class="seg-btn" aria-checked={c.mode === m} disabled={dis} onClick={() => cmd.patchMic({ compressor: { mode: m } })}>
                  {m === "simple" ? "One knob" : "Manual"}
                </button>
              ))}
            </div>
            {!manual ? (
              <div class="comp-simple">
                <Knob
                  label="Amount"
                  value={c.amount}
                  min={lim.compressorAmount.min}
                  max={lim.compressorAmount.max}
                  disabled={dis}
                  valueText={(v) => `${Math.round(v)}%`}
                  onChange={(v) => patch("amount", { compressor: { amount: v } })}
                />
                <dl class="effective num" aria-label="Settings in use">
                  <div><dt>Threshold</dt><dd>{num(c.effective.thresholdDb, "dB", 1)}</dd></div>
                  <div><dt>Ratio</dt><dd>{num(c.effective.ratio, ":1", 1)}</dd></div>
                  <div><dt>Attack</dt><dd>{num(c.effective.attackMs, "ms", 1)}</dd></div>
                  <div><dt>Release</dt><dd>{num(c.effective.releaseMs, "ms")}</dd></div>
                  <div><dt>Knee</dt><dd>{num(c.effective.kneeDb, "dB", 1)}</dd></div>
                  <div><dt>Makeup</dt><dd>{num(c.effective.makeupDb, "dB", 1)}</dd></div>
                </dl>
              </div>
            ) : (
              <div class="more-grid">
                <Param label="Threshold" unit="dB" digits={1} step={0.5} range={lim.compressorThresholdDb} value={c.thresholdDb} disabled={dis} onChange={(v) => patch("thr", { compressor: { thresholdDb: v } })} />
                <Param label="Ratio" unit=":1" digits={1} step={0.1} range={lim.compressorRatio} value={c.ratio} disabled={dis} onChange={(v) => patch("ratio", { compressor: { ratio: v } })} />
                <Param label="Attack" unit="ms" digits={1} step={0.5} range={lim.compressorAttackMs} value={c.attackMs} disabled={dis} onChange={(v) => patch("att", { compressor: { attackMs: v } })} />
                <Param label="Release" unit="ms" step={5} range={lim.compressorReleaseMs} value={c.releaseMs} disabled={dis} onChange={(v) => patch("rel", { compressor: { releaseMs: v } })} />
                <Param label="Knee" unit="dB" digits={1} step={0.5} range={lim.compressorKneeDb} value={c.kneeDb} disabled={dis} onChange={(v) => patch("knee", { compressor: { kneeDb: v } })} />
                <Param label="Makeup" unit="dB" digits={1} step={0.5} range={lim.compressorMakeupDb} value={c.makeupDb} disabled={dis} onChange={(v) => patch("makeup", { compressor: { makeupDb: v } })} />
              </div>
            )}
          </div>
        </li>
      );
    }
    case "limiter": {
      const l = mp.limiter;
      return (
        <li class="stage" data-off={st.enabled ? undefined : ""}>
          {head()}
          <div class="stage-body">
            <Param label="Ceiling" unit="dB" digits={1} step={0.1} range={lim.limiterCeilingDb} value={l.ceilingDb} disabled={dis} onChange={(v) => patch("ceil", { limiter: { ceilingDb: v } })} />
            <details class="more">
              <summary>Release</summary>
              <div class="more-grid">
                <Param label="Release" unit="ms" step={1} range={lim.limiterReleaseMs} value={l.releaseMs} disabled={dis} onChange={(v) => patch("rel", { limiter: { releaseMs: v } })} />
              </div>
            </details>
          </div>
        </li>
      );
    }
  }
  return null;
}

export function MicPanel() {
  const mp = micProcessing.value;
  const lim = limits.value?.micProcessing;
  const live = interactive.value;
  const [confirm, setConfirm] = useState(false);
  if (!caps.value?.micProcessing) return <p class="empty">This mixer has no mic processing.</p>;
  if (!mp || !lim) return <p class="empty">Waiting for the mic chain.</p>;
  return (
    <div class="mic" style={{ "--ink": "var(--ink-mic)" }}>
      <div class="mic-bar">
        <Switch label="Mic processing" checked={mp.enabled} disabled={!live} onChange={(v) => cmd.patchMic({ enabled: v })} />
        <span class="mic-bar-note">
          {mp.enabled ? (
            <>Adds <b class="num">{num(mp.latencyMs, "ms", 1)}</b> right now.</>
          ) : (
            "Off: the mic goes to apps untouched. Stage settings are kept."
          )}
        </span>
        <button type="button" class="btn btn-quiet" disabled={!live} onClick={() => setConfirm(true)}>
          <IconRefresh size={16} stroke={1.75} aria-hidden="true" />
          Reset stages
        </button>
      </div>
      <MicChain mp={mp} live={live} limits={lim} />
      <ol class="stages" data-chain-off={mp.enabled ? undefined : ""} aria-label="Stage settings, in processing order">
        {mp.order.map((id) => (
          <Stage key={id} id={id} mp={mp} lim={lim} live={live} />
        ))}
      </ol>
      <Dialog
        open={confirm}
        onClose={() => setConfirm(false)}
        title="Reset the mic chain?"
        actions={
          <>
            <button type="button" class="btn btn-quiet" onClick={() => setConfirm(false)}>Cancel</button>
            <button
              type="button"
              class="btn btn-danger"
              onClick={async () => {
                await cmd.resetMic();
                setConfirm(false);
              }}
            >
              Reset stages
            </button>
          </>
        }
      >
        <p>Every stage goes back to its default and the mic EQ back to the Flat mic preset. The processing switch stays as it is.</p>
      </Dialog>
    </div>
  );
}
