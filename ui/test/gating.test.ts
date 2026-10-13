import { describe, expect, it } from "vitest";
import { canRouteApps, routeBlockedReason, showRoutingView, visibleTabs } from "../src/lib/gating";

const all = { channels: true, eq: true, micEq: true, micProcessing: true, appRouting: true };

describe("capability gating", () => {
  it("shows every work-panel tab when the server offers everything", () => {
    expect(visibleTabs(all)).toEqual(["eq", "mic", "apps", "system"]);
  });
  it("hides tabs whose capability is off, and always keeps System", () => {
    expect(visibleTabs({ ...all, eq: false, micEq: false })).toEqual(["mic", "apps", "system"]);
    expect(visibleTabs({ ...all, eq: false, micEq: true })[0]).toBe("eq");
    expect(visibleTabs({ ...all, appRouting: false })).not.toContain("apps");
    expect(visibleTabs(null)).toEqual(["system"]);
  });
  it("lets apps be routed only with appRouting and a live connection", () => {
    expect(canRouteApps(all, true)).toBe(true);
    expect(canRouteApps(all, false)).toBe(false);
    expect(canRouteApps({ ...all, appRouting: false }, true)).toBe(false);
    expect(canRouteApps(undefined, true)).toBe(false);
  });
  it("says why routing is blocked", () => {
    expect(routeBlockedReason(all, true)).toBeNull();
    expect(routeBlockedReason(all, false)).toMatch(/paused/);
    expect(routeBlockedReason({ ...all, appRouting: false }, true)).toMatch(/does not route/);
  });
  it("offers the routing view only with channels", () => {
    expect(showRoutingView(all)).toBe(true);
    expect(showRoutingView({ ...all, channels: false })).toBe(false);
    expect(showRoutingView(null)).toBe(false);
  });
});
