import { useEffect, useRef } from "preact/hooks";
import type { Meters } from "@client";
import { bindMeter } from "../lib/meters";

type Key = Exclude<keyof Meters, "micProcessing" | "stages">;

/** A vertical (default) or horizontal level bar driven straight from the meter stream, outside the render cycle. */
export function Meter({ source, label, horizontal = false, class: cls = "" }: {
  source: Key | ((m: Meters) => number);
  label: string;
  horizontal?: boolean;
  class?: string;
}) {
  const ref = useRef<HTMLDivElement>(null);
  const src = useRef(source);
  src.current = source;
  useEffect(() => {
    if (!ref.current) return;
    return bindMeter(ref.current, typeof source === "function" ? (m) => (src.current as (m: Meters) => number)(m) : source);
    // The key is stable per meter; a function source is read through the ref.
  }, [typeof source === "function" ? "fn" : source]);
  return (
    <div ref={ref} class={`meter ${horizontal ? "meter-h" : "meter-v"} ${cls}`} role="img" aria-label={label}>
      <div class="meter-fill" />
      <div class="meter-peak" />
    </div>
  );
}
