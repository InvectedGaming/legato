import { useEffect, useId, useRef, useState } from "preact/hooks";
import type { ChannelId } from "@client";
import * as cmd from "../lib/commands";
import { caps, channelName, chatMix, interactive, limits } from "../lib/store";
import { inkOf } from "./Apps";

function PairSelect({ side, value, other }: { side: "left" | "right"; value: ChannelId; other: ChannelId }) {
  const id = useId();
  const ids = limits.value?.routableChannelIds ?? [];
  return (
    <span class="chatmix-pick" style={{ "--ink": inkOf(value) }}>
      <label class="sr-only" for={id}>{side === "left" ? "Left channel" : "Right channel"}</label>
      <select
        id={id}
        class="select select-compact"
        value={value}
        disabled={!interactive.value}
        onChange={(e) => cmd.setChatMixPair(side, (e.currentTarget as HTMLSelectElement).value as ChannelId)}
      >
        {ids.map((c) => (
          // The server rejects an equal pair; the other side's channel is still listed so the choice is visible.
          <option key={c} value={c} disabled={c === other}>
            {channelName(c)}
          </option>
        ))}
      </select>
    </span>
  );
}

/** ChatMix: balance between two channels in the monitoring mix. Levels are the server's (leftLevel / rightLevel). */
export function ChatMix() {
  const cm = chatMix.value;
  const lim = limits.value;
  const [local, setLocal] = useState<number | null>(null);
  const dragging = useRef(false);
  const settle = useRef<ReturnType<typeof setTimeout>>();
  useEffect(() => {
    if (cm && local !== null && !dragging.current && Math.abs(cm.balance - local) < 0.005) setLocal(null);
  }, [cm?.balance, local]);
  useEffect(() => () => clearTimeout(settle.current), []);
  if (!cm || !lim || !caps.value?.chatMix) return null;
  const v = local ?? cm.balance;
  const pos = (v - lim.chatMixMin) / (lim.chatMixMax - lim.chatMixMin || 1);
  const set = (x: number) => {
    setLocal(x);
    clearTimeout(settle.current);
    settle.current = setTimeout(() => !dragging.current && setLocal(null), 1200);
    cmd.setChatMixBalance(x);
  };
  const leftName = channelName(cm.left);
  const rightName = channelName(cm.right);
  return (
    <section class="chatmix" aria-label="ChatMix" style={{ "--ink-l": inkOf(cm.left), "--ink-r": inkOf(cm.right), "--pos": pos.toFixed(4) }}>
      <h2 class="chatmix-title">ChatMix</h2>
      <PairSelect side="left" value={cm.left} other={cm.right} />
      <span class="chatmix-level num" aria-hidden="true">{Math.round(cm.leftLevel)}%</span>
      <div class="chatmix-track">
        <input
          type="range"
          class="chatmix-range"
          min={lim.chatMixMin}
          max={lim.chatMixMax}
          step={0.01}
          value={v}
          disabled={!interactive.value}
          aria-label={`Balance between ${leftName} and ${rightName}`}
          aria-valuetext={`${leftName} ${Math.round(cm.leftLevel)} percent, ${rightName} ${Math.round(cm.rightLevel)} percent`}
          onPointerDown={() => (dragging.current = true)}
          onPointerUp={() => (dragging.current = false)}
          onInput={(e) => set(Number((e.currentTarget as HTMLInputElement).value))}
          onDblClick={() => set(0)}
        />
        <span class="chatmix-centre" aria-hidden="true" />
      </div>
      <span class="chatmix-level num" aria-hidden="true">{Math.round(cm.rightLevel)}%</span>
      <PairSelect side="right" value={cm.right} other={cm.left} />
      <button type="button" class="btn btn-quiet btn-sm" disabled={!interactive.value || cm.balance === 0} onClick={() => set(0)}>
        Centre
      </button>
    </section>
  );
}
