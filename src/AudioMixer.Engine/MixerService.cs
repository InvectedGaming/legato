using AudioMixer.Engine.Backends;
using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Routing;
using AudioMixer.Engine.Settings;
using Microsoft.Extensions.Logging;

namespace AudioMixer.Engine;

public sealed record FaderDto(double Volume, bool Muted);
public sealed record DeviceDto(string Id, string Name);
public sealed record ChannelDto(
    ChannelId Id, string Name, int? Line, string? RenderEndpoint, string? CaptureEndpoint, bool Mapped,
    FaderDto? Monitor, FaderDto? Stream);
public sealed record MicDto(string Name, int? Line, string? RenderEndpoint, bool Mapped, DeviceDto? InputDevice,
    FaderDto Main, FaderDto Monitor, FaderDto Stream);
public sealed record MasterDto(FaderDto Monitor, FaderDto Stream, DeviceDto? OutputDevice, string StreamName, int? StreamLine,
    string? StreamEndpoint, bool StreamMapped);
public sealed record MixerStateDto(
    long Version, string Backend, IReadOnlyList<string> Problems, IReadOnlyList<ChannelDto> Channels, MicDto Mic, MasterDto Master,
    double ChatMix, IReadOnlyList<DeviceDto> Outputs, IReadOnlyList<DeviceDto> Inputs, IReadOnlyList<SlotStatus> Engine,
    string SettingsPath);
public sealed record MetersDto(IReadOnlyDictionary<ChannelId, float> Sources, float Monitor, float Stream, float MicOut);
public sealed record AppDto(uint Pid, string ProcessName, string DisplayName, bool Active, ChannelId? Channel,
    string? PinnedEndpoint, IReadOnlyList<string> PlayingOn);

/// <summary>
/// Facade between the engine and any UI. All UI layers (the throwaway web UI today) talk only to this class.
/// Thread-safe.
/// </summary>
public sealed class MixerService : IEngineTargetProvider, IDisposable
{
    private readonly SettingsStore _store;
    private readonly IEndpointProvider _endpoints;
    private readonly IVirtualDriverBackend _backend;
    private readonly ISessionProvider _sessions;
    private readonly AppRouter _router;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly Timer _saveTimer;
    private readonly AudioEngine _engine;
    private MixerSettings _settings;
    private IReadOnlyList<EndpointInfo> _allEndpoints = Array.Empty<EndpointInfo>();
    private ChannelEndpointMap _map;
    private List<EndpointInfo> _outputs = new();
    private List<EndpointInfo> _inputs = new();
    private EndpointInfo? _monitorDevice;
    private EndpointInfo? _micDevice;
    private long _version;

    public MixerService(SettingsStore store, IEndpointProvider endpoints, IVirtualDriverBackend backend,
        ISessionProvider sessions, IAudioPolicyConfig policy, ILogger logger)
    {
        _store = store;
        _endpoints = endpoints;
        _backend = backend;
        _sessions = sessions;
        _router = new AppRouter(policy);
        _logger = logger;
        _settings = store.Load();
        _map = ChannelEndpointMap.Empty(backend.Name, "Not enumerated yet.");
        _saveTimer = new Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
        _engine = new AudioEngine(this, logger);
        _engine.Gains = MixMath.Compute(_settings);
    }

    /// <summary>Raised (on any thread) after settings or devices change.</summary>
    public event Action? Changed;

    public long Version => Interlocked.Read(ref _version);

    public void Start()
    {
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
        lock (_lock)
        {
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
            DefaultIfReal(EndpointFlow.Render));
        _micDevice = DeviceResolver.Resolve(_inputs, _settings.Mic.InputDeviceId, _settings.Mic.InputDeviceName,
            DefaultIfReal(EndpointFlow.Capture));
    }

    private string? DefaultIfReal(EndpointFlow flow)
    {
        var id = _endpoints.GetDefaultEndpointId(flow);
        return id is not null && !_map.AllEndpointIds.Contains(id) ? id : null;
    }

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
                return new ChannelDto(c, s.DisplayName(c), m?.Line, m?.Render?.FriendlyName, m?.Capture?.FriendlyName,
                    m?.IsComplete ?? false, F(cs.Monitor), F(cs.Stream));
            }).ToList();
            var micMap = _map.Get(ChannelId.Mic);
            var mic = new MicDto(s.DisplayName(ChannelId.Mic), micMap?.Line, micMap?.Render?.FriendlyName,
                micMap?.Render is { IsActive: true }, Dev(_micDevice), F(s.Mic.Main), F(s.Mic.Monitor), F(s.Mic.Stream));
            var strMap = _map.Get(ChannelId.Stream);
            var master = new MasterDto(F(s.Master.Monitor), F(s.Master.Stream), Dev(_monitorDevice), s.DisplayName(ChannelId.Stream),
                strMap?.Line, strMap?.Render?.FriendlyName, strMap?.Render is { IsActive: true });
            return new MixerStateDto(Version, _map.BackendName, _map.Problems, channels, mic, master, s.ChatMix,
                _outputs.Select(e => Dev(e)!).ToList(), _inputs.Select(e => Dev(e)!).ToList(), _engine.GetStatus(), _store.Path);
        }
    }

    private static DeviceDto? Dev(EndpointInfo? e) => e is null ? null : new DeviceDto(e.Id, e.FriendlyName);

    public MetersDto GetMeters()
    {
        var (src, mon, str, mic) = _engine.TakeMeters();
        var dict = new Dictionary<ChannelId, float>();
        for (var i = 0; i < src.Length; i++) dict[(ChannelId)i] = src[i];
        return new MetersDto(dict, mon, str, mic);
    }

    public MixerSettings GetSettingsCopy()
    {
        lock (_lock) return SettingsStore.DeepClone(_settings);
    }

    // ---------- commands ----------

    /// <summary>Set a fader. channel = Game..Aux (bus Monitor/Stream), Mic (bus Monitor/Stream, or main when bus is null), Stream = master.</summary>
    public void SetFader(string target, string? bus, double? volume, bool? muted)
    {
        Mutate(s =>
        {
            var f = ResolveFader(s, target, bus);
            if (volume is { } v && double.IsFinite(v)) f.Volume = Math.Clamp(v, 0, 100);
            if (muted is { } m) f.Muted = m;
        });
    }

    private static FaderSettings ResolveFader(MixerSettings s, string target, string? bus)
    {
        var b = (bus ?? "main").ToLowerInvariant();
        switch (target.ToLowerInvariant())
        {
            case "master":
                return b switch
                {
                    "monitor" => s.Master.Monitor,
                    "stream" => s.Master.Stream,
                    _ => throw new ArgumentException($"Unknown master bus '{bus}'."),
                };
            case "mic":
                return b switch
                {
                    "main" => s.Mic.Main,
                    "monitor" => s.Mic.Monitor,
                    "stream" => s.Mic.Stream,
                    _ => throw new ArgumentException($"Unknown mic bus '{bus}'."),
                };
        }
        if (!Enum.TryParse<ChannelId>(target, true, out var ch) || !Channels.IsAppChannel(ch))
            throw new ArgumentException($"Unknown fader target '{target}'.");
        return b switch
        {
            "monitor" => s.Channel(ch).Monitor,
            "stream" => s.Channel(ch).Stream,
            _ => throw new ArgumentException($"Unknown bus '{bus}'."),
        };
    }

    public void SetChatMix(double balance) => Mutate(s => s.ChatMix = double.IsFinite(balance) ? Math.Clamp(balance, -1, 1) : 0);

    public void Rename(ChannelId channel, string name)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length > 40) name = name[..40];
        Mutate(s => s.DisplayNames[channel] = name.Length == 0 ? channel.ToString() : name);
    }

    public void SetOutputDevice(string id)
    {
        lock (_lock)
        {
            var d = _outputs.FirstOrDefault(e => e.Id == id) ?? throw new ArgumentException("Unknown or virtual output device.");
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
            var d = _inputs.FirstOrDefault(e => e.Id == id) ?? throw new ArgumentException("Unknown or virtual input device.");
            _settings.Mic.InputDeviceId = d.Id;
            _settings.Mic.InputDeviceName = d.FriendlyName;
            ResolveDevicesLocked();
        }
        AfterChange();
        _engine.Poke();
    }

    private void Mutate(Action<MixerSettings> change)
    {
        lock (_lock)
        {
            change(_settings);
            _engine.Gains = MixMath.Compute(_settings);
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
                    ? DisplayName(c)
                    : names.GetValueOrDefault(id, id))
                .ToList();
            return new AppDto(a.ProcessId, a.ProcessName, a.DisplayName, a.Active, channel,
                pinned is null ? null : names.GetValueOrDefault(pinned, pinned), playing);
        }).ToList();
    }

    private string DisplayName(ChannelId c)
    {
        lock (_lock) return _settings.DisplayName(c);
    }

    /// <summary>Route an app to a channel (null = back to the Windows default). Persists in Windows for that app.</summary>
    public void AssignApp(uint pid, ChannelId? channel)
    {
        var app = _sessions.GetSessions().FirstOrDefault(a => a.ProcessId == pid)
            ?? throw new ArgumentException($"No audio session for process {pid}.");
        ChannelEndpointMap map;
        lock (_lock) map = _map;
        if (channel is { } c)
        {
            _router.Assign(pid, c, map);
            lock (_lock) _settings.AppAssignments[app.ProcessName] = c;
            _logger.LogInformation("Routed {App} ({Pid}) to {Channel}", app.ProcessName, pid, c);
        }
        else
        {
            _router.Reset(pid);
            lock (_lock) _settings.AppAssignments.Remove(app.ProcessName);
            _logger.LogInformation("Reset {App} ({Pid}) to the default device", app.ProcessName, pid);
        }
        AfterChange();
    }

    /// <summary>Clears every per-app device preference in Windows.</summary>
    public void ResetAllApps()
    {
        _router.ResetAll();
        lock (_lock) _settings.AppAssignments.Clear();
        _logger.LogInformation("Cleared all per-app default endpoints");
        AfterChange();
    }

    public void Dispose()
    {
        _engine.Dispose();
        _saveTimer.Dispose();
        SaveNow();
    }
}
