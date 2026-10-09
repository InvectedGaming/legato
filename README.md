# audiomixer

A Sonar-style audio mixer for Windows 11. It uses Virtual Audio Cable (VAC) lines as virtual devices. Working title.

- **Engine** (`src/AudioMixer.Engine`): WASAPI shared-mode, event-driven capture and render, float32 mixing, drift-compensated resampling, device mapping, per-app routing, settings.
- **App** (`src/AudioMixer.App`): a thin host. It serves a local web UI on `127.0.0.1` only. The UI is throwaway.
- **Tests** (`tests/AudioMixer.Tests`): xUnit tests for gain and ChatMix math, VAC mapping from fake endpoints, settings round-trip, DSP, and routing against a fake policy store.

## Run

Requires the .NET 8 SDK and VAC 4.x with 6 lines.

```
cd E:\Dev\audiomixer
dotnet run --project src/AudioMixer.App
```

The app opens http://127.0.0.1:47800/ in your browser. Press Ctrl+C to stop it.

Options:
- `--port N` sets the port.
- `--settings path.json` uses another settings file.
- `--no-browser` does not open the browser.

Settings are saved in `%APPDATA%\audiomixer\settings.json`.

Run the tests with `dotnet test`.

## Channels

| Channel | VAC line | Flow |
|---|---|---|
| Game | Line 1 | Apps play to **Line 1** (playback). The mixer captures Line 1 (recording). |
| Chat | Line 2 | Same as Game |
| Media | Line 3 | Same as Game |
| Aux | Line 4 | Same as Game |
| Mic | Line 5 | The mixer captures your real mic, applies level and mute, and plays the result to Line 5. Apps record from **Line 5**. |
| Stream | Line 6 | The mixer plays the streaming mix to Line 6. OBS records from **Line 6**. |

The mixer finds VAC endpoints by their properties, not by fixed GUIDs:
- the device path contains the VAC product GUID, or the interface name is "Virtual Audio Cable";
- the line number comes from the device description "Line N".

Renaming a device in Windows does not break the mapping. Channel names (Game, Chat, ...) are stored in the app settings; double-click a name in the UI to change it. The app never renames Windows devices.

The VAC code sits behind `IVirtualDriverBackend`. A different virtual driver can replace it.

## Mixes

- **Monitoring** goes to your headphones (default: Arctis Nova 7 headphones). It mixes each channel's Monitor fader, the ChatMix balance, and mic sidetone (off by default). The master Monitor fader sets the overall level.
- **Streaming** goes to Line 6. It mixes each channel's Stream fader and the mic's Stream fader. The master Stream fader sets the overall level.
- **ChatMix** affects monitoring only. In the centre, Game and Chat are both at 100%. Moving it towards Game lowers Chat, and the reverse.
- The Mic "Mic" fader and mute control what Line 5 receives. Muting the mic also mutes it in the sidetone and streaming mixes.

## Set up Discord, OBS and games

- **Discord**:
  - Set Input Device to `Line 5 (Virtual Audio Cable)`.
  - Set Output Device to `Line 2 (Virtual Audio Cable)` (Chat).
  - Turn off Discord's own noise suppression and auto gain if they sound wrong.
- **OBS**: add an *Audio Input Capture* source on `Line 6 (Virtual Audio Cable)`. Mute OBS's desktop and mic sources, so you do not capture audio twice.
- **Games, browsers, music**: use the Apps panel in the UI, or set the output in Windows Settings > System > Sound > Volume mixer.

## Per-app routing

The Apps panel lists apps that have audio sessions. Pick a channel for an app to route it there.

The mixer sets the app's Windows per-app output device for the console and multimedia roles. EarTrumpet uses the same method: the undocumented `IAudioPolicyConfigFactory` from `Windows.Media.Internal.AudioPolicyConfig`. The mixer tries the Win10 21H2+/Win11 interface GUID first, then the older one.

Notes:
- **Windows stores this setting per app.** It stays in place after the mixer closes. To undo it, use **Reset** on the app, or **Reset all apps**. Reset all apps also clears per-app devices that you set in Windows yourself.
- Some apps switch only after they restart playback, or after you restart the app.
- Windows routes by executable, so routing does not work well for MME-only apps or multi-process browsers.

## Engine notes

- All devices open in shared mode at their Windows mix format. The VAC cables stay at their fixed 48 kHz format.
- Each source feeds a ring buffer for each output. Each output reads through a drift-compensating resampler. A PI controller on the buffer fill level adjusts the rate by at most ±0.5%. The resampler also converts sample rates.
- VAC runs on the system timer, so it drifts against the headphones and the mic. The mixer logs drift once a minute (`Drift ...` lines) and shows it in the Engine table. The mixer does not use VAC's own clock correction.
- Unplugged or invalidated devices are reopened automatically, through device notifications and a 1 s supervisor loop. A failed device is retried every 3 s.
- The mixer never offers VAC endpoints as the monitoring output or the mic input. This prevents feedback loops.

## Not done yet

- EQ and presets (placeholder only)
- App icons
- Latency: all streams are shared mode, about 40-60 ms end to end. Exclusive mode and `IAudioClient3` are not used.
- No microphone processing, such as noise suppression, a gate, or a compressor.
