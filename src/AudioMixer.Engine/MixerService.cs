using AudioMixer.Engine.Backends;
using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Dsp.Mic;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Routing;
using AudioMixer.Engine.Settings;
using Microsoft.Extensions.Logging;

namespace AudioMixer.Engine;

public sealed record FaderDto(double Volume, bool Muted);
public sealed record DeviceDto(string Id, string Name, bool IsDefault);
/// <summary>The virtual-driver line behind a channel. Render = the cable's playback side, Capture = its recording side.</summary>
public sealed record VirtualLineDto(int? Line, string? RenderEndpoint, string? CaptureEndpoint, bool Mapped);
public sealed record ChannelDto(ChannelId Id, string Name, VirtualLineDto Virtual, FaderDto Monitor, FaderDto Stream);
/// <param name="Processing">Copy of the mic processing settings.</param>
/// <param name="NoiseSuppressorError">Why the noise suppressor cannot run at all (native library missing), else null.</param>
public sealed record MicDto(string Name, VirtualLineDto Virtual, DeviceDto? InputDevice, FaderDto Main, FaderDto Monitor, FaderDto Stream,
    MicProcessingSettings Processing, string? NoiseSuppressorError);
public sealed record MasterDto(FaderDto Monitor, FaderDto Stream, DeviceDto? OutputDevice, string StreamName, VirtualLineDto StreamVirtual);
public sealed record MixerStateDto(
    long Version, string Backend, IReadOnlyList<string> Problems, IReadOnlyList<ChannelDto> Channels, MicDto Mic, MasterDto Master,
    double ChatMix, ChannelId ChatMixLeft, ChannelId ChatMixRight, IReadOnlyList<DeviceDto> Outputs, IReadOnlyList<DeviceDto> Inputs, IReadOnlyList<SlotStatus> Engine,
    string SettingsPath, GainTable Gains);
public sealed record MetersDto(IReadOnlyDictionary<ChannelId, float> Sources, float Monitor, float Stream, float MicOut, MicProcessingMeters MicProcessing);
public sealed record PlayingOnDto(string Name, ChannelId? Channel);
public sealed record AppDto(uint Pid, string ProcessName, string DisplayName, bool Active, ChannelId? Channel,
    string? PinnedEndpointId, string? PinnedEndpointName, IReadOnlyList<PlayingOnDto> PlayingOn);

/// <summary>Partial fader update. Null fields are left unchanged.</summary>
public sealed record FaderChange(double? Volume, bool? Muted);

/// <summary>
/// Facade between the engine and any API/UI layer. The HTTP API (AudioMixer.App) talks only to this class.
/// Thread-safe.
/// </summary>
public sealed partial class MixerService : IEngineTargetProvider, IDisposable
{
    private readonly SettingsStore _store;
    private readonly IEndpointProvider _endpoints;
    private readonly IVirtualDriverBackend _backend;
    private readonly ISessionProvider _sessions;
    private readonly AppRouter _router;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly Timer _saveTimer;
    private readonly IAudioEngine _engine;
    private MixerSettings _settings;
    private IReadOnlyList<EndpointInfo> _allEndpoints = Array.Empty<EndpointInfo>();
    private ChannelEndpointMap _map;
    private List<EndpointInfo> _outputs = new();
    private List<EndpointInfo> _inputs = new();
    private EndpointInfo? _monitorDevice;
    private EndpointInfo? _micDevice;
    private string? _defaultOutputId;
    private string? _defaultInputId;
    private long _version;

    public MixerService(SettingsStore store, IEndpointProvider endpoints, IVirtualDriverBackend backend,
        ISessionProvider sessions, IAudioPolicyConfig policy, ILogger logger,
        Func<IEngineTargetProvider, ILogger, IAudioEngine>? engineFactory = null)
    {
        _store = store;
        _endpoints = endpoints;
        _backend = backend;
        _sessions = sessions;
        _router = new AppRouter(policy);
        RoutingSimulated = policy is SimulatedAudioPolicyConfig;
        _logger = logger;
        _settings = store.Load();
        _map = ChannelEndpointMap.Empty(backend.Name, "Not enumerated yet.");
        _saveTimer = new Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
        _engine = engineFactory is null ? new AudioEngine(this, logger) : engineFactory(this, logger);
        _engine.Gains = MixMath.Compute(_settings);
        PushEq();
        PushMicProcessing();
    }

    /// <summary>
    /// True when per-app routing goes to an in-memory store (<see cref="SimulatedAudioPolicyConfig"/>, used by --fake-routing
    /// and --no-audio): Windows per-app preferences are never read or written, and assignments are not saved to settings.
    /// </summary>
    public bool RoutingSimulated { get; }

    /// <summary>Hands the current mic processing settings and the mic EQ to the engine (if it can process the mic). Call under _lock or before sharing.</summary>
    private void PushMicProcessing()
    {
        if (_engine is IMicProcessingEngine mic) mic.SetMicProcessing(MicChainConfig.From(_settings.Mic.Processing, MicEqSnapshotLocked()));
    }

    /// <summary>Raised (on any thread) after settings or devices change.</summary>
    public event Action? Changed;

    public long Version => Interlocked.Read(ref _version);

    public void Start()
    {
        // Write the loaded settings back at once, so an older or hand-edited file is stored in the current (version 4) format
        // before the API answers (docs/BEHAVIOUR.md "Settings file"). Unchanged content is not rewritten.
        SaveNow();
        RefreshDevices();
        _engine.Start();
    }

    // ---------- device mapping ----------

    public void RefreshDevices()
    {
        var all = _endpoints.GetEndpoints();
        var map = _backend.Map(all);
        var virt = map.AllEndpointIds;
        var outputs = DeviceResolver.RealDevices(all, EndpointFlow.Render, virt);
        var inputs = DeviceResolver.RealDevices(all, EndpointFlow.Capture, virt);
        var defOut = _endpoints.GetDefaultEndpointId(EndpointFlow.Render);
        var defIn = _endpoints.GetDefaultEndpointId(EndpointFlow.Capture);
        lock (_lock)
        {
            _defaultOutputId = defOut;
            _defaultInputId = defIn;
            _allEndpoints = all;
            _map = map;
            _outputs = outputs;
            _inputs = inputs;
            ResolveDevicesLocked();
        }
        foreach (var p in map.Problems) _logger.LogWarning("Mapping: {Problem}", p);
        _logger.LogInformation("Mapped channels via {Backend}: {Map}", map.BackendName,
            string.Join(", ", map.Channels.Values.OrderBy(c => c.Channel).Select(c =>
                $"{c.Channel}=Line {c.Line}{(c.IsComplete ? "" : " (incomplete)")}")));
        _logger.LogInformation("Monitor output: {Out}; mic input: {In}", _monitorDevice?.FriendlyName ?? "(none)", _micDevice?.FriendlyName ?? "(none)");
        Bump();
    }

    private void ResolveDevicesLocked()
    {
        _monitorDevice = DeviceResolver.Resolve(_outputs, _settings.Master.OutputDeviceId, _settings.Master.OutputDeviceName,
            RealOrNull(_defaultOutputId));
        _micDevice = DeviceResolver.Resolve(_inputs, _settings.Mic.InputDeviceId, _settings.Mic.InputDeviceName,
            RealOrNull(_defaultInputId));
    }

    private string? RealOrNull(string? id) => id is not null && !_map.AllEndpointIds.Contains(id) ? id : null;

    public ChannelEndpointMap Map { get { lock (_lock) return _map; } }

    EngineTargets IEngineTargetProvider.GetTargets(bool devicesChanged)
    {
        if (devicesChanged) RefreshDevices();
        lock (_lock)
        {
            string? Cap(ChannelId c) => _map.Get(c)?.Capture is { IsActive: true } e ? e.Id : null;
            string? Ren(ChannelId c) => _map.Get(c)?.Render is { IsActive: true } e ? e.Id : null;
            var caps = new Dictionary<ChannelId, string?>
            {
                [ChannelId.Game] = Cap(ChannelId.Game),
                [ChannelId.Chat] = Cap(ChannelId.Chat),
                [ChannelId.Media] = Cap(ChannelId.Media),
                [ChannelId.Aux] = Cap(ChannelId.Aux),
                [ChannelId.Mic] = _micDevice?.Id,
            };
            return new EngineTargets(caps, _monitorDevice?.Id, Ren(ChannelId.Stream), Ren(ChannelId.Mic));
        }
    }

    // ---------- state for the UI ----------

    public MixerStateDto GetState()
    {
        lock (_lock)
        {
            var s = _settings;
            static FaderDto F(FaderSettings f) => new(f.Volume, f.Muted);
            var channels = Channels.AppChannels.Select(c =>
            {
                var m = _map.Get(c);
                var cs = s.Channel(c);
                return new ChannelDto(c, s.DisplayName(c),
                    new VirtualLineDto(m?.Line, m?.Render?.FriendlyName, m?.Capture?.FriendlyName, m?.IsComplete ?? false),
                    F(cs.Monitor), F(cs.Stream));
            }).ToList();
            var micMap = _map.Get(ChannelId.Mic);
            var mic = new MicDto(s.DisplayName(ChannelId.Mic),
                new VirtualLineDto(micMap?.Line, micMap?.Render?.FriendlyName, micMap?.Capture?.FriendlyName, micMap?.Render is { IsActive: true }),
                Dev(_micDevice, _defaultInputId), F(s.Mic.Main), F(s.Mic.Monitor), F(s.Mic.Stream),
                SettingsStore.DeepClone(s.Mic.Processing),
                _engine is IMicProcessingEngine mp ? mp.NoiseSuppressorError : RnNoiseNative.Error);
            var strMap = _map.Get(ChannelId.Stream);
            var master = new MasterDto(F(s.Master.Monitor), F(s.Master.Stream), Dev(_monitorDevice, _defaultOutputId), s.DisplayName(ChannelId.Stream),
                new VirtualLineDto(strMap?.Line, strMap?.Render?.FriendlyName, strMap?.Capture?.FriendlyName, strMap?.Render is { IsActive: true }));
            return new MixerStateDto(Version, _map.BackendName, _map.Problems, channels, mic, master, s.ChatMix, s.ChatMixLeft, s.ChatMixRight,
                _outputs.Select(e => Dev(e, _defaultOutputId)!).ToList(), _inputs.Select(e => Dev(e, _defaultInputId)!).ToList(),
                _engine.GetStatus(), _store.Path, _engine.Gains);
        }
    }

    private static DeviceDto? Dev(EndpointInfo? e, string? defaultId) =>
        e is null ? null : new DeviceDto(e.Id, e.FriendlyName, string.Equals(e.Id, defaultId, StringComparison.OrdinalIgnoreCase));

    public MetersDto GetMeters()
    {
        var (src, mon, str, mic) = _engine.TakeMeters();
        var dict = new Dictionary<ChannelId, float>();
        for (var i = 0; i < src.Length; i++) dict[(ChannelId)i] = src[i];
        var micProcessing = _engine is IMicProcessingEngine mp ? mp.TakeMicProcessingMeters() : MicProcessingMeters.Idle;
        return new MetersDto(dict, mon, str, mic, micProcessing);
    }

    public MixerSettings GetSettingsCopy()
    {
        lock (_lock) return SettingsStore.DeepClone(_settings);
    }

    // ---------- commands ----------

    /// <summary>
    /// Atomically updates one input channel (Game..Aux or Mic): display name and/or faders. Null arguments are left unchanged.
    /// An empty name resets the display name. <paramref name="main"/> exists only on Mic.
    /// </summary>
    public void UpdateChannel(ChannelId channel, string? name, FaderChange? main, FaderChange? monitor, FaderChange? stream)
    {
        if (!Channels.IsAppChannel(channel) && channel != ChannelId.Mic)
            throw new ArgumentException($"'{channel}' is not an input channel.");
        if (main is not null && channel != ChannelId.Mic)
            throw new ArgumentException("Only the Mic channel has a main fader.");
        Mutate(s =>
        {
            if (name is not null) SetName(s, channel, name);
            if (channel == ChannelId.Mic)
            {
                Apply(s.Mic.Main, main);
                Apply(s.Mic.Monitor, monitor);
                Apply(s.Mic.Stream, stream);
            }
            else
            {
                Apply(s.Channel(channel).Monitor, monitor);
                Apply(s.Channel(channel).Stream, stream);
            }
        });
    }

    /// <summary>
    /// Atomically edits the mic processing settings (global switch and/or any stage). The result is normalized (clamped to
    /// <see cref="MicProcessingRanges"/>) and applied to the audio thread without glitches.
    /// </summary>
    public void UpdateMicProcessing(Action<MicProcessingSettings> edit) => Mutate(s =>
    {
        edit(s.Mic.Processing);
        s.Mic.Processing.Normalize();
    });

    /// <summary>Atomically updates the master faders and/or the streaming mix's display name. Null arguments are left unchanged.</summary>
    public void UpdateMaster(FaderChange? monitor, FaderChange? stream, string? streamName)
    {
        Mutate(s =>
        {
            Apply(s.Master.Monitor, monitor);
            Apply(s.Master.Stream, stream);
            if (streamName is not null) SetName(s, ChannelId.Stream, streamName);
        });
    }

    private static void Apply(FaderSettings f, FaderChange? change)
    {
        if (change is null) return;
        if (change.Volume is { } v && double.IsFinite(v)) f.Volume = Math.Clamp(v, 0, 100);
        if (change.Muted is { } m) f.Muted = m;
    }

    public const int MaxNameLength = MixerSettings.NameMaxLength;

    private static void SetName(MixerSettings s, ChannelId channel, string name)
    {
        name = name.Trim();
        if (name.Length > MaxNameLength) name = name[..MaxNameLength];
        s.DisplayNames[channel] = name.Length == 0 ? channel.ToString() : name;
    }

    public void SetChatMix(double balance) => SetChatMix(balance, null, null);

    /// <summary>
    /// Sets the balance and/or the ChatMix pair. The pair must be two different app channels (game, chat, media, aux), else ArgumentException.
    /// The engine ramps every gain change linearly across one audio buffer, so a new pair switches without clicks.
    /// </summary>
    public void SetChatMix(double? balance, ChannelId? left, ChannelId? right) => Mutate(s =>
    {
        var l = left ?? s.ChatMixLeft;
        var r = right ?? s.ChatMixRight;
        if (!MixerSettings.IsValidChatMixPair(l, r))
            throw new ArgumentException("ChatMix needs two different channels from game, chat, media and aux.");
        s.ChatMixLeft = l;
        s.ChatMixRight = r;
        if (balance is { } b) s.ChatMix = double.IsFinite(b) ? Math.Clamp(b, -1, 1) : 0;
    });

    public void Rename(ChannelId channel, string name) => Mutate(s => SetName(s, channel, name ?? string.Empty));

    /// <summary>Records the Windows name the app gave a cable line (null = back to the driver's name). Used by <see cref="DeviceNames.DeviceRenameService"/>.</summary>
    public void SetWindowsDeviceName(int line, string? name) => Mutate(s =>
    {
        if (name is null) s.WindowsDeviceNames.Remove(line);
        else s.WindowsDeviceNames[line] = name;
    });

    public void SetReapplyDeviceNames(bool enabled) => Mutate(s => s.ReapplyDeviceNames = enabled);

    public void SetOutputDevice(string id)
    {
        lock (_lock)
        {
            var d = _outputs.FirstOrDefault(e => e.Id == id) ?? throw new KeyNotFoundException($"Unknown or virtual output device '{id}'.");
            _settings.Master.OutputDeviceId = d.Id;
            _settings.Master.OutputDeviceName = d.FriendlyName;
            ResolveDevicesLocked();
        }
        AfterChange();
        _engine.Poke();
    }

    public void SetMicDevice(string id)
    {
        lock (_lock)
        {
            var d = _inputs.FirstOrDefault(e => e.Id == id) ?? throw new KeyNotFoundException($"Unknown or virtual input device '{id}'.");
            _settings.Mic.InputDeviceId = d.Id;
            _settings.Mic.InputDeviceName = d.FriendlyName;
            ResolveDevicesLocked();
        }
        AfterChange();
        _engine.Poke();
    }

    /// <summary>Replaces all settings (e.g. a restored backup). The document is normalized (gaps filled, values clamped).</summary>
    public void ReplaceSettings(MixerSettings settings)
    {
        var copy = SettingsStore.DeepClone(settings);
        lock (_lock)
        {
            _settings = copy;
            _engine.Gains = MixMath.Compute(_settings);
            PushMicProcessing();
            ResolveDevicesLocked();
        }
        PushEq();
        AfterChange();
        _engine.Poke();
    }

    public string SettingsPath => _store.Path;

    private void Mutate(Action<MixerSettings> change)
    {
        lock (_lock)
        {
            change(_settings);
            _engine.Gains = MixMath.Compute(_settings);
            PushMicProcessing();
        }
        AfterChange();
    }

    private void AfterChange()
    {
        _saveTimer.Change(500, Timeout.Infinite);
        Bump();
    }

    private void Bump()
    {
        Interlocked.Increment(ref _version);
        try { Changed?.Invoke(); } catch { }
    }

    public void SaveNow()
    {
        try
        {
            MixerSettings copy;
            lock (_lock) copy = SettingsStore.DeepClone(_settings);
            _store.Save(copy);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saving settings failed");
        }
    }

    // ---------- per-app routing ----------

    public IReadOnlyList<AppDto> ListApps()
    {
        var sessions = _sessions.GetSessions();
        ChannelEndpointMap map;
        Dictionary<string, string> names;
        lock (_lock)
        {
            map = _map;
            names = _allEndpoints.GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().FriendlyName, StringComparer.OrdinalIgnoreCase);
        }
        return sessions.Select(a =>
        {
            var pinned = _router.GetAssignedEndpoint(a.ProcessId);
            var channel = map.ChannelForRenderId(pinned);
            var playing = a.DeviceIds.Select(id => map.ChannelForRenderId(id) is { } c
                    ? new PlayingOnDto(DisplayName(c), c)
                    : new PlayingOnDto(names.GetValueOrDefault(id, id), null))
                .ToList();
            return new AppDto(a.ProcessId, a.ProcessName, a.DisplayName, a.Active, channel,
                pinned, pinned is null ? null : names.GetValueOrDefault(pinned, pinned), playing);
        }).ToList();
    }

    private string DisplayName(ChannelId c)
    {
        lock (_lock) return _settings.DisplayName(c);
    }

    /// <summary>Route an app to a channel (null = back to the Windows default). Persists in Windows for that app.</summary>
    public void AssignApp(uint pid, ChannelId? channel)
    {
        if (channel is { } requested && !Channels.IsAppChannel(requested))
            throw new ArgumentException($"Apps can only be routed to Game, Chat, Media or Aux (got {requested}).");
        var app = _sessions.GetSessions().FirstOrDefault(a => a.ProcessId == pid)
            ?? throw new KeyNotFoundException($"No audio session for process {pid}.");
        ChannelEndpointMap map;
        lock (_lock) map = _map;
        if (channel is { } c)
        {
            _router.Assign(pid, c, map);
            if (!RoutingSimulated) lock (_lock) _settings.AppAssignments[app.ProcessName] = c;
            _logger.LogInformation("Routed {App} ({Pid}) to {Channel}{Mode}", app.ProcessName, pid, c, SimulatedSuffix);
        }
        else
        {
            _router.Reset(pid);
            if (!RoutingSimulated) lock (_lock) _settings.AppAssignments.Remove(app.ProcessName);
            _logger.LogInformation("Reset {App} ({Pid}) to the default device{Mode}", app.ProcessName, pid, SimulatedSuffix);
        }
        AfterChange();
    }

    private string SimulatedSuffix => RoutingSimulated ? " (simulated, Windows unchanged)" : "";

    /// <summary>Clears every per-app device preference in Windows.</summary>
    public void ResetAllApps()
    {
        _router.ResetAll();
        if (!RoutingSimulated) lock (_lock) _settings.AppAssignments.Clear();
        _logger.LogInformation("Cleared all per-app default endpoints{Mode}", SimulatedSuffix);
        AfterChange();
    }

    public void Dispose()
    {
        _engine.Dispose();
        _saveTimer.Dispose();
        SaveNow();
    }
}
