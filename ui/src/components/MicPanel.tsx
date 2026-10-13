import { useEffect, useRef, useState } from "preact/hooks";
import type { ComponentChildren } from "preact";
import type { MicMeters, MicProcessing, MicStageId, components } from "@client";
import { IconAdjustmentsHorizontal, IconRefresh } from "@tabler/icons-preact";
import * as cmd from "../lib/commands";
import { num } from "../lib/format";
import { onMicMeters } from "../lib/meters";
import { caps, eqs, interactive, limits, micProcessing } from "../lib/store";
import { openPanel } from "../lib/view";
import { Switch } from "./Controls";
import { Dialog } from "./Dialog";
import { Knob } from "./Knob";
import { Meter } from "./Meter";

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

/** Live gain-reduction readout for one stage, written straight from the meter stream. */
function Reduction({ pick, label }: { pick: (m: MicMeters) => number; label: string }) {
  const ref = useRef<HTMLSpanElement>(null);
  const bar = useRef<HTMLSpanElement>(null);
  useEffect(
    () =>
      onMicMeters((m) => {
        const v = m && m.active ? pick(m) : 0;
        if (ref.current) ref.current.textContent = v > 0.05 ? `−${v.toFixed(1)} dB` : "0 dB";
        // Display scale only: a full bar is 24 dB of reduction.
        if (bar.current) bar.current.style.transform = `scaleX(${Math.min(1, v / 24).toFixed(3)})`;
      }),
    [],
  );
  return (
    <span class="gr" title={`${label} gain reduction`}>
      <span class="gr-track" aria-hidden="true"><span ref={bar} class="gr-fill" /></span>
      <span ref={ref} class="gr-value num">0 dB</span>
    </span>
  );
}

function LiveStrip() {
  const gate = useRef<HTMLSpanElement>(null);
  const vad = useRef<HTMLSpanElement>(null);
  const idle = useRef<HTMLSpanElement>(null);
  useEffect(
    () =>
      onMicMeters((m) => {
        if (gate.current) {
          const open = m ? m.gateOpen : true;
          gate.current.dataset.state = !m || !m.active ? "idle" : open ? "open" : "closed";
          gate.current.textContent = !m || !m.active ? "Gate idle" : open ? "Gate open" : "Gate closed";
        }
        if (vad.current) vad.current.textContent = m?.voiceProbability == null ? "n/a" : `${Math.round(m.voiceProbability * 100)}%`;
        if (idle.current) idle.current.hidden = !!m?.active;
      }),
    [],
  );
  return (
    <div class="mic-live">
      <div class="mic-live-meter">
        <span class="field-label">In</span>
        <Meter horizontal source={(m) => m.micProcessing.input} label="Mic level after input gain" />
      </div>
      <div class="mic-live-meter">
        <span class="field-label">Out</span>
        <Meter horizontal source={(m) => m.micProcessing.output} label="Mic level at the end of the chain" />
      </div>
      <span ref={gate} class="gate-state" data-state="idle">Gate idle</span>
      <span class="mic-live-vad">
        <span class="field-label">Voice</span> <span ref={vad} class="num">n/a</span>
      </span>
      <span ref={idle} class="field-hint">No mic audio right now.</span>
    </div>
  );
}

function Stage({ id, mp, lim, live }: { id: MicStageId; mp: MicProcessing; lim: Lim; live: boolean }) {
  const patch = (key: string, body: Parameters<typeof cmd.patchMic>[0]) => cmd.patchMicLatest(`${id}/${key}`, body);

  if (id === "eq") {
    const q = eqs.value.find((e) => e.channel === "mic");
    if (!q || !caps.value?.micEq) return null;
    return (
      <li class="stage" data-off={q.eq.enabled ? undefined : ""}>
        <div class="stage-head">
          <Switch label={TITLES.eq} checked={q.eq.enabled} disabled={!live} onChange={(v) => cmd.patchEq("mic", { enabled: v })} />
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
      <Switch label={TITLES[id]} checked={st.enabled} disabled={!live} onChange={(v) => cmd.patchMic({ [id]: { enabled: v } })} />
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
          {head(<Reduction label="Gate" pick={(m) => m.gateReductionDb} />)}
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
          {head(<Reduction label="Compressor" pick={(m) => m.compressorReductionDb} />)}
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
          {head(<Reduction label="Limiter" pick={(m) => m.limiterReductionDb} />)}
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
      <LiveStrip />
      <ol class="stages" data-chain-off={mp.enabled ? undefined : ""} aria-label="Processing order">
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
