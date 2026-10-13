// The Effects tab: one effect chain per channel, picked like the EQ tab's channel. Shown only when the server offers
// editable chains (capability effectChains); otherwise the Mic chain tab keeps the fixed mic chain view.
import { useEffect } from "preact/hooks";
import type { ChannelId } from "@client";
import { chainView, startChains } from "../lib/chainstore";
import { channelName, channels } from "../lib/store";
import { fxChannel } from "../lib/view";
import { inkOf } from "./Apps";
import { ChainAnnouncer, ChainEditor } from "./ChainEditor";

export function EffectsPanel() {
  useEffect(() => startChains(), []);
  const ids = channels.value.filter((c) => c.kind === "playback" || c.kind === "microphone").map((c) => c.id as ChannelId);
  if (!ids.length) return <p class="empty">Waiting for the channels.</p>;
  const id: ChannelId = ids.includes(fxChannel.value) ? fxChannel.value : ids[0]!;
  return (
    <div class="fx-panel">
      <div class="seg" role="tablist" aria-label="Effects channel">
        {ids.map((c) => {
          const v = chainView(c);
          return (
            <button
              key={c}
              type="button"
              role="tab"
              class="seg-btn"
              aria-selected={c === id}
              style={{ "--ink": inkOf(c) }}
              onClick={() => (fxChannel.value = c)}
            >
              <span class="seg-swatch" aria-hidden="true" />
              {channelName(c)}
              {v && !v.enabled && <span class="seg-off">off</span>}
              {v && v.enabled && v.stages.length > 0 && <span class="seg-count num" aria-label={`${v.stages.length} stages`}>{v.stages.length}</span>}
            </button>
          );
        })}
      </div>
      <ChainEditor key={id} ch={id} />
      <ChainAnnouncer />
    </div>
  );
}
