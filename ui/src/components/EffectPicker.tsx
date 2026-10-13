// The add-effect picker: a popover anchored to the "+" that opened it, grouped by catalog category. Each row says what
// the effect does and what it costs in latency; rows that cannot be added here stay visible, dimmed, with the reason.
import { useEffect, useId, useRef } from "preact/hooks";
import { describe } from "../lib/chainstore";
import { num } from "../lib/format";
import { categoryLabel, pickerGroups, type ChainKind, type ChainStage, type EffectDef } from "../lib/chains";

/** The picker is a dense list: one sentence per effect (the inspector shows the whole description). */
export function firstSentence(text: string): string {
  const m = /^(.+?[.!?])(\s|$)/.exec(text);
  return m ? m[1]! : text;
}

export interface PickerRequest {
  /** Insert position in the stage list. */
  at: number;
  /** The button that opened it (anchor, and where focus returns). */
  anchor: HTMLElement;
}

export function EffectPicker({ req, catalog, stages, kind, maxStages, onPick, onClose }: {
  req: PickerRequest | null;
  catalog: EffectDef[] | null;
  stages: ChainStage[];
  kind: ChainKind;
  maxStages: number;
  onPick: (def: EffectDef, at: number) => void;
  onClose: () => void;
}) {
  const pop = useRef<HTMLDivElement>(null);
  const titleId = `pk-${useId().replace(/[^a-zA-Z0-9_-]/g, "")}`;

  useEffect(() => {
    const el = pop.current;
    if (!el) return;
    if (!req) {
      if (el.matches(":popover-open")) el.hidePopover();
      return;
    }
    if (!el.matches(":popover-open")) el.showPopover();
    // Place under (or over) the anchor, inside the viewport; grow from the anchor.
    const r = req.anchor.getBoundingClientRect();
    requestAnimationFrame(() => {
      const w = el.offsetWidth;
      const h = el.offsetHeight;
      let left = r.left + r.width / 2 - 28;
      left = Math.max(8, Math.min(left, innerWidth - w - 8));
      let top = r.bottom + 6;
      let originY = "top";
      if (top + h > innerHeight - 8 && r.top - h - 6 > 8) {
        top = r.top - h - 6;
        originY = "bottom";
      }
      el.style.left = `${left}px`;
      el.style.top = `${Math.max(8, top)}px`;
      el.style.transformOrigin = `${Math.round(r.left + r.width / 2 - left)}px ${originY}`;
      (el.querySelector("[role=menuitem]:not([aria-disabled=true])") as HTMLElement | null ?? el.querySelector<HTMLElement>("[role=menuitem]"))?.focus();
    });
  }, [req]);

  const groups = catalog ? pickerGroups(catalog, stages, kind, maxStages) : [];
  const full = stages.length >= maxStages;

  const onKeyDown = (e: KeyboardEvent) => {
    const list = [...(pop.current?.querySelectorAll<HTMLElement>("[role=menuitem]") ?? [])];
    const i = list.indexOf(document.activeElement as HTMLElement);
    const go = (n: number) => {
      e.preventDefault();
      list[(n + list.length) % list.length]?.focus();
    };
    // Disabled rows stay in the arrow order: their reason is part of what the picker tells you.
    if (e.key === "ArrowDown") go(i + 1);
    else if (e.key === "ArrowUp") go(i - 1);
    else if (e.key === "Home") go(0);
    else if (e.key === "End") go(list.length - 1);
    else if (e.key === "Tab") pop.current?.hidePopover();
  };

  return (
    <div
      ref={pop}
      popover="auto"
      class="picker"
      role="menu"
      aria-labelledby={titleId}
      onKeyDown={onKeyDown}
      onToggle={(e) => {
        if ((e as ToggleEvent).newState === "closed") {
          const a = req?.anchor;
          onClose();
          // Back to the "+" unless focus already went somewhere on purpose.
          if (a?.isConnected && (document.activeElement === document.body || pop.current?.contains(document.activeElement))) a.focus({ preventScroll: true });
        }
      }}
    >
      <div class="picker-head">
        <span id={titleId} class="picker-title">Add effect</span>
        <span class="picker-sub">
          {req ? (req.at >= stages.length ? "At the end of the chain" : `Before stage ${req.at + 1}`) : ""}
          <span class="num"> · {stages.length}/{maxStages}</span>
        </span>
      </div>
      {full && <p class="picker-note">The chain is full. Remove a stage to add another.</p>}
      {!catalog && <p class="picker-note">Loading effects…</p>}
      <div class="picker-body">
        {groups.map((g) => (
          <div key={g.category} class="picker-group" role="group" aria-label={categoryLabel(g.category)}>
            <div class="picker-cat" aria-hidden="true">{categoryLabel(g.category)}</div>
            {g.entries.map(({ def, reason, why }) => {
              const descId = `${titleId}-${def.type}`;
              return (
                <button
                  key={def.type}
                  type="button"
                  role="menuitem"
                  class="picker-item"
                  aria-disabled={reason ? true : undefined}
                  aria-describedby={descId}
                  onClick={() => {
                    if (reason || !req) return;
                    const at = req.at;
                    pop.current?.hidePopover();
                    onPick(def, at);
                  }}
                >
                  <span class="picker-name">{def.name}</span>
                  <span class="picker-lat num" title="Latency this effect adds">
                    {def.latencyMs > 0 ? `+${num(def.latencyMs, "ms", def.latencyMs < 10 ? 1 : 0)}` : "0 ms"}
                  </span>
                  <span id={descId} class="picker-desc">
                    {why ? <span class="picker-why">{why}.</span> : null}
                    {why ? " " : ""}
                    {firstSentence(describe(def))}
                    {def.hint ? <span class="picker-hint"> {def.hint}</span> : null}
                  </span>
                </button>
              );
            })}
          </div>
        ))}
      </div>
    </div>
  );
}
