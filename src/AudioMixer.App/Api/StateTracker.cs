using System.Text.Json;
using System.Threading.Channels;
using AudioMixer.Engine;

namespace AudioMixer.App.Api;

/// <summary>
/// Owns the published v1 state and its version. Every change is diffed per section; each changed section becomes one
/// delta event that increments the version by exactly 1, so a client that sees a gap knows it missed something.
/// Subscribers (WebSocket connections) get the snapshot and all later events in order, with no gap between them.
/// </summary>
public sealed class StateTracker : IDisposable
{
    private const int QueueCapacity = 512;
    private const int MeterBacklogLimit = 4;

    private readonly MixerService _service;
    private readonly ILogger<StateTracker> _logger;
    private readonly object _lock = new();
    private readonly List<Subscriber> _subscribers = new();
    private readonly Dictionary<string, string> _sections = new();
    private readonly DateTime _startedAt = DateTime.UtcNow;
    private IReadOnlyList<AppDto> _apps = Array.Empty<AppDto>();
    private State? _state;
    private long _version;
    private bool _started;

    private readonly TimeSpan _pollInterval;
    private CancellationTokenSource? _poll;

    private readonly AudioMixer.Engine.DeviceNames.DeviceRenameService _rename;

    public StateTracker(MixerService service, AudioMixer.Engine.DeviceNames.DeviceRenameService rename, ILogger<StateTracker> logger,
        Microsoft.Extensions.Options.IOptions<MixerHostOptions> options)
    {
        _service = service;
        _rename = rename;
        _logger = logger;
        _pollInterval = TimeSpan.FromMilliseconds(Math.Max(10, options.Value.SessionPollMs));
    }

    /// <summary>True while the periodic app-session poll runs (only while at least one WebSocket client is subscribed).</summary>
    public bool SessionPollingActive { get { lock (_lock) return _poll is not null; } }

    private void StartPollLocked()
    {
        if (_poll is not null) return;
        var cts = _poll = new CancellationTokenSource();
        _ = PollLoop(cts.Token);
    }

    private void StopPollLocked()
    {
        _poll?.Cancel();
        _poll = null;
    }

    private async Task PollLoop(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_pollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { RefreshSessions(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Session refresh failed"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    public long Version { get { lock (_lock) return _version; } }

    public TimeSpan Uptime => DateTime.UtcNow - _startedAt;

    public void Start()
    {
        lock (_lock)
        {
            if (_started) return;
            _started = true;
        }
        _service.Changed += OnChanged;
        _rename.Changed += OnChanged;
        RefreshSessions();
    }

    private void OnChanged()
    {
        try { Publish(); }
        catch (Exception ex) { _logger.LogError(ex, "Publishing state failed"); }
    }

    /// <summary>Current published state (consistent with <see cref="State.Version"/>).</summary>
    public State Current
    {
        get
        {
            lock (_lock) return _state ?? PublishLocked();
        }
    }

    /// <summary>Re-reads app sessions (slow: enumerates Windows audio sessions) and publishes.</summary>
    public State RefreshSessions()
    {
        var apps = _service.ListApps();
        lock (_lock)
        {
            _apps = apps;
            return PublishLocked();
        }
    }

    /// <summary>Re-reads mixer state, emits delta events for changed sections and returns the new state.</summary>
    public State Publish()
    {
        lock (_lock) return PublishLocked();
    }

    private State PublishLocked()
    {
        var raw = _service.GetState();
        var channels = ApiMapper.Channels(raw);
        var master = ApiMapper.Master(raw);
        var chatMix = ApiMapper.ChatMix(raw);
        var devices = ApiMapper.Devices(raw);
        var sessions = _apps.Select(ApiMapper.Session).ToList();
        var engine = ApiMapper.Engine(raw);
        var eq = EqMapper.ChannelEqs(_service.GetEq());
        var presets = EqMapper.Presets(_service.GetPresets());
        var micProcessing = MicProcessingMapper.Map(raw);
        var deviceNames = DeviceRenameApi.Map(_rename.GetNames());

        var events = new List<(string type, object data)>();
        foreach (var c in channels) Diff("channel:" + ApiMapper.WireName(c.Id), ApiEvents.ChannelUpdated, c);
        Diff("master", ApiEvents.MasterUpdated, master);
        Diff("chatmix", ApiEvents.ChatMixUpdated, chatMix);
        Diff("devices", ApiEvents.DevicesChanged, devices);
        Diff("sessions", ApiEvents.SessionsChanged, sessions);
        Diff("engine", ApiEvents.EngineStatus, engine);
        foreach (var e in eq) Diff("eq:" + ApiMapper.WireName(e.Channel), ApiEvents.EqUpdated, e);
        Diff("presets", ApiEvents.PresetsChanged, presets);
        Diff("micProcessing", ApiEvents.MicProcessingUpdated, micProcessing);
        Diff("deviceNames", ApiEvents.DevicesRenamed, deviceNames);

        var first = _state is null;
        if (first) events.Clear(); // the first publish is the baseline, not a change
        foreach (var (type, data) in events)
        {
            _version++;
            Broadcast(ApiJson.Serialize(new ApiEvent(type, _version, data)), isMeter: false);
        }
        _state = new State(_version, channels, master, chatMix, devices, sessions, engine, eq, presets, micProcessing, deviceNames);
        return _state;

        void Diff(string key, string type, object data)
        {
            var json = JsonSerializer.Serialize(data, ApiJson.Options);
            if (_sections.TryGetValue(key, out var old) && old == json) return;
            _sections[key] = json;
            events.Add((type, data));
        }
    }

    public Health Health()
    {
        var s = Current;
        return new Health(s.Engine.Status, s.Version, s.Engine.Backend, s.Engine.Problems,
            s.Engine.Streams.Count(x => x.State == StreamState.Running),
            s.Engine.Streams.Count(x => x.State == StreamState.Failed),
            (long)Uptime.TotalSeconds);
    }

    // ---------- subscribers ----------

    public bool HasMeterSubscribers
    {
        get { lock (_lock) return _subscribers.Any(s => s.WantsMeters); }
    }

    /// <summary>Registers a subscriber. Its queue starts with a snapshot of the current state.</summary>
    public Subscriber Subscribe(bool meters)
    {
        lock (_lock)
        {
            var state = _state ?? PublishLocked();
            var sub = new Subscriber(meters);
            sub.Queue.Writer.TryWrite(ApiJson.Serialize(new ApiEvent(ApiEvents.Snapshot, state.Version, state)));
            _subscribers.Add(sub);
            StartPollLocked();
            return sub;
        }
    }

    public void Unsubscribe(Subscriber sub)
    {
        lock (_lock)
        {
            _subscribers.Remove(sub);
            if (_subscribers.Count == 0) StopPollLocked();
        }
        sub.Queue.Writer.TryComplete();
    }

    /// <summary>Sends a meter frame to subscribers that want meters and are keeping up.</summary>
    public void BroadcastMeters(Meters meters)
    {
        lock (_lock)
        {
            if (_subscribers.Count == 0) return;
            Broadcast(ApiJson.Serialize(new ApiEvent(ApiEvents.Meters, _version, meters)), isMeter: true);
        }
    }

    private void Broadcast(string frame, bool isMeter)
    {
        for (var i = _subscribers.Count - 1; i >= 0; i--)
        {
            var sub = _subscribers[i];
            if (isMeter)
            {
                // Meters are disposable: skip them for slow clients instead of growing the queue.
                if (!sub.WantsMeters || sub.Queue.Reader.Count >= MeterBacklogLimit) continue;
                sub.Queue.Writer.TryWrite(frame);
                continue;
            }
            if (!sub.Queue.Writer.TryWrite(frame))
            {
                // A state event cannot be dropped silently: close the client so it reconnects and gets a fresh snapshot.
                _subscribers.RemoveAt(i);
                if (_subscribers.Count == 0) StopPollLocked();
                sub.Queue.Writer.TryComplete(new SubscriberOverflowException());
            }
        }
    }

    /// <summary>Ends every event stream (clients see close code 1001 and reconnect later).</summary>
    public void CloseSubscribers()
    {
        lock (_lock)
        {
            foreach (var s in _subscribers) s.Queue.Writer.TryComplete();
            _subscribers.Clear();
            StopPollLocked();
        }
    }

    public void Dispose()
    {
        _service.Changed -= OnChanged;
        _rename.Changed -= OnChanged;
        CloseSubscribers();
    }

    public sealed class Subscriber
    {
        public Subscriber(bool wantsMeters)
        {
            WantsMeters = wantsMeters;
            Queue = System.Threading.Channels.Channel.CreateBounded<string>(new BoundedChannelOptions(QueueCapacity)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
        }

        public bool WantsMeters { get; }
        public Channel<string> Queue { get; }
    }
}

public sealed class SubscriberOverflowException() : Exception("Event queue overflow; reconnect to resync.");
