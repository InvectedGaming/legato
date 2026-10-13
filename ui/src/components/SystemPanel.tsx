import { useRef, useState } from "preact/hooks";
import type { GlitchEvent } from "@client";
import { IconAlertTriangle, IconCircleCheck, IconDownload, IconRefresh, IconUpload } from "@tabler/icons-preact";
import * as cmd from "../lib/commands";
import { notify } from "../lib/notices";
import { caps, channelName, deviceNames, engine, info, interactive, renameState, settingsPath } from "../lib/store";
import { inkOf } from "./Apps";
import { Switch } from "./Controls";
import { Dialog } from "./Dialog";

/** Settings backup: the document is opaque (not part of the contract); it is saved and PUT back unchanged. */
function Backup() {
  const file = useRef<HTMLInputElement>(null);
  const [pending, setPending] = useState<{ name: string; doc: Record<string, never> } | null>(null);
  const live = interactive.value;
  if (!caps.value?.settingsBackup) return null;
  const exportNow = async () => {
    const r = await cmd.getSettings();
    if (!r) return;
    const blob = new Blob([JSON.stringify(r.document, null, 2)], { type: "application/json" });
    const a = document.createElement("a");
    a.href = URL.createObjectURL(blob);
    a.download = `legato-settings-${new Date().toISOString().slice(0, 10)}.json`;
    a.click();
    setTimeout(() => URL.revokeObjectURL(a.href), 1000);
  };
  return (
    <section class="sys-block" aria-labelledby="sys-backup">
      <div class="sys-head">
        <h3 id="sys-backup">Settings backup</h3>
        <button type="button" class="btn btn-sm" disabled={!live} onClick={exportNow}>
          <IconDownload size={14} stroke={1.75} aria-hidden="true" />
          Export
        </button>
        <button type="button" class="btn btn-quiet btn-sm" disabled={!live} onClick={() => file.current?.click()}>
          <IconUpload size={14} stroke={1.75} aria-hidden="true" />
          Restore from file
        </button>
        <input
          ref={file}
          type="file"
          accept="application/json,.json"
          hidden
          onChange={async (e) => {
            const f = (e.currentTarget as HTMLInputElement).files?.[0];
            (e.currentTarget as HTMLInputElement).value = "";
            if (!f) return;
            try {
              const doc = JSON.parse(await f.text());
              if (!doc || typeof doc !== "object" || Array.isArray(doc)) throw new Error();
              setPending({ name: f.name, doc });
            } catch {
              notify({ tone: "error", title: "Restore settings failed", body: `${f.name} is not a settings file.` });
            }
          }}
        />
      </div>
      <p class="field-hint">Faders, names, ChatMix, EQ and the mic chain, in one file. EQ presets are kept separately and are not included.</p>
      <Dialog
        open={!!pending}
        onClose={() => setPending(null)}
        title="Restore settings?"
        actions={
          <>
            <button type="button" class="btn btn-quiet" onClick={() => setPending(null)}>Cancel</button>
            <button
              type="button"
              class="btn btn-danger"
              onClick={async () => {
                if (pending && (await cmd.restoreSettings(pending.doc))) {
                  notify({ tone: "success", title: "Settings restored" });
                  setPending(null);
                }
              }}
            >
              Restore
            </button>
          </>
        }
      >
        <p>
          Replace the current mixer settings with <b>{pending?.name}</b>? Values the file lacks get defaults.
        </p>
      </Dialog>
    </section>
  );
}

function DeviceNames() {
  const d = deviceNames.value;
  const live = interactive.value;
  if (!d) return null;
  const status = renameState.value;
  const can = status.can && live;
  return (
    <section class="sys-block" aria-labelledby="sys-names">
      <div class="sys-head">
        <h3 id="sys-names">Windows device names</h3>
        <span class={`badge ${status.can ? "badge-ok" : status.helperMissing ? "" : "badge-warn"}`}>
          {status.can ? `Helper ${d.helperVersion ?? ""}`.trim() : status.helperMissing ? "Helper not installed" : "Renaming unavailable"}
        </span>
        <button type="button" class="btn btn-quiet btn-sm" disabled={!live} onClick={() => cmd.checkHelper()}>
          <IconRefresh size={14} stroke={1.75} aria-hidden="true" />
          Check again
        </button>
      </div>
      {status.can ? (
        <div class="sys-row">
          <Switch label="Re-apply names when the mixer starts" checked={d.reapplyOnStart} disabled={!live} onChange={(v) => cmd.setReapply(v)} />
        </div>
      ) : status.helperMissing ? (
        <div class="callout" role="status">
          <p>
            Windows, Discord and OBS show the cables as <b>Line 1</b> to <b>Line 6</b>. The optional helper service renames them to your
            channel names. It runs as SYSTEM, so install it only if you want this. From the repo folder:
          </p>
          <ol class="steps">
            <li>Normal PowerShell: <code>powershell -ExecutionPolicy Bypass -File scripts\publish-helper.ps1</code></li>
            <li>PowerShell as administrator: <code>scripts\install-helper.ps1 -ManifestSha256 &lt;hash from step 1&gt;</code></li>
          </ol>
          <p class="field-hint">Why renaming is off: {status.reason}</p>
        </div>
      ) : (
        <div class="callout" role="status">
          <p>
            <b>Can't rename in Windows right now.</b> The helper is installed but this mixer can't use it, so Rename and Restore are off.
          </p>
          <p class="field-hint">Why: {status.reason}</p>
        </div>
      )}
      <div class="table-wrap" tabIndex={0}>
        <table class="table">
          <thead>
            <tr>
              <th scope="col">Line</th>
              <th scope="col">Carries</th>
              <th scope="col">Windows shows</th>
              <th scope="col"><span class="sr-only">Actions</span></th>
            </tr>
          </thead>
          <tbody>
            {d.lines.map((l) => {
              const name = channelName(l.target);
              const same = l.playbackName === l.recordingName;
              return (
                <tr key={l.line}>
                  <td class="num">{l.line}</td>
                  <td><span class="tag" style={{ "--ink": inkOf(l.target === "streaming" ? "master" : l.target) }}>{name}</span></td>
                  <td>
                    {same ? l.playbackName ?? "missing" : `${l.playbackName ?? "missing"} / ${l.recordingName ?? "missing"}`}
                    {l.appliedName && !l.upToDate && (
                      <span class="warn-inline">
                        <IconAlertTriangle size={14} stroke={2} aria-hidden="true" /> not {l.appliedName} any more
                      </span>
                    )}
                  </td>
                  <td class="cell-actions">
                    <button type="button" class="btn btn-sm" disabled={!can} onClick={() => cmd.renameDevice(l.target, {})} title={`Rename to ${name}`}>
                      Rename
                    </button>
                    <button type="button" class="btn btn-quiet btn-sm" disabled={!can || !l.appliedName} onClick={() => cmd.renameDevice(l.target, { restore: true })}>
                      Restore
                    </button>
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
    </section>
  );
}

function Engine() {
  const e = engine.value;
  if (!e) return null;
  return (
    <section class="sys-block" aria-labelledby="sys-engine">
      <div class="sys-head">
        <h3 id="sys-engine">Engine</h3>
        <span class={`badge badge-${e.status}`}>{e.status === "ok" ? "Healthy" : e.status === "degraded" ? "Degraded" : "Down"}</span>
        <span class="field-hint">Driver: {e.backend}</span>
      </div>
      {e.problems.length > 0 && (
        <ul class="problems">
          {e.problems.map((p, i) => (
            <li key={i}><IconAlertTriangle size={14} stroke={2} aria-hidden="true" /> {p}</li>
          ))}
        </ul>
      )}
      <div class="table-wrap" tabIndex={0}>
        <table class="table table-dense num">
          <thead>
            <tr>
              <th scope="col">Stream</th>
              <th scope="col">Device</th>
              <th scope="col">State</th>
              <th scope="col" class="r">Rate</th>
              <th scope="col" class="r">Underruns</th>
              <th scope="col" class="r">Dropped</th>
              <th scope="col" class="r">Drift</th>
              <th scope="col" class="r" title="Current buffer target: grows after an underrun, shrinks after minutes without one">Buffer</th>
              <th scope="col" class="r" title="Glitches Windows reported at the device: lost capture data, or an empty output buffer">Device glitches</th>
            </tr>
          </thead>
          <tbody>
            {e.streams.map((s) => (
              <tr key={s.id} data-state={s.state}>
                <td>{s.id}</td>
                <td class="cell-device" title={s.error ?? s.deviceName ?? ""}>
                  {s.deviceName ?? s.deviceId ?? "none"}
                  {s.error && <span class="cell-error">{s.error}</span>}
                </td>
                <td><span class={`state state-${s.state}`}>{s.state}</span></td>
                <td class="r">{s.sampleRate ? `${(s.sampleRate / 1000).toFixed(1)} kHz` : ""}</td>
                <td class="r">{s.underruns}</td>
                <td class="r">{s.droppedFrames}</td>
                <td class="r">{s.driftPpm === null ? "" : `${s.driftPpm} ppm`}</td>
                <td class="r">{s.targetMs == null ? "" : `${s.targetMs} ms`}</td>
                <td class="r">{s.deviceGlitches ?? ""}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {e.recentGlitches && e.recentGlitches.length > 0 && (
        <details class="glitches">
          <summary>Recent glitches ({e.recentGlitches.length})</summary>
          <ul class="glitch-list num">
            {[...e.recentGlitches].reverse().map((g, i) => (
              <li key={i}>
                <time dateTime={g.at}>{new Date(g.at).toLocaleTimeString()}</time> {g.stream}
                {g.channel ? ` (${g.channel})` : ""}: {glitchLabel(g.kind)}
                {g.count > 1 ? ` x${g.count}` : ""}
              </li>
            ))}
          </ul>
        </details>
      )}
    </section>
  );
}

function glitchLabel(kind: GlitchEvent["kind"]): string {
  switch (kind) {
    case "underrun":
      return "ran dry (gap concealed)";
    case "drop":
      return "overfilled (skipped ahead)";
    case "captureDiscontinuity":
      return "audio lost before the mixer (Windows / driver)";
    case "deviceStarved":
      return "output device buffer ran empty";
  }
}

export function SystemPanel() {
  const i = info.value;
  return (
    <div class="system">
      <DeviceNames />
      <Engine />
      <Backup />
      <section class="sys-block sys-about" aria-label="About">
        <IconCircleCheck size={16} stroke={1.75} aria-hidden="true" />
        <span>
          Legato {i?.app}, API {i?.api}
          {settingsPath.value && (
            <>
              . Settings: <code class="path">{settingsPath.value}</code>
            </>
          )}
        </span>
      </section>
    </div>
  );
}
