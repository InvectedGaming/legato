import { useState } from "preact/hooks";
import type { ChannelId } from "@client";
import { IconArrowBackUp, IconRefresh, IconRoute, IconSearch } from "@tabler/icons-preact";
import * as cmd from "../lib/commands";
import { caps, channelName, interactive, limits, refreshSessions, routingSimulated, sessions } from "../lib/store";
import { view } from "../lib/view";
import { inkOf } from "./Apps";
import { Dialog } from "./Dialog";

/** Every app with an audio session, with an accessible route picker per row and the global reset. */
export function AppsPanel() {
  const [filter, setFilter] = useState("");
  const [confirm, setConfirm] = useState(false);
  const live = interactive.value;
  const can = (caps.value?.appRouting ?? false) && live;
  const ids = limits.value?.routableChannelIds ?? [];
  const all = sessions.value;
  const f = filter.trim().toLowerCase();
  const list = f ? all.filter((s) => `${s.displayName} ${s.processName} ${s.pid}`.toLowerCase().includes(f)) : all;
  const sorted = [...list].sort((a, b) => Number(b.active) - Number(a.active) || a.displayName.localeCompare(b.displayName));

  return (
    <div class="apps">
      <div class="apps-bar">
        <label class="search">
          <IconSearch size={16} stroke={1.75} aria-hidden="true" />
          <span class="sr-only">Filter apps</span>
          <input class="input" type="search" placeholder="Filter apps" value={filter} onInput={(e) => setFilter((e.currentTarget as HTMLInputElement).value)} />
        </label>
        <span class="apps-count num">{all.length} {all.length === 1 ? "app" : "apps"}</span>
        <button type="button" class="btn btn-quiet" disabled={!live} onClick={() => refreshSessions()}>
          <IconRefresh size={16} stroke={1.75} aria-hidden="true" />
          Refresh
        </button>
        <button type="button" class="btn btn-quiet" onClick={() => (view.value = "routing")}>
          <IconRoute size={16} stroke={1.5} aria-hidden="true" />
          Cables
        </button>
        <button type="button" class="btn btn-danger-quiet" disabled={!can || all.length === 0} onClick={() => setConfirm(true)}>
          Reset all apps
        </button>
      </div>
      {routingSimulated.value ? (
        <p class="field-hint apps-note">
          <b>Routing is simulated.</b> This mixer was started with --no-audio or --fake-routing: routes stay in this mixer until it stops, and Windows
          keeps every app on its current device.
        </p>
      ) : (
        <p class="field-hint apps-note">
          Routing sets the app's output device in Windows, which keeps it after the mixer closes. Some apps switch only after they restart playback.
        </p>
      )}

      {all.length === 0 ? (
        <div class="empty">
          <p><b>No apps are playing audio.</b></p>
          <p>Start a game, a browser tab or a music player; it shows up here within a couple of seconds.</p>
        </div>
      ) : sorted.length === 0 ? (
        <p class="empty">No app matches "{filter}".</p>
      ) : (
        <div class="table-wrap" tabIndex={0}>
          <table class="table">
            <thead>
              <tr>
                <th scope="col">App</th>
                <th scope="col">Playing on</th>
                <th scope="col">Route</th>
                <th scope="col"><span class="sr-only">Reset</span></th>
              </tr>
            </thead>
            <tbody>
              {sorted.map((s) => (
                <tr key={s.pid} data-active={s.active ? "" : undefined}>
                  <td class="cell-app">
                    <span class="cell-app-name" title={s.displayName}>{s.displayName}</span>
                    <span class="cell-app-sub num" title={`${s.processName}.exe, pid ${s.pid}`}>
                      {s.processName !== s.displayName ? `${s.processName}, ` : ""}pid {s.pid}
                      {s.active ? ", playing" : ""}
                    </span>
                  </td>
                  <td class="cell-on">
                    {s.playingOn.length === 0 ? (
                      <span class="muted">Nothing yet</span>
                    ) : (
                      s.playingOn.map((p, i) => (
                        <span key={i} class="tag" style={{ "--ink": inkOf(p.channel) }} title={p.name}>{p.name}</span>
                      ))
                    )}
                  </td>
                  <td class="cell-route">
                    <select
                      class="select select-compact"
                      aria-label={`Route ${s.displayName}`}
                      style={{ "--ink": s.route === "channel" ? inkOf(s.channel) : "transparent" }}
                      value={s.route === "channel" ? s.channel ?? "" : ""}
                      disabled={!can}
                      onChange={(e) => {
                        const v = (e.currentTarget as HTMLSelectElement).value as ChannelId | "";
                        if (v) cmd.routeApp(s.pid, v);
                        else cmd.resetApp(s.pid);
                      }}
                    >
                      <option value="">
                        {s.route === "otherDevice" ? `Pinned: ${s.pinnedDevice ?? "other device"}` : "Windows default"}
                      </option>
                      {ids.map((id) => (
                        <option key={id} value={id}>{channelName(id)}</option>
                      ))}
                    </select>
                  </td>
                  <td class="cell-reset">
                    <button
                      type="button"
                      class="icon-btn"
                      aria-label={`Reset ${s.displayName} to the Windows default`}
                      title="Reset to the Windows default"
                      disabled={!can || s.route === "default"}
                      onClick={() => cmd.resetApp(s.pid)}
                    >
                      <IconArrowBackUp size={16} stroke={1.75} aria-hidden="true" />
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      <Dialog
        open={confirm}
        onClose={() => setConfirm(false)}
        title="Reset every app to the Windows default?"
        actions={
          <>
            <button type="button" class="btn btn-quiet" onClick={() => setConfirm(false)}>Cancel</button>
            <button
              type="button"
              class="btn btn-danger"
              onClick={async () => {
                await cmd.resetAllApps();
                setConfirm(false);
              }}
            >
              Reset all apps
            </button>
          </>
        }
      >
        <p>
          This clears <b>every</b> per-app output device in Windows, including ones you set in Windows Settings yourself, not only
          routes made here.
        </p>
      </Dialog>
    </div>
  );
}
