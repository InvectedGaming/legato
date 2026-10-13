// Whether the cable lines can be renamed in Windows right now, and if not, why. Pure, so the gating is unit-tested.
//
// Gate: capabilities.deviceRename from GET /version. The live helper status (deviceNames.helperAvailable, pushed on the
// event stream) can only take it away between /version reads; store.ts re-reads /version when the two disagree, so a
// helper that starts answering turns the controls on within one round trip.
// Reason: deviceNames.helperError (live) or /version deviceRenameError (same text), both server-written.

export interface RenameInputs {
  /** capabilities.deviceRename (null until /version is read). */
  capability: boolean | null | undefined;
  /** GET /version deviceRenameError. */
  versionError: string | null | undefined;
  /** state.deviceNames, live. */
  names: { helperAvailable: boolean; helperVersion?: string | null; helperError?: string | null } | null | undefined;
}

export interface RenameStatus {
  /** Rename and restore are allowed. */
  can: boolean;
  /** Why not, in the server's words; null when allowed. */
  reason: string | null;
  /** The helper service looks absent (not installed or not running): show the two-step install hint. */
  helperMissing: boolean;
}

const FALLBACK = "The rename helper has not been checked yet.";

export function renameStatus({ capability, versionError, names }: RenameInputs): RenameStatus {
  const can = capability === true && (names?.helperAvailable ?? true);
  if (can) return { can, reason: null, helperMissing: false };
  const reason = (names && !names.helperAvailable && names.helperError) || versionError || FALLBACK;
  // A helper that answered has a version; one that refused this account or failed the trust check is installed.
  const answered = !!names?.helperVersion;
  const installedButBlocked = /refused|forbidden|trust/i.test(reason);
  return { can, reason, helperMissing: !answered && !installedButBlocked };
}

/** One entry of a strip's "Windows name" menu section, before it is bound to commands. */
export type WindowsNameEntry =
  | { kind: "note"; text: string }
  | { kind: "action"; action: "rename" | "restore" | "open-system"; label: string; hint?: string; disabled?: boolean };

/**
 * The Windows-name part of a strip's menu. With the capability: "Rename in Windows" and "Restore Windows name".
 * Without it: why not, and a way to the System tab (the install steps when the helper is missing).
 */
export function windowsNameEntries(
  status: RenameStatus,
  line: { line: number; appliedName?: string | null; upToDate: boolean },
  displayName: string,
): WindowsNameEntry[] {
  if (!status.can) {
    return [
      {
        kind: "note",
        text: status.helperMissing
          ? `Windows shows this cable as \u201cLine ${line.line}\u201d. Renaming it in Windows needs the optional helper service.`
          : `Can't rename in Windows right now. ${status.reason ?? ""}`.trim(),
      },
      { kind: "action", action: "open-system", label: status.helperMissing ? "How to install the helper" : "Helper status" },
    ];
  }
  const done = line.appliedName === displayName && line.upToDate;
  return [
    { kind: "action", action: "rename", label: "Rename in Windows", hint: done ? "done" : `as ${displayName}`, disabled: done },
    { kind: "action", action: "restore", label: "Restore Windows name", hint: `Line ${line.line}`, disabled: !line.appliedName },
  ];
}
