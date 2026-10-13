using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace AudioMixer.App.Api;

// The v1 wire contract. These types are the only shapes that cross the HTTP/WebSocket boundary; engine types never do.
// Response types: every property is always present (null where documented). Request types implement IApiRequest:
// omitted or null properties mean "leave unchanged" unless marked [Required].
// Compatibility: new optional request properties and new response properties/enum values/event types may be added within v1.
// Clients must ignore unknown response properties and unknown event types.

/// <summary>Marker for request bodies (the OpenAPI filter does not force their properties to be required).</summary>
public interface IApiRequest;

/// <summary>Stable channel id. Game, Chat, Media and Aux carry app audio; Mic is the processed microphone.</summary>
public enum ApiChannelId
{
    Game,
    Chat,
    Media,
    Aux,
    Mic,
}

/// <summary>The two output mixes. Monitoring goes to your headphones; Streaming goes to the stream cable (OBS).</summary>
public enum MixId
{
    Monitoring,
    Streaming,
}

/// <summary>Playback = apps play into the channel. Microphone = a real mic captured by the mixer.</summary>
public enum ChannelKind
{
    Playback,
    Microphone,
}

/// <summary>How an app's output is routed. Default = follows the Windows default; Channel = pinned to a mixer channel;
/// OtherDevice = pinned (in Windows) to a device that is not a mixer channel.</summary>
public enum SessionRoute
{
    Default,
    Channel,
    OtherDevice,
}

public enum HealthStatus
{
    /// <summary>Everything wanted is running and mapped.</summary>
    Ok,
    /// <summary>Audio flows but something is missing or failing (see problems).</summary>
    Degraded,
    /// <summary>No output stream is running.</summary>
    Down,
}

public enum StreamDirection
{
    Capture,
    Render,
}

public enum StreamState
{
    Stopped,
    Starting,
    Running,
    Failed,
}

/// <summary>One fader.</summary>
/// <param name="Volume">Fader position, 0..100 (percent of travel). Square-law taper: 100 = 0 dB, 50 = -12 dB, 0 = silence.</param>
/// <param name="Muted">Mute state. Independent of the volume.</param>
/// <param name="GainDb">The fader's gain in dB at this position, ignoring mute; null = silence (-infinity). Display only.</param>
public sealed record Fader(double Volume, bool Muted, double? GainDb);

/// <summary>Total gain from a channel to each mix output, including mute, ChatMix, the mic main fader and the master fader.</summary>
/// <param name="MonitoringDb">dB into the monitoring output; null = silent.</param>
/// <param name="StreamingDb">dB into the streaming output; null = silent.</param>
public sealed record EffectiveGain(double? MonitoringDb, double? StreamingDb);

/// <summary>The virtual cable (driver line) behind a channel or mix.</summary>
/// <param name="Line">Driver line number (VAC "Line N"), or null if the backend has no line for it.</param>
/// <param name="PlaybackEndpoint">Windows name of the cable's playback side, or null if not found.</param>
/// <param name="RecordingEndpoint">Windows name of the cable's recording side, or null if not found.</param>
/// <param name="AppEndpoint">The Windows device other apps should select for this channel (playback side for app channels, recording side for Mic and Streaming).</param>
/// <param name="Mapped">True if the endpoints the mixer needs are present and active.</param>
public sealed record VirtualDevice(int? Line, string? PlaybackEndpoint, string? RecordingEndpoint, string? AppEndpoint, bool Mapped);

/// <summary>An input channel strip.</summary>
/// <param name="Id">Stable id.</param>
/// <param name="Name">User display name. Written to Windows only by POST /channels/{channelId}/rename-device.</param>
/// <param name="DefaultName">Name used when the display name is reset.</param>
/// <param name="Kind">Playback (apps play into it) or Microphone.</param>
/// <param name="Routable">True if apps can be routed to this channel.</param>
/// <param name="Main">Channel level before the mixes. Only the mic has one: it sets what the virtual mic sends, and muting it mutes the mic everywhere. Null for other channels.</param>
/// <param name="Monitoring">Fader into the monitoring mix (for the mic: sidetone).</param>
/// <param name="Streaming">Fader into the streaming mix.</param>
/// <param name="Effective">Resulting total gain into each mix.</param>
/// <param name="VirtualDevice">The cable behind the channel.</param>
public sealed record Channel(
    ApiChannelId Id, string Name, string DefaultName, ChannelKind Kind, bool Routable,
    Fader? Main, Fader Monitoring, Fader Streaming, EffectiveGain Effective, VirtualDevice VirtualDevice);

/// <summary>A Windows audio device that the mixer can use (virtual-driver devices are never listed).</summary>
/// <param name="Id">Windows endpoint id. Stable while the device exists.</param>
/// <param name="Name">Windows friendly name.</param>
/// <param name="IsWindowsDefault">True if this is the Windows default device for its direction.</param>
/// <param name="Selected">True if the mixer uses this device.</param>
public sealed record Device(string Id, string Name, bool IsWindowsDefault, bool Selected);

/// <summary>Master section of one mix.</summary>
/// <param name="Id">Mix id.</param>
/// <param name="Name">Display name.</param>
/// <param name="DefaultName">Name used when the display name is reset.</param>
/// <param name="Renameable">True if the name can be changed (Streaming only).</param>
/// <param name="Fader">Master fader of the mix.</param>
/// <param name="OutputDevice">Monitoring: the selected headphones/speakers. Null for Streaming, or when no device exists.</param>
/// <param name="VirtualDevice">Streaming: the cable the mix is played to. Null for Monitoring.</param>
public sealed record MasterMix(MixId Id, string Name, string DefaultName, bool Renameable, Fader Fader, Device? OutputDevice, VirtualDevice? VirtualDevice);

/// <summary>Both master sections.</summary>
public sealed record Master(MasterMix Monitoring, MasterMix Streaming);

/// <summary>ChatMix: balance between two channels in the monitoring mix (streaming is not affected). The pair is selectable; the default is Game (left) and Chat (right).</summary>
/// <param name="Balance">-1 = full left (left 100%, right silent), 0 = centre (both 100%), +1 = full right (right 100%, left silent). The side you move away from stays at 100%; the other fades linearly in amplitude to exactly 0 at the end.</param>
/// <param name="Left">Channel at the left end of the slider: game, chat, media or aux.</param>
/// <param name="Right">Channel at the right end of the slider: game, chat, media or aux, never equal to left.</param>
/// <param name="LeftLevel">ChatMix level of the left channel in the monitoring mix, 0..100 %.</param>
/// <param name="RightLevel">ChatMix level of the right channel in the monitoring mix, 0..100 %.</param>
/// <param name="GameLevel">ChatMix level of Game, 0..100 %. 100 when Game is not in the pair.</param>
/// <param name="ChatLevel">ChatMix level of Chat, 0..100 %. 100 when Chat is not in the pair.</param>
public sealed record ChatMix(double Balance, ApiChannelId Left, ApiChannelId Right, double LeftLevel, double RightLevel, double GameLevel, double ChatLevel);

/// <summary>Real devices available to the mixer.</summary>
/// <param name="Outputs">Monitoring output candidates (render), sorted by name.</param>
/// <param name="Inputs">Microphone candidates (capture), sorted by name.</param>
/// <param name="SelectedOutputId">Device the monitoring mix plays to, or null.</param>
/// <param name="SelectedInputId">Device the Mic channel captures, or null.</param>
public sealed record Devices(IReadOnlyList<Device> Outputs, IReadOnlyList<Device> Inputs, string? SelectedOutputId, string? SelectedInputId);

/// <summary>A device an app currently has an audio session on.</summary>
/// <param name="Name">Channel display name if the device is a mixer channel, else the Windows device name.</param>
/// <param name="Channel">The channel, if the device is a mixer channel.</param>
public sealed record PlayingOn(string Name, ApiChannelId? Channel);

/// <summary>An app with audio sessions.</summary>
/// <param name="Pid">Process id. Use it to address the session.</param>
/// <param name="ProcessName">Executable name without .exe.</param>
/// <param name="DisplayName">Session display name (falls back to the process name).</param>
/// <param name="Active">True while the app is playing.</param>
/// <param name="Route">How the app is routed.</param>
/// <param name="Channel">The channel the app is routed to, when Route = channel.</param>
/// <param name="PinnedDevice">Device name the app is pinned to, when Route = otherDevice.</param>
/// <param name="PlayingOn">Where the app's sessions currently are (may lag behind the route until the app restarts playback).</param>
public sealed record AppSession(uint Pid, string ProcessName, string DisplayName, bool Active, SessionRoute Route,
    ApiChannelId? Channel, string? PinnedDevice, IReadOnlyList<PlayingOn> PlayingOn);

/// <summary>One engine audio stream.</summary>
/// <param name="Id">Stable stream id, e.g. captureGame, outputMonitor.</param>
/// <param name="Direction">Capture (into the mixer) or render (out of it).</param>
/// <param name="Target">What the stream carries: a channel id (game..mic), monitoring, streaming or micOut.</param>
/// <param name="State">Stream state.</param>
/// <param name="DeviceId">Windows endpoint id, if any.</param>
/// <param name="DeviceName">Windows device name, if open.</param>
/// <param name="Error">Last error, if any.</param>
/// <param name="SampleRate">Device sample rate in Hz, or null when not open.</param>
/// <param name="Underruns">Resampler underrun events (render streams).</param>
/// <param name="DroppedFrames">Frames dropped to keep latency bounded (render streams).</param>
/// <param name="DriftPpm">Largest clock-drift correction in parts per million (render streams), else null.</param>
/// <param name="FillMs">Lowest smoothed buffer fill in ms among the sources a render stream plays (target 20), 1 decimal; null for capture streams, when nothing plays, or when the engine does not track it.</param>
/// <param name="DriftSettled">Whether the drift controllers of every source a render stream plays have locked; null for capture streams, when nothing plays, or when the engine does not track it.</param>
/// <param name="TargetMs">Largest current target fill in ms among the sources a render stream plays (adaptive: it grows after an underrun and shrinks after a clean stretch), 1 decimal; null for capture streams, when nothing plays, or when the engine does not track it.</param>
/// <param name="DeviceGlitches">Glitches Windows reported at the device since the stream opened: capture packets marked as a data discontinuity (audio lost before the mixer got it), or render wake-ups that found the device buffer empty; null when the engine does not count them.</param>
public sealed record EngineStream(string Id, StreamDirection Direction, string Target, StreamState State, string? DeviceId,
    string? DeviceName, string? Error, int? SampleRate, long Underruns, long DroppedFrames, int? DriftPpm, double? FillMs,
    bool? DriftSettled, double? TargetMs, long? DeviceGlitches);

/// <summary>What went wrong in a glitch.</summary>
public enum GlitchKind
{
    /// <summary>A source ran dry on an output (the output concealed a gap).</summary>
    Underrun,
    /// <summary>A source overfilled and the output skipped ahead (crossfaded).</summary>
    Drop,
    /// <summary>Windows marked a capture packet as a discontinuity: audio was lost before the mixer.</summary>
    CaptureDiscontinuity,
    /// <summary>A render device buffer was found empty: the device played a gap.</summary>
    DeviceStarved,
}

/// <summary>One entry of the recent-glitch log.</summary>
/// <param name="At">When it was seen (UTC, ISO 8601, about 250 ms resolution).</param>
/// <param name="Stream">The engine stream id (captureMedia, outputMonitor, ...).</param>
/// <param name="Kind">What went wrong.</param>
/// <param name="Channel">The source channel, for underruns and drops; else null.</param>
/// <param name="Count">How many of them in that moment.</param>
public sealed record GlitchEvent(DateTimeOffset At, string Stream, GlitchKind Kind, ApiChannelId? Channel, long Count);

/// <summary>Engine status.</summary>
/// <param name="Backend">Virtual driver backend name.</param>
/// <param name="Status">Overall health.</param>
/// <param name="Problems">Human-readable problems (mapping and stream errors).</param>
/// <param name="Streams">All engine streams.</param>
/// <param name="RecentGlitches">The most recent glitches (at most 32), oldest first; null when the engine does not log them.</param>
public sealed record EngineStatus(string Backend, HealthStatus Status, IReadOnlyList<string> Problems, IReadOnlyList<EngineStream> Streams,
    IReadOnlyList<GlitchEvent>? RecentGlitches);

/// <summary>Liveness/health summary.</summary>
/// <param name="Status">Overall health.</param>
/// <param name="Version">Current state version.</param>
/// <param name="Backend">Virtual driver backend name.</param>
/// <param name="Problems">Human-readable problems.</param>
/// <param name="StreamsRunning">Number of running engine streams.</param>
/// <param name="StreamsFailed">Number of failed engine streams.</param>
/// <param name="UptimeSeconds">Seconds since the API started.</param>
public sealed record Health(HealthStatus Status, long Version, string Backend, IReadOnlyList<string> Problems, int StreamsRunning,
    int StreamsFailed, long UptimeSeconds);

/// <summary>Full mixer state. Same data the WebSocket "snapshot" event carries.</summary>
/// <param name="Version">Monotonic state version. Each delta event increments it by exactly 1.</param>
/// <param name="Channels">Input channels in display order: game, chat, media, aux, mic.</param>
/// <param name="Master">Master sections.</param>
/// <param name="ChatMix">ChatMix.</param>
/// <param name="Devices">Real devices.</param>
/// <param name="Sessions">Apps with audio sessions.</param>
/// <param name="Engine">Engine status.</param>
/// <param name="Eq">EQ of each channel that has one (game, chat, media, aux).</param>
/// <param name="Presets">All EQ presets: built-in first, then user and imported ones.</param>
/// <param name="MicProcessing">Mic processing chain (noise suppression, gate, compressor, ...).</param>
/// <param name="DeviceNames">Windows names of the virtual cables and the rename helper status.</param>
public sealed record State(long Version, IReadOnlyList<Channel> Channels, Master Master, ChatMix ChatMix, Devices Devices,
    IReadOnlyList<AppSession> Sessions, EngineStatus Engine, IReadOnlyList<ChannelEq> Eq, IReadOnlyList<Preset> Presets,
    MicProcessing MicProcessing, DeviceNames DeviceNames);

/// <summary>Feature flags. A UI should hide features whose flag is false. Flags only ever turn on within v1.</summary>
/// <param name="Channels">Channel faders and mutes.</param>
/// <param name="ChannelRename">Channel and streaming-mix display names can be changed.</param>
/// <param name="ChatMix">ChatMix balance.</param>
/// <param name="DeviceSelection">Monitoring output and mic input can be chosen.</param>
/// <param name="AppRouting">Apps can be routed to channels.</param>
/// <param name="Meters">Level meters on the event stream.</param>
/// <param name="SettingsBackup">Settings document can be exported and restored.</param>
/// <param name="Eq">Per-channel EQ on game, chat, media and aux: 10 parametric bands, preamp, bass/treble boost, voice clarity, safety limiter.</param>
/// <param name="Presets">EQ presets: built-in, user CRUD, apply to a channel, Sonar import. Two categories: channel and mic.</param>
/// <param name="MicProcessing">Mic processing chain: input gain, high-pass, AI noise suppression, gate, EQ, compressor, limiter (GET/PATCH /api/v1/channels/mic/processing).</param>
/// <param name="DeviceRename">The virtual cables can be renamed in Windows: the optional helper service is installed and answering. See GET /api/v1/device-names.</param>
/// <param name="AppIcons">App icons for sessions (not implemented yet).</param>
/// <param name="MicEq">Mic EQ: the eq stage of the mic chain, with the same endpoints and shapes as the channel EQ
/// (/api/v1/channels/mic/eq, .../eq/preset, .../eq/response), mic presets (category mic) and Sonar mic config import.</param>
/// <param name="EffectChains">Effect chains: every channel's processing is an ordered, editable list of stages (GET /api/v1/effects,
/// GET/PUT /api/v1/channels/{id}/chain, PATCH .../chain/stages/{stageId}, state.chains, chain.updated, meters.stages). The legacy EQ and
/// mic processing endpoints map onto the first stage of each type. Only the Rust implementation has them; this .NET implementation
/// reports false and keeps the fixed EQ and mic processing endpoints.</param>
public sealed record Capabilities(bool Channels, bool ChannelRename, bool ChatMix, bool DeviceSelection, bool AppRouting, bool Meters,
    bool SettingsBackup, bool Eq, bool Presets, bool MicProcessing, bool DeviceRename, bool AppIcons, bool MicEq, bool EffectChains);

/// <summary>Value ranges and id sets, so a UI never hardcodes them.</summary>
/// <param name="VolumeMin">Lowest fader volume.</param>
/// <param name="VolumeMax">Highest fader volume.</param>
/// <param name="NameMaxLength">Maximum display name length (after trimming).</param>
/// <param name="ChatMixMin">Lowest ChatMix balance.</param>
/// <param name="ChatMixMax">Highest ChatMix balance.</param>
/// <param name="MeterRateHz">Maximum meter event rate.</param>
/// <param name="MeterFloorDb">dBFS at meter level 0 (level 1 = 0 dBFS, linear in dB between).</param>
/// <param name="ChannelIds">All channel ids, in display order.</param>
/// <param name="RoutableChannelIds">Channel ids apps can be routed to.</param>
/// <param name="MixIds">Mix ids.</param>
/// <param name="Eq">EQ ranges, fixed frequencies and the channels that have an EQ.</param>
/// <param name="MicProcessing">Ranges of every mic-processing parameter.</param>
public sealed record Limits(double VolumeMin, double VolumeMax, int NameMaxLength, double ChatMixMin, double ChatMixMax, int MeterRateHz,
    double MeterFloorDb, IReadOnlyList<ApiChannelId> ChannelIds, IReadOnlyList<ApiChannelId> RoutableChannelIds, IReadOnlyList<MixId> MixIds,
    EqRanges Eq, MicProcessingLimits MicProcessing);

/// <summary>API and app version plus capabilities.</summary>
/// <param name="Api">Contract version (semver). The major part matches the /api/vN prefix.</param>
/// <param name="App">Application build version.</param>
/// <param name="Capabilities">Feature flags.</param>
/// <param name="Limits">Ranges and ids.</param>
/// <param name="DeviceRenameError">Why capabilities.deviceRename is false (helper not installed, not reachable, not trusted, or it
/// refused this account), from the last helper ping; null when it is true. Show it next to the disabled rename controls.
/// Same as deviceNames.helperError.</param>
/// <param name="RoutingSimulated">True when app routing is simulated (the app runs with --fake-routing, or --no-audio, which implies
/// it): routes are kept in memory for this launch and reported in sessions, but Windows per-app devices are never changed.</param>
public sealed record VersionInfo(string Api, string App, Capabilities Capabilities, Limits Limits, string? DeviceRenameError = null,
    bool RoutingSimulated = false);

/// <summary>A channel's post-fader send levels, 0..1 on the meter scale.</summary>
/// <param name="Monitoring">Into the monitoring mix: after the channel's processing (its effect chain, or EQ and safety limiter) and its monitoring fader (ChatMix included), before the master fader.</param>
/// <param name="Streaming">Into the streaming mix, likewise.</param>
public sealed record SendLevels(double Monitoring, double Streaming);

/// <summary>Post-fader send levels per channel.</summary>
/// <param name="Game">Game.</param>
/// <param name="Chat">Chat.</param>
/// <param name="Media">Media.</param>
/// <param name="Aux">Aux.</param>
/// <param name="Mic">Mic (after processing).</param>
public sealed record ChannelSends(SendLevels Game, SendLevels Chat, SendLevels Media, SendLevels Aux, SendLevels Mic);

/// <summary>Per channel: true when the signal reached full scale before the fader in the period (the input, or the output of the channel's processing, at -0.01 dBFS or above; a safety limiter holds peaks there).</summary>
/// <param name="Game">Game.</param>
/// <param name="Chat">Chat.</param>
/// <param name="Media">Media.</param>
/// <param name="Aux">Aux.</param>
/// <param name="Mic">Mic (raw input).</param>
public sealed record ChannelClip(bool Game, bool Chat, bool Media, bool Aux, bool Mic);

/// <summary>Level meters, 0..1 on a dB scale (see limits.meterFloorDb). Channel values are pre-fader input levels; mix values are post-fader output levels.</summary>
/// <param name="Game">Game input level.</param>
/// <param name="Chat">Chat input level.</param>
/// <param name="Media">Media input level.</param>
/// <param name="Aux">Aux input level.</param>
/// <param name="Mic">Raw mic input level, before processing.</param>
/// <param name="MicOut">Level sent to the Mic cable, after processing and the mic main fader.</param>
/// <param name="Monitoring">Monitoring output level.</param>
/// <param name="Streaming">Streaming output level.</param>
/// <param name="MicProcessing">Mic processing chain meters (levels, gate state, gain reduction).</param>
/// <param name="Sends">Post-fader send levels per channel (what a channel strip's meter shows); null when the engine does not measure them.</param>
/// <param name="Clip">Pre-fader clip indication per channel; null when the engine does not measure it.</param>
public sealed record Meters(double Game, double Chat, double Media, double Aux, double Mic, double MicOut, double Monitoring, double Streaming,
    MicMeters MicProcessing, ChannelSends? Sends, ChannelClip? Clip);

/// <summary>The persisted settings document.</summary>
/// <param name="Path">Settings file path.</param>
/// <param name="Document">The full settings document. Treat it as opaque: its shape is not part of the v1 contract. PUT it back to restore.</param>
public sealed record SettingsInfo(string Path, JsonElement Document);

// ---------- requests ----------

/// <summary>Partial fader update.</summary>
/// <param name="Volume">New volume (limits.volumeMin..volumeMax). Omit to keep.</param>
/// <param name="Muted">New mute state. Omit to keep.</param>
public sealed record FaderUpdate([property: Range(0, 100)] double? Volume, bool? Muted) : IApiRequest;

/// <summary>Partial channel update (PATCH). Omitted properties are unchanged; all changes apply atomically.</summary>
/// <param name="Name">New display name; "" resets it to the default name. Max limits.nameMaxLength characters after trimming.</param>
/// <param name="Main">Main fader (mic only; 400 for other channels).</param>
/// <param name="Monitoring">Monitoring-mix fader.</param>
/// <param name="Streaming">Streaming-mix fader.</param>
public sealed record ChannelUpdate([property: MaxLength(40)] string? Name, FaderUpdate? Main, FaderUpdate? Monitoring, FaderUpdate? Streaming) : IApiRequest;

/// <summary>Partial update of one master section.</summary>
/// <param name="Name">New display name (streaming only); "" resets it.</param>
/// <param name="Volume">Master volume.</param>
/// <param name="Muted">Master mute.</param>
public sealed record MasterMixUpdate([property: MaxLength(40)] string? Name, [property: Range(0, 100)] double? Volume, bool? Muted) : IApiRequest;

/// <summary>Partial master update (PATCH).</summary>
public sealed record MasterUpdate(MasterMixUpdate? Monitoring, MasterMixUpdate? Streaming) : IApiRequest;

/// <summary>ChatMix update (PUT). Send balance, left, right, or any combination (at least one). Omitted or null values do not change.</summary>
/// <param name="Balance">-1 (full left, right silent) .. 0 (centre, both 100%) .. +1 (full right, left silent).</param>
/// <param name="Left">New left channel: game, chat, media or aux (limits.routableChannelIds). Must differ from right.</param>
/// <param name="Right">New right channel: game, chat, media or aux. Must differ from left.</param>
public sealed record ChatMixUpdate([property: Range(-1, 1)] double? Balance, ApiChannelId? Left, ApiChannelId? Right) : IApiRequest;

/// <summary>Device selection (PUT).</summary>
/// <param name="Id">Device id from GET /api/v1/devices.</param>
public sealed record DeviceSelection([property: Required] string? Id) : IApiRequest;

/// <summary>Route an app to a channel (PUT).</summary>
/// <param name="Channel">A routable channel id (limits.routableChannelIds).</param>
public sealed record RouteUpdate([property: Required] ApiChannelId? Channel) : IApiRequest;

/// <summary>Settings restore (PUT).</summary>
/// <param name="Document">A document previously returned by GET /api/v1/settings. It is normalized: missing values get defaults, out-of-range values are clamped.</param>
public sealed record SettingsRestore([property: Required] JsonElement? Document) : IApiRequest;

// ---------- Windows device names (rename helper) ----------

/// <summary>Windows names of one virtual cable line.</summary>
/// <param name="Line">Driver line number.</param>
/// <param name="Target">What the line carries: a channel id (game, chat, media, aux, mic) or streaming.</param>
/// <param name="PlaybackName">Windows device description of the playback endpoint (shown as "name (Virtual Audio Cable)"), null if the endpoint is missing.</param>
/// <param name="RecordingName">Windows device description of the recording endpoint, null if missing.</param>
/// <param name="AppliedName">Name the mixer gave this line in Windows, null if it never renamed it.</param>
/// <param name="UpToDate">False when Windows shows something other than appliedName (for example after a driver update reset it).</param>
public sealed record DeviceNameLine(int Line, string Target, string? PlaybackName, string? RecordingName, string? AppliedName, bool UpToDate);

/// <summary>Renaming the virtual cables in Windows. Needs the optional helper service (scripts/install-helper.ps1).</summary>
/// <param name="HelperAvailable">True when the helper service answers. Same as capabilities.deviceRename.</param>
/// <param name="HelperVersion">Helper version, null when unavailable.</param>
/// <param name="Method">How the helper renames ("propertyStore"), null when unavailable.</param>
/// <param name="HelperError">Why the helper is unavailable, null when available.</param>
/// <param name="ReapplyOnStart">Re-apply the names at start when Windows shows something else.</param>
/// <param name="NameMaxLength">Maximum Windows name length.</param>
/// <param name="Lines">Every mapped cable line.</param>
public sealed record DeviceNames(bool HelperAvailable, string? HelperVersion, string? Method, string? HelperError, bool ReapplyOnStart,
    int NameMaxLength, IReadOnlyList<DeviceNameLine> Lines);

/// <summary>One Windows endpoint changed by a rename.</summary>
/// <param name="Id">Windows endpoint id.</param>
/// <param name="Direction">Render = the cable's playback side, capture = its recording side.</param>
/// <param name="PreviousName">Device description before.</param>
/// <param name="Name">Device description after.</param>
public sealed record RenamedEndpoint(string Id, StreamDirection Direction, string PreviousName, string Name);

/// <summary>Result of a rename or restore.</summary>
/// <param name="Line">Line number.</param>
/// <param name="Target">Channel id or streaming.</param>
/// <param name="Name">Windows name of the line now.</param>
/// <param name="Endpoints">Endpoints that changed (empty when they already had the name).</param>
/// <param name="DeviceNames">Updated device-name state.</param>
public sealed record DeviceRenameResult(int Line, string Target, string Name, IReadOnlyList<RenamedEndpoint> Endpoints, DeviceNames DeviceNames);

/// <summary>Rename (POST) the Windows endpoints of a line: playback and recording.</summary>
/// <param name="Name">New Windows name, 1..32 characters after trimming (letters, digits, spaces, -_.,'&amp;+!()[]#@~). Omit to use the channel's display name.</param>
/// <param name="Restore">True: put back the driver's original name ("Line N"); name must be omitted.</param>
public sealed record DeviceRenameRequest([property: MaxLength(32)] string? Name, bool? Restore) : IApiRequest;

/// <summary>Device-name settings (PATCH).</summary>
/// <param name="ReapplyOnStart">Re-apply the names at start.</param>
public sealed record DeviceNamesUpdate(bool? ReapplyOnStart) : IApiRequest;
