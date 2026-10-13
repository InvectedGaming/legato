# Trying the Rust build (legato.exe)

The Rust engine (`rust/`, executable `legato.exe`) is a drop-in for the .NET app: same API, same UI, same settings, same
rename helper. This guide gets you from the .NET app to a 30 to 60 minute soak test and back. All commands are
PowerShell 5.1, one per block.

## 1. Build the release exe

From the repo root:

```powershell
Set-Location E:\Dev\audiomixer\rust
```

```powershell
cargo build --release
```

The exe is `E:\Dev\audiomixer\rust\target\release\legato.exe`. A release build is needed: the debug build is too slow
for real-time audio.

## 2. Quit the .NET app

Only one instance can own port 47800. Close the .NET app (the console window it runs in, or end its process in Task Manager). Check the port is free; this prints nothing when it is:

```powershell
Get-NetTCPConnection -LocalPort 47800 -State Listen -ErrorAction SilentlyContinue
```

## 3. Start legato.exe

```powershell
E:\Dev\audiomixer\rust\target\release\legato.exe
```

No flags. It opens the UI in your browser. Leave the window open: closing it (or Ctrl+C) stops the mixer, and the shutdown
saves your settings.

If monitor underruns persist, raise the buffer (adds latency, see BEHAVIOUR.md 4.1); the default is 25 ms on the monitor
and 30 ms on the cable outputs:

```powershell
E:\Dev\audiomixer\rust\target\release\legato.exe --buffer-ms 35
```

## 4. What is shared with .NET

- **Settings**: `%APPDATA%\audiomixer\settings.json`, the same file. A file written by an older version is copied once to
  `settings.json.bak-v<old>` before it is rewritten. A current (version 4) file is not backed up, so copy it yourself
  first if you want a restore point:

```powershell
Copy-Item $env:APPDATA\audiomixer\settings.json $env:APPDATA\audiomixer\settings.before-rust.json
```

- **Rename helper**: the installed helper service. Nothing to reinstall. Check "Rename in Windows" works (soak list).
- Presets (`presets.json`) are shared too.

## 5. Soak checklist (30 to 60 minutes, real use)

Play and talk as you normally would, and tick these off.

- [ ] Drift settled: 1 to 2 minutes after the audio starts, every playing render stream shows `driftSettled: true` (section 7).
      `driftPpm` stays within a few hundred ppm and does not hunt. A VAC line may keep moving by tens of ppm: that is VAC's
      own clock.
- [ ] Underruns: note the counts at the start, after 10 minutes and at the end (UI: System tab, Underruns column). Ideal is
      0 on all streams, and the monitor should not click. A few at start or at a device change are tolerable; a number
      that keeps rising is a bug (report which stream and when).
- [ ] Meters move with the audio on every channel, the master and the mic, and fall to zero in silence.
- [ ] ChatMix: sweep the balance end to end, change the pair, check the chat/game levels follow with no clicks.
- [ ] Routing: play audio in Chrome, move it to Game, then back to its original channel; the sound follows within a
      second or two and the Chrome session shows its new channel.
- [ ] Mic with noise suppression on and off: toggle while talking, no pop, no stuck state; the mic meter responds.
- [ ] Discord on Line 5: Discord's input device is Line 5; a friend (or a second account) hears you, and hears the
      change when noise suppression toggles.
- [ ] OBS on Line 6: OBS audio source is Line 6; its meter shows the streaming mix, and Stream faders change it.
- [ ] EQ presets: apply a few presets on a channel and on the mic, hear the change, check the curve in the UI.
- [ ] Rename: "Rename in Windows" on a line, see the new name in Sound settings and in Discord/OBS; rename back.
- [ ] Quit with Ctrl+C in the legato window and start it again: settings and names are intact.

## 6. Noise suppression compared with .NET

Both engines use RNNoise, but the Rust build uses `nnnoiseless`, which ships an older model, about 1 dB weaker on
steady noise. To compare, record the same noise (a fan, keyboard) twice with your usual mic settings: once on legato.exe,
once on the .NET app (switch back with section 8). Use Strength 100 in both, say the same sentence, and listen on
headphones or compare the recordings in Audacity. If it is not enough, raise the Strength a notch or turn on the noise
gate, which both engines implement identically.

## 7. Read drift, fill, settled and underruns

**UI**: the System tab lists every stream with its state, rate, underruns, dropped frames and drift in ppm. The status
dot in the header shows the largest drift and the total underruns on hover. The UI does not show `fillMs` or
`driftSettled`; use the API for those.

**Health** (no token) gives the overall status and the stream counts:

```powershell
Invoke-RestMethod http://127.0.0.1:47800/api/v1/health
```

It has `status` (`ok`, `degraded`, `down`), `streamsRunning`, `streamsFailed` and `uptimeSeconds`. It does not list streams.

**Per-stream figures** (`driftPpm`, `fillMs`, `driftSettled`, `underruns`) are in `GET /api/v1/engine`, which needs the
per-launch token. The page embeds the token, so read it from there:

```powershell
$token = [regex]::Match((Invoke-WebRequest http://127.0.0.1:47800/ -UseBasicParsing).Content, 'name="audiomixer-token" content="([^"]+)"').Groups[1].Value
```

```powershell
(Invoke-RestMethod http://127.0.0.1:47800/api/v1/engine -Headers @{ Authorization = "Bearer $token" }).streams | Format-Table id, state, underruns, droppedFrames, driftPpm, fillMs, driftSettled
```

Read the numbers as follows. `fillMs` is the smoothed buffer fill and should sit near the target (25 on the monitor,
30 on the cable outputs); a value near 0 means an underrun is close. `driftSettled` turns `true` about 5 seconds after
a source starts playing. Capture streams show `null` for the three drift figures.

## 8. Go back to .NET

Stop legato.exe (Ctrl+C in its window, or close it). Then start the .NET app the way you always do. Settings are shared, so
nothing needs converting. If something looks wrong in the settings, restore your copy:

```powershell
Copy-Item $env:APPDATA\audiomixer\settings.before-rust.json $env:APPDATA\audiomixer\settings.json -Force
```
