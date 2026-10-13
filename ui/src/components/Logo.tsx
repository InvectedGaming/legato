import { useId } from "preact/hooks";

/**
 * The Legato ribbon: one twisted band that rises cyan, peaks blue and lands violet to magenta, redrawn as SVG from
 * Brad's logo artwork. The spectrum gradient lives here and nowhere else in the UI. `glow` adds the soft halo the
 * artwork carries on near-black; the favicon (public/favicon.svg) is the same drawing.
 */
export function LogoMark({ size = 28, glow = true }: { size?: number; glow?: boolean }) {
  const id = useId().replace(/[^a-zA-Z0-9_-]/g, "");
  const g = `lg-${id}`;
  const back = `lgb-${id}`;
  const blur = `lgf-${id}`;
  return (
    <svg class="logo-mark" width={(size * 120) / 90} height={size} viewBox="0 0 120 90" aria-hidden="true" focusable="false">
      <defs>
        <linearGradient id={g} x1="8" y1="0" x2="116" y2="0" gradientUnits="userSpaceOnUse">
          <stop offset="0" stop-color="#22D3EE" />
          <stop offset="0.4" stop-color="#3B6CFF" />
          <stop offset="0.72" stop-color="#8B5CF6" />
          <stop offset="1" stop-color="#E24BD6" />
        </linearGradient>
        <linearGradient id={back} x1="20" y1="0" x2="110" y2="0" gradientUnits="userSpaceOnUse">
          <stop offset="0" stop-color="#1E40AF" />
          <stop offset="0.55" stop-color="#3730A3" />
          <stop offset="1" stop-color="#7C3AED" />
        </linearGradient>
        {glow && (
          <filter id={blur} x="-20%" y="-30%" width="140%" height="160%">
            <feGaussianBlur stdDeviation="3.2" />
          </filter>
        )}
      </defs>
      {glow && (
        <path
          d="M8 64 C24 62 36 10 56 10 C70 10 74 40 80 66 C83 78 88 82 94 76 C100 70 106 56 116 50 C108 58 100 76 92 85 C84 92 75 86 72 68 C67 40 64 20 56 20 C44 20 33 64 8 64 Z"
          fill={`url(#${g})`}
          opacity="0.55"
          filter={`url(#${blur})`}
        />
      )}
      {/* the back face of the twist: a darker band behind the peak and the trough */}
      <path
        d="M22 59 C35 51 45 28 56 28 C64 28 67 48 74 70 C78 82 86 86 94 80 C102 73 108 60 113 53 C105 63 98 79 90 86 C81 93 70 84 67 66 C63 44 61 34 56 34 C46 34 37 55 22 59 Z"
        fill={`url(#${back})`}
        opacity="0.85"
      />
      {/* the front face */}
      <path
        d="M8 64 C24 62 36 10 56 10 C70 10 74 40 80 66 C83 78 88 82 94 76 C100 70 106 56 116 50 C108 58 100 76 92 85 C84 92 75 86 72 68 C67 40 64 20 56 20 C44 20 33 64 8 64 Z"
        fill={`url(#${g})`}
      />
      {/* edge light along the descent, where the artwork turns almost white */}
      <path d="M57 11.5 C69 12 73 40 79 64" fill="none" stroke="#E0F2FE" stroke-opacity="0.7" stroke-width="1.4" stroke-linecap="round" />
    </svg>
  );
}

/** Mark plus the lowercase wordmark. The wordmark is always lowercase: legato. */
export function Logo() {
  return (
    <span class="logo">
      <LogoMark size={32} />
      <span class="logo-word">legato</span>
    </span>
  );
}
