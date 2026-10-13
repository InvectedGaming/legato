import { useEffect, useRef } from "preact/hooks";
import type { Meters } from "@client";
import { bindMeter } from "../lib/meters";

type Key = Exclude<keyof Meters, "micProcessing" | "stages" | "sends" | "clip">;

/** A vertical (default) or horizontal level bar driven straight from the meter stream, outside the render cycle. */
export function Meter({ source, clip, label, horizontal = false, class: cls = "" }: {
  source: Key | ((m: Meters) => number);
  /** Optional clip indicator (a lit cap at the top of the meter, held briefly). */
  clip?: (m: Meters) => boolean;
  label: string;
  horizontal?: boolean;
  class?: string;
}) {
  const ref = useRef<HTMLDivElement>(null);
  const src = useRef(source);
  src.current = source;
  const clipRef = useRef(clip);
  clipRef.current = clip;
  const hasClip = clip !== undefined;
  useEffect(() => {
    if (!ref.current) return;
    return bindMeter(
      ref.current,
      typeof source === "function" ? (m) => (src.current as (m: Meters) => number)(m) : source,
      hasClip ? (m) => clipRef.current?.(m) ?? false : undefined,
    );
    // The key is stable per meter; function sources are read through refs.
  }, [typeof source === "function" ? "fn" : source, hasClip]);
  return (
    <div ref={ref} class={`meter ${horizontal ? "meter-h" : "meter-v"} ${cls}`} role="img" aria-label={label}>
      <div class="meter-fill" />
      <div class="meter-peak" />
      {hasClip && <div class="meter-clip" title="Clipped before the fader (input or EQ reached 0 dBFS)" />}
    </div>
  );
}
