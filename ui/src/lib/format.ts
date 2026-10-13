// Display formatting only. Values are the server's; this just prints them.
const MINUS = "−";

/** "+3.0 dB", "−6.2 dB", "−∞ dB" (null = silence). */
export function db(v: number | null | undefined, digits = 1): string {
  if (v === null || v === undefined || !Number.isFinite(v)) return `${MINUS}∞ dB`;
  const s = Math.abs(v).toFixed(digits);
  if (Number(s) === 0) return `${(0).toFixed(digits)} dB`;
  return `${v > 0 ? "+" : MINUS}${s} dB`;
}

/** A number with a unit and sign handling for negative values. */
export function num(v: number, unit = "", digits = 0): string {
  const s = Math.abs(v).toFixed(digits);
  const sign = v < 0 && Number(s) !== 0 ? MINUS : "";
  return `${sign}${s}${unit ? (unit === "%" || unit === ":1" ? unit : ` ${unit}`) : ""}`;
}

export function hz(v: number): string {
  if (v >= 1000) {
    const k = v / 1000;
    return `${k >= 10 ? k.toFixed(1).replace(/\.0$/, "") : k.toFixed(2).replace(/0$/, "").replace(/\.0$/, "")} kHz`;
  }
  return `${Math.round(v)} Hz`;
}

export function clamp(v: number, lo: number, hi: number): number {
  return Math.min(hi, Math.max(lo, v));
}
