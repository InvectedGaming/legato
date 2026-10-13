import { useEffect, useRef, useState } from "preact/hooks";
import type { ComponentChildren } from "preact";

/** On/off switch (role=switch). */
export function Switch({ checked, onChange, label, disabled, hideLabel = false, size = "md" }: {
  checked: boolean;
  onChange: (v: boolean) => void;
  label: string;
  disabled?: boolean;
  hideLabel?: boolean;
  size?: "sm" | "md";
}) {
  return (
    <button
      type="button"
      role="switch"
      aria-checked={checked}
      aria-label={hideLabel ? label : undefined}
      disabled={disabled}
      class={`switch switch-${size}`}
      onClick={() => onChange(!checked)}
    >
      <span class="switch-track" aria-hidden="true">
        <span class="switch-thumb" />
      </span>
      {!hideLabel && <span class="switch-label">{label}</span>}
    </button>
  );
}

/**
 * Text that becomes an input to rename. Enter or blur saves, Escape cancels. An empty value is sent as-is
 * (the API treats "" as "reset to the default name").
 */
export function InlineName({ value, onSave, maxLength, label, disabled, class: cls = "", editRequest = 0 }: {
  value: string;
  /** Bump to start editing from outside (a menu's "Rename" item). */
  editRequest?: number;
  onSave: (v: string) => void;
  maxLength: number;
  label: string;
  disabled?: boolean;
  class?: string;
}) {
  const [editing, setEditing] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  const cancelled = useRef(false);
  useEffect(() => {
    if (editRequest > 0 && !disabled) setEditing(true);
  }, [editRequest]);
  useEffect(() => {
    if (editing) {
      input.current?.focus();
      input.current?.select();
    }
  }, [editing]);
  if (!editing) {
    return (
      <button
        type="button"
        class={`inline-name ${cls}`}
        title={disabled ? value : `${value} (double-click to rename)`}
        aria-label={`${value}. Rename ${label}`}
        disabled={disabled}
        onDblClick={() => !disabled && setEditing(true)}
        onKeyDown={(e) => {
          if (e.key === "Enter" || e.key === "F2") {
            e.preventDefault();
            setEditing(true);
          }
        }}
      >
        <span class="inline-name-text">{value}</span>
      </button>
    );
  }
  const finish = () => {
    setEditing(false);
    const v = input.current?.value ?? value;
    if (!cancelled.current && v.trim() !== value) onSave(v.trim());
    cancelled.current = false;
  };
  return (
    <input
      ref={input}
      class={`inline-name-input ${cls}`}
      defaultValue={value}
      maxLength={maxLength}
      aria-label={`New name for ${label}. Empty resets the default.`}
      onKeyDown={(e) => {
        if (e.key === "Enter") input.current?.blur();
        if (e.key === "Escape") {
          cancelled.current = true;
          input.current?.blur();
        }
      }}
      onBlur={finish}
    />
  );
}

/** Imperative rename: lets a menu item start editing an InlineName elsewhere. */
export function useRenameTrigger(): [number, () => void] {
  const [n, setN] = useState(0);
  return [n, () => setN((x) => x + 1)];
}

export function Field({ label, children, hint }: { label: string; children: ComponentChildren; hint?: ComponentChildren }) {
  return (
    <label class="field">
      <span class="field-label">{label}</span>
      {children}
      {hint && <span class="field-hint">{hint}</span>}
    </label>
  );
}
