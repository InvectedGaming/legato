import type { AppSession, ChannelId } from "@client";
import { IconDots, IconPlayerPlayFilled } from "@tabler/icons-preact";
import { resetApp, routeApp } from "../lib/commands";
import { caps, channelName, channels, interactive, limits } from "../lib/store";
import { draggingPid } from "../lib/view";
import { Menu, type MenuItem } from "./Menu";

export function routeMenuItems(s: AppSession): MenuItem[] {
  const ids = limits.value?.routableChannelIds ?? [];
  return [
    ...ids.map<MenuItem>((id) => ({
      label: channelName(id),
      checked: s.route === "channel" && s.channel === id,
      onSelect: () => routeApp(s.pid, id),
    })),
    { kind: "separator" },
    {
      label: "Windows default",
      hint: s.route === "otherDevice" && s.pinnedDevice ? `now: ${s.pinnedDevice}` : undefined,
      checked: s.route === "default",
      onSelect: () => resetApp(s.pid),
    },
  ];
}

export const inkOf = (id: ChannelId | string | null | undefined) => (id ? `var(--ink-${id})` : "var(--text-3)");

/**
 * One app. Drag it onto a channel strip to route it (or onto the tray to reset it); the dots menu does the same
 * from the keyboard. A filled play mark means Windows reports it playing right now.
 */
export function AppChip({ s }: { s: AppSession }) {
  const routable = (caps.value?.appRouting ?? false) && interactive.value;
  const where =
    s.route === "channel" ? channelName(s.channel) : s.route === "otherDevice" ? `pinned to ${s.pinnedDevice ?? "another device"}` : "Windows default";
  return (
    <div
      class="chip"
      data-route={s.route}
      data-active={s.active ? "" : undefined}
      style={{ "--chip-ink": s.route === "channel" ? inkOf(s.channel) : "var(--line-strong)" }}
      draggable={routable}
      onDragStart={(e) => {
        draggingPid.value = s.pid;
        e.dataTransfer?.setData("text/plain", String(s.pid));
        if (e.dataTransfer) e.dataTransfer.effectAllowed = "move";
      }}
      onDragEnd={() => (draggingPid.value = null)}
      title={`${s.displayName} (${s.processName}, pid ${s.pid}): ${where}`}
    >
      {s.active && <IconPlayerPlayFilled class="chip-active" size={10} aria-label="playing" />}
      <span class="chip-name">{s.displayName}</span>
      {routable && (
        <Menu
          class="chip-menu"
          label={`Route ${s.displayName}`}
          trigger={<IconDots size={14} stroke={2} aria-hidden="true" />}
          items={routeMenuItems(s)}
        />
      )}
    </div>
  );
}

/** Drop-target props for a routing destination (a channel strip, or null for the tray = reset). */
export function dropTarget(target: ChannelId | null) {
  return {
    onDragOver: (e: DragEvent) => {
      if (draggingPid.value === null) return;
      e.preventDefault();
      if (e.dataTransfer) e.dataTransfer.dropEffect = "move";
      (e.currentTarget as HTMLElement).dataset.over = "";
    },
    onDragLeave: (e: DragEvent) => {
      const el = e.currentTarget as HTMLElement;
      if (!el.contains(e.relatedTarget as Node | null)) delete el.dataset.over;
    },
    onDrop: (e: DragEvent) => {
      e.preventDefault();
      delete (e.currentTarget as HTMLElement).dataset.over;
      const pid = draggingPid.value ?? Number(e.dataTransfer?.getData("text/plain"));
      draggingPid.value = null;
      if (!pid) return;
      if (target) routeApp(pid, target);
      else resetApp(pid);
    },
  };
}

export const routableIds = () => new Set(limits.value?.routableChannelIds ?? channels.value.filter((c) => c.routable).map((c) => c.id));
