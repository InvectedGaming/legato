// Drag-to-reorder geometry, pure so it can be tested. Boxes are in the rail's own coordinates (relative to the list
// element), which do not change when the rail or the page scrolls.

export interface Box {
  x: number;
  y: number;
  w: number;
  h: number;
}

const cx = (b: Box) => b.x + b.w / 2;
const cy = (b: Box) => b.y + b.h / 2;

/**
 * Where a dragged stage would land: the slot whose centre is nearest the dragged card's centre. Works for a row, a
 * column or a wrapped grid alike, because it only compares distances.
 */
export function targetIndex(slots: readonly Box[], dragged: Box): number {
  let best = 0;
  let bestD = Infinity;
  const x = cx(dragged);
  const y = cy(dragged);
  slots.forEach((s, i) => {
    const d = (cx(s) - x) ** 2 + (cy(s) - y) ** 2;
    if (d < bestD) {
      bestD = d;
      best = i;
    }
  });
  return best;
}

/** The slot item `i` shows in while the item at `from` hovers over slot `to` (the others step aside by one). */
export function slotOf(i: number, from: number, to: number): number {
  if (i === from) return to;
  if (from < to && i > from && i <= to) return i - 1;
  if (from > to && i >= to && i < from) return i + 1;
  return i;
}

/**
 * Auto-scroll speed near an edge, in px per frame: 0 outside the zone, growing to `max` at the edge (and beyond it).
 * Negative scrolls towards `start`.
 */
export function edgeSpeed(pos: number, start: number, end: number, zone = 56, max = 18): number {
  if (end - start < zone * 2.5) zone = (end - start) / 3;
  if (pos < start + zone) return -Math.round(max * Math.min(1, (start + zone - pos) / zone));
  if (pos > end - zone) return Math.round(max * Math.min(1, (pos - (end - zone)) / zone));
  return 0;
}

/** Pointer travel before a press becomes a drag (a smaller move is a click). Touch gets more room for a shaky finger. */
export const dragThreshold = (pointerType: string): number => (pointerType === "touch" ? 8 : 4);
