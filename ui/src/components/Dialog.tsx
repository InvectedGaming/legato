import { useEffect, useId, useRef } from "preact/hooks";
import type { ComponentChildren } from "preact";

/**
 * Modal dialog on the native <dialog> element (focus trap, Escape, top layer for free). Used only where focus must be
 * protected: naming a preset, confirming a destructive or Windows-persistent action, and the Sonar import report.
 */
export function Dialog({ open, onClose, title, children, actions, wide = false }: {
  open: boolean;
  onClose: () => void;
  title: string;
  children: ComponentChildren;
  actions?: ComponentChildren;
  wide?: boolean;
}) {
  const ref = useRef<HTMLDialogElement>(null);
  const titleId = `dlg-${useId().replace(/[^a-zA-Z0-9_-]/g, "")}`;
  useEffect(() => {
    const d = ref.current;
    if (!d) return;
    if (open && !d.open) d.showModal();
    if (!open && d.open) d.close();
  }, [open]);
  return (
    <dialog
      ref={ref}
      class={`dialog ${wide ? "dialog-wide" : ""}`}
      aria-labelledby={titleId}
      onClose={onClose}
      onClick={(e) => {
        if (e.target === ref.current) onClose(); // click on the backdrop
      }}
    >
      {open && (
        <div class="dialog-body">
          <h2 id={titleId} class="dialog-title">{title}</h2>
          {children}
          {actions && <div class="dialog-actions">{actions}</div>}
        </div>
      )}
    </dialog>
  );
}
