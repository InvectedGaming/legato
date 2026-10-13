import { IconAdjustmentsHorizontal, IconAlertTriangle, IconPlugConnectedX, IconReload, IconRoute, IconTestPipe, IconX } from "@tabler/icons-preact";
import type { ComponentChildren } from "preact";
import { AppChip, dropTarget } from "./components/Apps";
import { AppsPanel } from "./components/AppsPanel";
import { ChatMix } from "./components/ChatMix";
import { EffectsPanel } from "./components/EffectsPanel";
import { EqPanel } from "./components/EqPanel";
import { Logo } from "./components/Logo";
import { MicPanel } from "./components/MicPanel";
import { PatchBay } from "./components/PatchBay";
import { ChannelStrip, MasterStrip } from "./components/Strip";
import { SystemPanel } from "./components/SystemPanel";
import { dismiss, notices } from "./lib/notices";
import { appAlive, caps, channels, deviceNames, engine, info, link, master, mixer, routingSimulated, sessions } from "./lib/store";
import { showRoutingView, visibleTabs } from "./lib/gating";
import { draggingPid, openPanel, panelTab, view, type PanelTab } from "./lib/view";

function StatusChips() {
  const e = engine.value;
  const l = link.value;
  const streams = e?.streams ?? [];
  const underruns = streams.reduce((n, s) => n + s.underruns, 0);
  const drift = streams.reduce((m, s) => Math.max(m, Math.abs(s.driftPpm ?? 0)), 0);
  const label = !e ? "Engine" : e.status === "ok" ? "Engine healthy" : e.status === "degraded" ? "Engine degraded" : "Engine down";
  return (
    <div class="status">
      {e && l === "live" && (
        <button
          type="button"
          class={`status-chip is-${e.status}`}
          onClick={() => openPanel("system")}
          title={`${label}. Largest drift correction ${drift} ppm, ${underruns} underruns. Open details.`}
        >
          <span class="status-light" aria-hidden="true" />
          {label}
          {e.status === "ok" && <span class="status-sub num">{drift} ppm</span>}
        </button>
      )}
      {routingSimulated.value && (
        <button
          type="button"
          class="status-chip is-simulated"
          onClick={() => openPanel("apps")}
          title="Started with --no-audio or --fake-routing: routes stay in this mixer and Windows keeps every app on its current device. Open Apps."
        >
          <IconTestPipe size={14} stroke={2} aria-hidden="true" />
          Routing simulated
        </button>
      )}
      <span class={`status-chip is-link-${l}`} role="status">
        <span class="status-light" aria-hidden="true" />
        {l === "live" ? "Connected" : l === "reconnecting" ? "Reconnecting" : l === "starting" ? "Connecting" : l === "unauthorized" ? "No access" : "Offline"}
      </span>
    </div>
  );
}

function Banner({ tone, icon, children, action }: { tone: "warn" | "bad"; icon: ComponentChildren; children: ComponentChildren; action?: ComponentChildren }) {
  return (
    <div class={`banner banner-${tone}`} role="alert">
      {icon}
      <div class="banner-text">{children}</div>
      {action}
    </div>
  );
}

function Banners() {
  const l = link.value;
  const e = engine.value;
  if (l === "reconnecting") {
    return (
      <Banner tone="warn" icon={<IconPlugConnectedX size={18} stroke={1.75} aria-hidden="true" />}>
        <b>Lost the connection to the mixer.</b>{" "}
        {appAlive.value === false ? "The app is not answering; it may have stopped." : "Reconnecting."} Controls are paused and show the last known state.
      </Banner>
    );
  }
  if (l !== "live" || !e || e.status === "ok") return null;
  return (
    <Banner
      tone={e.status === "down" ? "bad" : "warn"}
      icon={<IconAlertTriangle size={18} stroke={1.75} aria-hidden="true" />}
      action={
        <button type="button" class="btn btn-quiet btn-sm" onClick={() => openPanel("system")}>
          Details
        </button>
      }
    >
      <b>{e.status === "down" ? "No audio is playing out: the engine is down." : "The engine is running with problems."}</b>{" "}
      {e.problems[0] ?? ""}
      {e.problems.length > 1 ? ` (+${e.problems.length - 1} more)` : ""}
    </Banner>
  );
}

function FullState({ title, children, action }: { title: string; children: ComponentChildren; action?: ComponentChildren }) {
  return (
    <div class="fullstate" role="alert">
      <h1 class="fullstate-title">{title}</h1>
      <div class="fullstate-body">{children}</div>
      {action}
    </div>
  );
}

function Tray() {
  if (!caps.value?.appRouting) return null;
  const free = sessions.value.filter((s) => s.route !== "channel");
  const dragging = draggingPid.value !== null;
  return (
    <section class="tray" aria-label="Apps not routed to a channel" data-dragging={dragging ? "" : undefined} {...dropTarget(null)}>
      <h2 class="tray-title">Not routed</h2>
      <div class="tray-chips">
        {free.length === 0 ? (
          <span class="tray-empty">
            {dragging
              ? "Drop here to send the app back to the Windows default"
              : sessions.value.length === 0
                ? "No apps are playing audio right now."
                : "Every app with audio is on a channel."}
          </span>
        ) : (
          free.map((s) => <AppChip key={s.pid} s={s} />)
        )}
      </div>
      <button type="button" class="btn btn-quiet btn-sm tray-all" onClick={() => openPanel("apps")}>
        All apps
      </button>
    </section>
  );
}

function SkeletonMixer() {
  return (
    <div class="mixer is-skeleton" aria-hidden="true">
      {[0, 1, 2, 3, 4, 5].map((i) => (
        <div key={i} class="strip strip-skeleton" />
      ))}
    </div>
  );
}

function Mixer() {
  const m = master.value;
  const list = channels.value;
  const playback = list.filter((c) => c.kind === "playback");
  const mics = list.filter((c) => c.kind === "microphone");
  if (!m || list.length === 0) return <SkeletonMixer />;
  return (
    <div class="mixer" style={{ "--playback": playback.length }}>
      <MasterStrip mon={m.monitoring} str={m.streaming} />
      <div class="mixer-playback">
        <div class="mixer-row">
          {playback.map((c) => (
            <ChannelStrip key={c.id} c={c} />
          ))}
        </div>
        <ChatMix />
      </div>
      {mics.map((c) => (
        <ChannelStrip key={c.id} c={c} />
      ))}
    </div>
  );
}

const TAB_LABEL: Record<PanelTab, string> = { eq: "EQ", mic: "Mic chain", fx: "Effects", apps: "Apps", system: "System" };

function WorkPanel() {
  const tabs = visibleTabs(caps.value).map((id) => ({ id, label: TAB_LABEL[id] }));
  const active = tabs.find((t) => t.id === panelTab.value)?.id ?? tabs[0]?.id ?? "system";
  const sysAttention = (engine.value && engine.value.status !== "ok") || deviceNames.value?.lines.some((l) => l.appliedName && !l.upToDate);
  const onKey = (e: KeyboardEvent) => {
    const i = tabs.findIndex((t) => t.id === active);
    const go = (n: number) => {
      e.preventDefault();
      const t = tabs[(n + tabs.length) % tabs.length]!;
      panelTab.value = t.id;
      document.getElementById(`tab-${t.id}`)?.focus();
    };
    if (e.key === "ArrowRight") go(i + 1);
    else if (e.key === "ArrowLeft") go(i - 1);
    else if (e.key === "Home") go(0);
    else if (e.key === "End") go(tabs.length - 1);
  };
  return (
    <section id="work-panel" class="work" aria-label="Details">
      <div class="tabs" role="tablist" aria-label="Details" onKeyDown={onKey}>
        {tabs.map((t) => (
          <button
            key={t.id}
            id={`tab-${t.id}`}
            type="button"
            role="tab"
            class="tab"
            aria-selected={t.id === active}
            aria-controls="work-tabpanel"
            tabIndex={t.id === active ? 0 : -1}
            onClick={() => (panelTab.value = t.id)}
          >
            {t.label}
            {t.id === "apps" && <span class="tab-count num">{sessions.value.length}</span>}
            {t.id === "system" && sysAttention && <span class="tab-alert" aria-label="needs attention" />}
          </button>
        ))}
      </div>
      <div id="work-tabpanel" class="work-body" role="tabpanel" aria-labelledby={`tab-${active}`}>
        {active === "eq" && <EqPanel />}
        {active === "mic" && <MicPanel />}
        {active === "fx" && <EffectsPanel />}
        {active === "apps" && <AppsPanel />}
        {active === "system" && <SystemPanel />}
      </div>
    </section>
  );
}

function Notices() {
  return (
    <div class="notices" aria-live="polite">
      {notices.value.map((n) => (
        <div key={n.id} class={`notice notice-${n.tone}`} role={n.tone === "error" ? "alert" : "status"}>
          <div class="notice-text">
            <b>{n.title}</b>
            {n.body && <span>{n.body}</span>}
          </div>
          {n.action && (
            <button
              type="button"
              class="btn btn-sm notice-action"
              onClick={() => {
                dismiss(n.id);
                n.action!.run();
              }}
            >
              {n.action.label}
            </button>
          )}
          <button type="button" class="icon-btn" aria-label="Dismiss" onClick={() => dismiss(n.id)}>
            <IconX size={16} stroke={2} aria-hidden="true" />
          </button>
        </div>
      ))}
    </div>
  );
}

/** Mixer (strips and work panel) or Routing (the patch bay). Navigation between two views of the same mixer. */
function ViewSwitch() {
  const v = view.value;
  const item = (id: "mixer" | "routing", label: string, icon: ComponentChildren) => (
    <button type="button" class="view-btn" aria-current={v === id ? "page" : undefined} onClick={() => (view.value = id)}>
      {icon}
      {label}
    </button>
  );
  return (
    <nav class="views" aria-label="View">
      {item("mixer", "Mixer", <IconAdjustmentsHorizontal size={16} stroke={1.5} aria-hidden="true" />)}
      {item("routing", "Routing", <IconRoute size={16} stroke={1.5} aria-hidden="true" />)}
    </nav>
  );
}

export function App() {
  const l = link.value;
  const hasState = !!mixer.value && !!info.value;
  const routing = view.value === "routing" && showRoutingView(caps.value);
  let body: ComponentChildren;
  if (l === "unauthorized") {
    body = (
      <FullState
        title="This page cannot talk to the mixer"
        action={
          <button type="button" class="btn btn-primary" onClick={() => location.reload()}>
            <IconReload size={16} stroke={1.75} aria-hidden="true" />
            Reload
          </button>
        }
      >
        <p>It has no valid access token. The mixer gives one to the page it serves, and a new one each time it starts.</p>
        <p>Reload this tab if the mixer restarted, or open the address the mixer printed when it started (http://127.0.0.1:47800/ by default).</p>
      </FullState>
    );
  } else if (!hasState && l === "unreachable") {
    body = (
      <FullState title="Can't reach the mixer">
        <p>Nothing answers at {location.host}. Start it with <code>dotnet run --project src/AudioMixer.App</code>; this page keeps trying and connects on its own.</p>
      </FullState>
    );
  } else if (hasState && routing) {
    body = (
      <div class="layout layout-routing" data-paused={l === "live" ? undefined : ""}>
        <PatchBay />
      </div>
    );
  } else {
    body = (
      <div class="layout" data-paused={l === "live" ? undefined : ""}>
        <h1 class="sr-only">Mixer</h1>
        <div class="layout-mixer">
          <Tray />
          {hasState ? <Mixer /> : <SkeletonMixer />}
        </div>
        {hasState && <WorkPanel />}
      </div>
    );
  }
  return (
    <>
      <header class="top">
        <span class="brand">
          <Logo />
          <span class="sr-only">Legato</span>
        </span>
        {hasState && l !== "unauthorized" && showRoutingView(caps.value) && <ViewSwitch />}
        <StatusChips />
      </header>
      <Banners />
      <main>{body}</main>
      <Notices />
    </>
  );
}
