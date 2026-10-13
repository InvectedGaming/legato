import { signal } from "@preact/signals";

export type Notice = {
  id: number;
  tone: "error" | "info" | "success";
  title: string;
  body?: string;
  sticky?: boolean;
  /** One action button (Undo). Running it dismisses the notice. */
  action?: { label: string; run: () => void };
  /** Milliseconds on screen (default 4.5 s, errors 8 s). */
  ms?: number;
};

export const notices = signal<Notice[]>([]);
let seq = 0;

export function notify(n: Omit<Notice, "id">): number {
  const id = ++seq;
  // Collapse an identical notice that is already on screen instead of stacking duplicates.
  const rest = notices.value.filter((x) => !(x.title === n.title && x.body === n.body));
  notices.value = [...rest, { ...n, id }].slice(-4);
  if (!n.sticky) setTimeout(() => dismiss(id), n.ms ?? (n.tone === "error" ? 8000 : 4500));
  return id;
}

export function dismiss(id: number): void {
  notices.value = notices.value.filter((n) => n.id !== id);
}
