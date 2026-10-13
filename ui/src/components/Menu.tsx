import { useId, useRef } from "preact/hooks";
import type { ComponentChildren } from "preact";
import { IconCheck } from "@tabler/icons-preact";

export type MenuItem =
  | { kind?: "item"; label: string; onSelect: () => void; disabled?: boolean; hint?: string; tone?: "danger"; checked?: boolean }
  | { kind: "note"; text: ComponentChildren }
  | { kind: "separator" };

/**
 * A button that opens a menu in the top layer (popover API: light dismiss, Escape, escapes overflow clipping).
 * The menu is placed under its trigger and grows from it. Arrow keys move between items.
 */
export function Menu({ label, trigger, items, class: cls = "", align = "start" }: {
  label: string;
  trigger: ComponentChildren;
  items: MenuItem[];
  class?: string;
  align?: "start" | "end";
}) {
  const id = useId().replace(/[^a-zA-Z0-9_-]/g, "");
  const btn = useRef<HTMLButtonElement>(null);
  const pop = useRef<HTMLDivElement>(null);

  const place = (e: Event) => {
    const t = e as ToggleEvent;
    const el = pop.current;
    const b = btn.current;
    if (!el || !b) return;
    b.setAttribute("aria-expanded", String(t.newState === "open"));
    if (t.newState !== "open") return;
    const r = b.getBoundingClientRect();
    el.style.minWidth = `${Math.max(180, r.width)}px`;
    // Measure after it is shown, then flip/clamp into the viewport.
    requestAnimationFrame(() => {
      const w = el.offsetWidth;
      const h = el.offsetHeight;
      let left = align === "end" ? r.right - w : r.left;
      left = Math.max(8, Math.min(left, innerWidth - w - 8));
      let top = r.bottom + 6;
      let origin = "top";
      if (top + h > innerHeight - 8 && r.top - h - 6 > 8) {
        top = r.top - h - 6;
        origin = "bottom";
      }
      el.style.left = `${left}px`;
      el.style.top = `${Math.max(8, top)}px`;
      el.style.transformOrigin = `${align === "end" ? "right" : "left"} ${origin}`;
      (el.querySelector("[role=menuitem]:not([aria-disabled=true]), [role=menuitemradio]:not([aria-disabled=true])") as HTMLElement | null)?.focus();
    });
  };

  const onKeyDown = (e: KeyboardEvent) => {
    const list = [...(pop.current?.querySelectorAll<HTMLElement>("[role=menuitem], [role=menuitemradio]") ?? [])].filter(
      (x) => x.getAttribute("aria-disabled") !== "true",
    );
    const i = list.indexOf(document.activeElement as HTMLElement);
    const go = (n: number) => {
      e.preventDefault();
      list[(n + list.length) % list.length]?.focus();
    };
    if (e.key === "ArrowDown") go(i + 1);
    else if (e.key === "ArrowUp") go(i - 1);
    else if (e.key === "Home") go(0);
    else if (e.key === "End") go(list.length - 1);
    else if (e.key === "Tab") pop.current?.hidePopover();
  };

  const close = () => {
    pop.current?.hidePopover();
    btn.current?.focus();
  };

  return (
    <>
      <button
        ref={btn}
        type="button"
        class={cls}
        aria-label={label}
        title={label}
        aria-haspopup="menu"
        aria-expanded="false"
        popovertarget={`m-${id}`}
      >
        {trigger}
      </button>
      <div ref={pop} id={`m-${id}`} popover="auto" class="menu" role="menu" aria-label={label} onToggle={place} onKeyDown={onKeyDown}>
        {items.map((it, i) => {
          if (it.kind === "separator") return <div key={i} class="menu-sep" role="separator" />;
          if (it.kind === "note") return <div key={i} class="menu-note">{it.text}</div>;
          return (
            <button
              key={i}
              type="button"
              role={it.checked === undefined ? "menuitem" : "menuitemradio"}
              aria-checked={it.checked === undefined ? undefined : it.checked}
              aria-disabled={it.disabled || undefined}
              class={`menu-item ${it.tone === "danger" ? "is-danger" : ""}`}
              onClick={() => {
                if (it.disabled) return;
                close();
                it.onSelect();
              }}
            >
              <span class="menu-check" aria-hidden="true">{it.checked && <IconCheck size={14} stroke={2} />}</span>
              <span class="menu-label">{it.label}</span>
              {it.hint && <span class="menu-hint">{it.hint}</span>}
            </button>
          );
        })}
      </div>
    </>
  );
}
