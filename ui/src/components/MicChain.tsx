// The mic signal chain, live: one node per stage in processing order, joined by a wire that carries the level.
// Every live value comes from the meter stream (`meters.micProcessing` plus the raw `mic` level) and is written
// straight to the DOM: bars through the shared meter loop (lib/meters.ts, CSS --level), text and the gate state from
// one frame listener, throttled so numbers stay readable. Nothing here re-renders at the 25 Hz frame rate.
import { useEffect, useRef } from "preact/hooks";
import type { Meters, MicMeters, MicProcessing, MicStageId } from "@client";
import * as cmd from "../lib/commands";
import { hz, num } from "../lib/format";
import { bindMeter, latestMeters, onMeterFrame } from "../lib/meters";
import { grFraction, wireLevel } from "../lib/micchain";
import { caps, eqs } from "../lib/store";
import { Switch } from "./Controls";
import { useResponse } from "./EqCurve";

type Read = (m: Meters) => number;

/** Visible node names. Each switch's accessible name starts with this text (WCAG 2.5.3). */
const SHORT: Record<MicStageId, string> = {
  inputGain: "Gain",
  highPass: "High-pass",
  noiseSuppression: "Denoiser",
  gate: "Gate",
  eq: "EQ",
  compressor: "Compressor",
  limiter: "Limiter",
};
const SWITCH_LABEL: Record<MicStageId, string> = {
  inputGain: "Gain (input trim)",
  highPass: "High-pass",
  noiseSuppression: "Denoiser (noise suppression)",
  gate: "Gate (noise gate)",
  eq: "EQ (mic EQ)",
  compressor: "Compressor",
  limiter: "Limiter",
};

/** Text readouts refresh at most this often, holding the largest value seen in between. */
const TEXT_MS = 120;

const MINUS = "−";
const grText = (v: number) => (v > 0.05 ? `${MINUS}${v.toFixed(1)} dB` : "0 dB");

/** A level-driven element bound to the shared meter loop; the reader is followed through a ref. */
function useBar(read: Read) {
  const ref = useRef<HTMLSpanElement>(null);
  const src = useRef(read);
  src.current = read;
  useEffect(() => (ref.current ? bindMeter(ref.current, (m) => src.current(m)) : undefined), []);
  return ref;
}

/** The wire into a node: glow and travelling dots follow the level it carries. */
function Wire({ read }: { read: Read }) {
  const ref = useBar(read);
  return (
    <span ref={ref} class="cw" aria-hidden="true">
      <span class="cw-flow" />
    </span>
  );
}

/** A gain-reduction bar that grows from the right, like the reduction it shows. */
function GrBar({ pick }: { pick: (m: MicMeters) => number }) {
  const ref = useBar((m) => (m.micProcessing.active ? grFraction(pick(m.micProcessing)) : 0));
  return <span ref={ref} class="cgr" aria-hidden="true" />;
}

/** Bookend: the mic as it arrives, or the chain's output. */
function Terminal({ kind, read, label }: { kind: "in" | "out"; read: Read; label: string }) {
  const ref = useBar(read);
  return (
    <li class={`cn cn-term cn-${kind}`}>
      <div class="cn-card">
        <span class="cn-name">{kind === "in" ? "Mic" : "Out"}</span>
        <span ref={ref} class="cterm-meter" role="img" aria-label={label}>
          <span class="cterm-fill" />
        </span>
      </div>
    </li>
  );
}

function HighPassGlyph({ hzValue, min, max }: { hzValue: number; min: number; max: number }) {
  // Schematic only: the knee sits at the cutoff on a log axis over the stage's own range.
  const t = (Math.log(hzValue) - Math.log(min)) / (Math.log(max) - Math.log(min));
  const k = 14 + Math.max(0, Math.min(1, t)) * 52;
  return (
    <svg class="cglyph" viewBox="0 0 100 28" preserveAspectRatio="none" aria-hidden="true">
      <path class="cglyph-line" d={`M${(k - 16).toFixed(1)} 27 C ${(k - 6).toFixed(1)} 9, ${(k - 2).toFixed(1)} 7, ${(k + 8).toFixed(1)} 7 L 100 7`} />
    </svg>
  );
}

function EqGlyph() {
  const q = eqs.value.find((e) => e.channel === "mic");
  const res = useResponse("mic", q, 48);
  const pts = res?.points ?? [];
  let d = "M0 14 L100 14";
  if (pts.length > 1) {
    const lo = Math.log(pts[0]!.frequency);
    const hi = Math.log(pts[pts.length - 1]!.frequency);
    const span = 12; // display range only: +-12 dB fills the glyph
    d = pts
      .map((p, i) => {
        const x = ((Math.log(p.frequency) - lo) / (hi - lo)) * 100;
        const y = 14 - (Math.max(-span, Math.min(span, p.gainDb)) / span) * 11;
        return `${i ? "L" : "M"}${x.toFixed(1)} ${y.toFixed(1)}`;
      })
      .join(" ");
  }
  return (
    <svg class="cglyph" viewBox="0 0 100 28" preserveAspectRatio="none" aria-hidden="true">
      <path class="cglyph-axis" d="M0 14 L100 14" />
      <path class="cglyph-line" d={d} />
    </svg>
  );
}

/** Text slots the frame listener writes. */
interface Slots {
  gate?: HTMLSpanElement | null;
  gateGr?: HTMLSpanElement | null;
  comp?: HTMLSpanElement | null;
  lim?: HTMLSpanElement | null;
  vad?: HTMLSpanElement | null;
}

export function MicChain({ mp, live, limits }: {
  mp: MicProcessing;
  live: boolean;
  limits: { highPassHz: { min: number; max: number } };
}) {
  const root = useRef<HTMLDivElement>(null);
  const slots = useRef<Slots>({});
  // The wires read through this, so a chain or stage switch changes what they carry without rebinding.
  const state = useRef(mp);
  state.current = mp;

  useEffect(() => {
    let last = 0;
    let gate = 0;
    let comp = 0;
    let lim = 0;
    let vad: number | null = null;
    let liveAttr = "";
    const write = (m: MicMeters | null) => {
      const s = slots.current;
      const on = !!m?.active;
      if (s.gateGr) s.gateGr.textContent = on ? grText(gate) : "0 dB";
      if (s.comp) s.comp.textContent = on ? grText(comp) : "0 dB";
      if (s.lim) s.lim.textContent = on ? grText(lim) : "0 dB";
      if (s.vad) s.vad.textContent = on && vad !== null ? `${Math.round(vad * 100)}%` : "n/a";
      gate = comp = lim = 0;
      vad = null;
    };
    const frame = (all: Meters | null) => {
      const m = all?.micProcessing ?? null;
      const el = root.current;
      // Signal present anywhere on the wire (the raw mic counts: with the chain off it passes straight through).
      const flowing = !!all && (all.mic > 0.002 || (!!m?.active && (m.input > 0.002 || m.output > 0.002)));
      const la = flowing ? "1" : "";
      if (el && la !== liveAttr) {
        liveAttr = la;
        if (la) el.dataset.live = "";
        else delete el.dataset.live;
      }
      // The gate changes state at once (the engine already adds hysteresis and hold).
      const gs = !m || !m.active ? "idle" : m.gateOpen ? "open" : "closed";
      const pill = slots.current.gate;
      if (pill && pill.dataset.state !== gs) {
        pill.dataset.state = gs;
        pill.textContent = gs === "idle" ? "Idle" : gs === "open" ? "Open" : "Closed";
      }
      if (m?.active) {
        gate = Math.max(gate, m.gateReductionDb);
        comp = Math.max(comp, m.compressorReductionDb);
        lim = Math.max(lim, m.limiterReductionDb);
        if (m.voiceProbability !== null) vad = Math.max(vad ?? 0, m.voiceProbability);
      }
      const now = performance.now();
      if (all && now - last < TEXT_MS) return;
      last = now;
      write(m);
    };
    frame(latestMeters());
    return onMeterFrame(frame);
  }, []);

  const order = mp.order;
  /** What the wire entering node `i` carries (lib/micchain.ts), read through the latest state. */
  const wireRead = (i: number): Read => (m) => wireLevel(state.current.order, i, state.current.enabled, m);
  const micEq = eqs.value.find((e) => e.channel === "mic");
  const hasEq = !!caps.value?.micEq && !!micEq;
  const ns = mp.noiseSuppression;

  const node = (id: MicStageId, i: number) => {
    if (id === "eq" && !hasEq) return null;
    const enabled = id === "eq" ? micEq!.eq.enabled : mp[id].enabled;
    // A stage that is off (or the whole chain off) passes the signal straight through: its readouts give way to a
    // plain through-line, so the node says "nothing happens here" by shape, not by fading.
    const bypass = !enabled || !mp.enabled;
    const toggle = (v: boolean) => (id === "eq" ? cmd.patchEq("mic", { enabled: v }) : cmd.patchMic({ [id]: { enabled: v } }));
    let body;
    let foot;
    switch (id) {
      case "inputGain":
        body = <InLevel />;
        foot = <><span class="cfoot-label">Trim </span>{num(mp.inputGain.gainDb, "dB", 1)}</>;
        break;
      case "highPass":
        body = <HighPassGlyph hzValue={mp.highPass.frequencyHz} min={limits.highPassHz.min} max={limits.highPassHz.max} />;
        foot = <><span class="cfoot-label">Cutoff </span>{hz(mp.highPass.frequencyHz)}</>;
        break;
      case "noiseSuppression":
        body = (
          <span class="cvad">
            <span class="cvad-head">
              <span class="cvad-label">Voice</span>
              <span ref={(e) => void (slots.current.vad = e)} class="num">n/a</span>
            </span>
            <VadBar />
          </span>
        );
        foot = ns.active ? (
          <span class="cstat is-ok">
            <span class="cdot" aria-hidden="true" />
            Active, +{num(ns.latencyMs, "ms", 1)}
          </span>
        ) : (
          <span class="cstat">{enabled && mp.enabled ? "Not running" : "Inactive"}</span>
        );
        break;
      case "gate":
        body = (
          <span class="cgate">
            <span ref={(e) => void (slots.current.gate = e)} class="cgate-pill" data-state="idle">Idle</span>
            <span class="cgr-row">
              <GrBar pick={(m) => m.gateReductionDb} />
              <span ref={(e) => void (slots.current.gateGr = e)} class="cgr-value num">0 dB</span>
            </span>
          </span>
        );
        foot = <><span class="cfoot-label">Threshold </span>{num(mp.gate.thresholdDb, "dB")}</>;
        break;
      case "eq":
        body = <EqGlyph />;
        foot = <span class="cname-text">{micEq!.presetName ?? "Custom"}{micEq!.modified ? " (edited)" : ""}</span>;
        break;
      case "compressor":
        body = (
          <span class="cgr-row cgr-big">
            <GrBar pick={(m) => m.compressorReductionDb} />
            <span ref={(e) => void (slots.current.comp = e)} class="cgr-value num">0 dB</span>
          </span>
        );
        foot =
          mp.compressor.mode === "simple" ? (
            <><span class="cfoot-label">Amount </span>{num(mp.compressor.amount, "%")}<span class="cfoot-sub">, {num(mp.compressor.effective.ratio, ":1", 1)}</span></>
          ) : (
            <><span class="cfoot-label">Ratio </span>{num(mp.compressor.ratio, ":1", 1)}</>
          );
        break;
      case "limiter":
        body = (
          <span class="cgr-row cgr-big">
            <GrBar pick={(m) => m.limiterReductionDb} />
            <span ref={(e) => void (slots.current.lim = e)} class="cgr-value num">0 dB</span>
          </span>
        );
        foot = <><span class="cfoot-label">Ceiling </span>{num(mp.limiter.ceilingDb, "dB", 1)}</>;
        break;
    }
    return (
      <li key={id} class="cn" data-stage={id} data-off={bypass ? "" : undefined}>
        <Wire read={wireRead(i)} />
        <div class="cn-card">
          <div class="cn-head">
            <span class="cn-name" aria-hidden="true">{SHORT[id]}</span>
            <Switch size="sm" hideLabel label={SWITCH_LABEL[id]} checked={enabled} disabled={!live} onChange={toggle} />
          </div>
          <div class="cn-live">{bypass ? <Passthrough /> : body}</div>
          <div class="cn-foot num">{enabled ? foot : <span class="cname-text">Bypassed</span>}</div>
        </div>
      </li>
    );
  };

  return (
    <div ref={root} class="chain" data-chain-off={mp.enabled ? undefined : ""}>
      <ol class="chain-rail" aria-label="Signal chain, in processing order">
        <Terminal kind="in" read={(m) => m.mic} label="Mic level as it arrives" />
        {order.map((id, i) => node(id, i))}
        <li class="cn cn-term cn-out">
          <Wire read={wireRead(order.length)} />
          <div class="cn-card">
            <span class="cn-name">Out</span>
            <OutMeter on={mp.enabled} />
          </div>
        </li>
      </ol>
    </div>
  );
}

/** A bypassed stage: the wire runs straight through. */
function Passthrough() {
  return (
    <svg class="cglyph cglyph-pass" viewBox="0 0 100 28" preserveAspectRatio="none" aria-hidden="true">
      <path class="cglyph-axis" d="M0 14 L100 14" />
    </svg>
  );
}

/** Level after the input gain, inside the Gain node. */
function InLevel() {
  const ref = useBar((m) => (m.micProcessing.active ? m.micProcessing.input : 0));
  return <span ref={ref} class="clevel" role="img" aria-label="Level after the input gain"><span class="clevel-fill" /></span>;
}

function VadBar() {
  const ref = useBar((m) => (m.micProcessing.active ? m.micProcessing.voiceProbability ?? 0 : 0));
  return <span ref={ref} class="cvad-bar" aria-hidden="true" />;
}

function OutMeter({ on }: { on: boolean }) {
  const st = useRef(on);
  st.current = on;
  const ref = useBar((m) => (st.current ? (m.micProcessing.active ? m.micProcessing.output : 0) : m.mic));
  return (
    <span ref={ref} class="cterm-meter" role="img" aria-label="Mic level at the end of the chain">
      <span class="cterm-fill" />
    </span>
  );
}
