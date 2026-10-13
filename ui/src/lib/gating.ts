// Capability gating, as pure functions so it can be tested: which parts of the UI exist for a given /version answer and
// connection state. The UI hides features the server does not offer and disables controls while the socket is down.
import type { components } from "@client";
import type { PanelTab } from "./view";

type Caps = (Partial<components["schemas"]["Capabilities"]> & { effectChains?: boolean }) | null | undefined;

/** Work-panel tabs, in order. System is always there (it explains what is missing). */
export function visibleTabs(caps: Caps): PanelTab[] {
  const tabs: PanelTab[] = [];
  if (caps?.eq || caps?.micEq) tabs.push("eq");
  // Editable chains replace the fixed mic chain view with one Effects tab for every channel.
  if (caps?.effectChains) tabs.push("fx");
  else if (caps?.micProcessing) tabs.push("mic");
  if (caps?.appRouting) tabs.push("apps");
  tabs.push("system");
  return tabs;
}

/** Whether apps can be routed right now (drag a cable, pick from the menu). */
export const canRouteApps = (caps: Caps, live: boolean): boolean => !!caps?.appRouting && live;

/** Why app routing is unavailable, or null when it is available. */
export function routeBlockedReason(caps: Caps, live: boolean): string | null {
  if (!caps?.appRouting) return "This mixer does not route apps.";
  if (!live) return "Not connected to the mixer: routing is paused.";
  return null;
}

/** The routing view exists only when the server routes apps or at least shows channels. */
export const showRoutingView = (caps: Caps): boolean => !!caps?.channels;
