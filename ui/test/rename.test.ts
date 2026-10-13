import { describe, expect, it } from "vitest";
import { renameStatus, windowsNameEntries } from "../src/lib/rename";

const notRunning =
  "The rename helper service is not running. Install it in two steps: run scripts\\publish-helper.ps1 in a normal PowerShell, then scripts\\install-helper.ps1 -ManifestSha256 <hash> as administrator.";
const refused =
  "The helper refused this account (forbidden): client not allowed. Reinstall it from this Windows account, or see Event Viewer > Application, source \"audiomixer helper\".";
const line = { line: 2, appliedName: null, upToDate: false };

describe("rename in Windows gating", () => {
  it("is allowed only with capabilities.deviceRename", () => {
    const on = renameStatus({ capability: true, versionError: null, names: { helperAvailable: true, helperVersion: "1.0.0" } });
    expect(on).toEqual({ can: true, reason: null, helperMissing: false });
    expect(renameStatus({ capability: false, versionError: notRunning, names: null }).can).toBe(false);
    expect(renameStatus({ capability: undefined, versionError: undefined, names: null }).can).toBe(false);
  });

  it("follows the live helper status when it goes away before /version is re-read", () => {
    const s = renameStatus({ capability: true, versionError: null, names: { helperAvailable: false, helperError: notRunning } });
    expect(s.can).toBe(false);
    expect(s.reason).toBe(notRunning);
  });

  it("says the helper is missing, with the server's reason, when it never answered", () => {
    const s = renameStatus({ capability: false, versionError: notRunning, names: { helperAvailable: false, helperVersion: null, helperError: notRunning } });
    expect(s).toEqual({ can: false, reason: notRunning, helperMissing: true });
  });

  it("does not call a helper that refused this account missing", () => {
    const s = renameStatus({ capability: false, versionError: refused, names: { helperAvailable: false, helperVersion: "1.0.0", helperError: refused } });
    expect(s.helperMissing).toBe(false);
    expect(s.reason).toBe(refused);
    // Same from /version alone (before the first state snapshot).
    expect(renameStatus({ capability: false, versionError: refused, names: null }).helperMissing).toBe(false);
  });

  it("offers Rename in Windows and Restore only with the capability", () => {
    const can = renameStatus({ capability: true, versionError: null, names: { helperAvailable: true, helperVersion: "1.0.0" } });
    const on = windowsNameEntries(can, { line: 2, appliedName: "Chat", upToDate: true }, "Voice");
    expect(on.map((e) => (e.kind === "action" ? e.action : e.kind))).toEqual(["rename", "restore"]);
    expect(on.every((e) => e.kind === "action" && !e.disabled)).toBe(true);

    const off = windowsNameEntries(renameStatus({ capability: false, versionError: notRunning, names: null }), line, "Chat");
    expect(off.some((e) => e.kind === "action" && (e.action === "rename" || e.action === "restore"))).toBe(false);
    expect(off[0]).toMatchObject({ kind: "note" });
    expect(off[1]).toMatchObject({ kind: "action", action: "open-system", label: "How to install the helper" });
  });

  it("shows the reason in the menu when the helper is installed but unusable", () => {
    const off = windowsNameEntries(renameStatus({ capability: false, versionError: refused, names: null }), line, "Chat");
    expect(off[0]).toEqual({ kind: "note", text: `Can't rename in Windows right now. ${refused}` });
    expect(off[1]).toMatchObject({ action: "open-system", label: "Helper status" });
  });

  it("disables Rename when Windows already shows the name, and Restore when nothing was renamed", () => {
    const can = renameStatus({ capability: true, versionError: null, names: { helperAvailable: true } });
    const done = windowsNameEntries(can, { line: 2, appliedName: "Chat", upToDate: true }, "Chat");
    expect(done[0]).toMatchObject({ action: "rename", disabled: true, hint: "done" });
    const fresh = windowsNameEntries(can, line, "Chat");
    expect(fresh[1]).toMatchObject({ action: "restore", disabled: true });
  });
});
