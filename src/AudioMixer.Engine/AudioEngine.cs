using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Dsp.Mic;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Wasapi;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace AudioMixer.Engine;

/// <summary>Which endpoint each engine stream should be open on. Null = stream not wanted.</summary>
public sealed record EngineTargets(
    IReadOnlyDictionary<ChannelId, string?> Captures, // Game, Chat, Media, Aux (VAC capture), Mic (real mic)
    string? MonitorOutput,                            // real headphones
    string? StreamOutput,                             // VAC Line 6 render
    string? MicOutput);                               // VAC Line 5 render

public interface IEngineTargetProvider
{
    /// <summary>Called on the engine supervisor thread. <paramref name="devicesChanged"/> is true after an endpoint notification.</summary>
    EngineTargets GetTargets(bool devicesChanged);
}

public enum EngineSlot
{
    CaptureGame,
    CaptureChat,
    CaptureMedia,
    CaptureAux,
    CaptureMic,
    OutputMonitor,
    OutputStream,
    OutputMic,
}

/// <param name="FillMs">Render streams: the lowest smoothed ring fill (ms) among the playing sources; null when none plays.</param>
/// <param name="DriftSettled">Render streams: every playing source's drift controller has locked; null when not tracked.</param>
public sealed record SlotStatus(EngineSlot Slot, string? DeviceId, string? DeviceName, string State, string? Error, int SampleRate,
    long Underruns, long DroppedFrames, double Correction, double? FillMs = null, bool? DriftSettled = null);

/// <summary>
/// The audio engine. Five capture sources feed three render outputs:
///   Monitor (headphones) = sum(Game..Aux monitor faders, ChatMix) + mic sidetone, times master monitor
///   Stream  (VAC Line 6) = sum(Game..Aux stream faders) + mic stream, times master stream
///   Mic out (VAC Line 5) = mic times mic level
/// The mic is processed (<see cref="MicChain"/>) on its capture thread before it fans out, so Line 5, sidetone and the
/// streaming mix all get the processed mic. Its "mic" meter stays the raw, unprocessed input.
/// Each source writes into one ring per consumer; each consumer reads through a <see cref="DriftReader"/> (ASRC),
/// so every device can run on its own clock. A supervisor thread (re)opens streams and survives device loss.
/// </summary>
public sealed class AudioEngine : IAudioEngine, IMicProcessingEngine
{
    private const int SourceCount = GainTable.SourceCount;
    private const int RingFrames = 48000; // 1 s headroom; DriftReader keeps actual latency at ~20 ms

    private readonly ILogger _logger;
    private readonly IEngineTargetProvider _targets;
    private readonly Source[] _sources = new Source[SourceCount];
    private readonly Output _monitor;
    private readonly Output _stream;
    private readonly Output _micOut;
    private readonly Dictionary<EngineSlot, WasapiStream?> _streams = new();
    private readonly Dictionary<EngineSlot, (string? id, DateTime at, string? error)> _lastAttempt = new();
    private readonly object _streamLock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _cts = new();
    private Thread? _supervisor;
    private MMDeviceEnumerator? _notifyEnumerator;
    private Notifier? _notifier;
    private volatile bool _devicesChanged = true;
    private volatile GainTable _gains = GainTable.Silent;
    private readonly MicChain _micChain = new();

    public AudioEngine(IEngineTargetProvider targets, ILogger logger)
    {
        _targets = targets;
        _logger = logger;
        for (var i = 0; i < SourceCount; i++) _sources[i] = new Source((ChannelId)i, i == (int)ChannelId.Mic ? _micChain : null);
        _monitor = new Output("monitor", Enumerable.Range(0, SourceCount).Select(i => _sources[i].MonitorRing).ToArray());
        _stream = new Output("stream", Enumerable.Range(0, SourceCount).Select(i => _sources[i].StreamRing).ToArray());
        _micOut = new Output("mic-out", new[] { _sources[(int)ChannelId.Mic].MicOutRing });
    }

    public GainTable Gains
    {
        get => _gains;
        set => _gains = value;
    }

    public void SetChannelEq(ChannelId channel, Settings.EqValues values)
    {
        if (Channels.IsAppChannel(channel)) _sources[(int)channel].Eq?.SetValues(values);
    }

    public void SetMicProcessing(MicChainConfig config) => _micChain.Configure(config);

    public MicProcessingMeters TakeMicProcessingMeters() => _micChain.TakeMeters();

    public string? NoiseSuppressorError => _micChain.NoiseSuppressorError;

    public void Start()
    {
        try
        {
            _notifyEnumerator = new MMDeviceEnumerator();
            _notifier = new Notifier(this);
            _notifyEnumerator.RegisterEndpointNotificationCallback(_notifier);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not register for device notifications; relying on polling.");
        }
        _supervisor = new Thread(SupervisorMain) { IsBackground = true, Name = "engine-supervisor" };
        _supervisor.Start();
    }

    /// <summary>Ask the supervisor to re-read targets now (e.g. after the user picks a device).</summary>
    public void Poke(bool devicesChanged = false)
    {
        if (devicesChanged) _devicesChanged = true;
        _wake.Set();
    }

    /// <summary>Peak levels since the last call. Sources are pre-fader; outputs are post-fader.</summary>
    public (float[] sources, float monitor, float stream, float micOut) TakeMeters()
    {
        var s = new float[SourceCount];
        for (var i = 0; i < SourceCount; i++) s[i] = _sources[i].Meter.Take();
        return (s, _monitor.Meter.Take(), _stream.Meter.Take(), _micOut.Meter.Take());
    }

    public IReadOnlyList<SlotStatus> GetStatus()
    {
        var list = new List<SlotStatus>();
        lock (_streamLock)
        {
            foreach (var slot in Enum.GetValues<EngineSlot>())
            {
                _streams.TryGetValue(slot, out var st);
                _lastAttempt.TryGetValue(slot, out var last);
                var reader = ReaderStats(slot);
                list.Add(new SlotStatus(slot, st?.DeviceId ?? last.id, st?.DeviceName,
                    st?.State.ToString() ?? (last.error is not null ? "Failed" : "Stopped"),
                    st?.Error ?? last.error, st?.SampleRate ?? 0, reader.underruns, reader.dropped, reader.correction, reader.fillMs));
            }
        }
        return list;
    }

    private (long underruns, long dropped, double correction, double? fillMs) ReaderStats(EngineSlot slot)
    {
        var o = slot switch
        {
            EngineSlot.OutputMonitor => _monitor,
            EngineSlot.OutputStream => _stream,
            EngineSlot.OutputMic => _micOut,
            _ => null,
        };
        if (o is null) return (0, 0, 1, null);
        var fills = o.Readers.Where(r => !r.IsStarved && r.FillMs is not null).Select(r => r.FillMs!.Value).ToList();
        return (o.Readers.Sum(r => r.UnderrunEvents), o.Readers.Sum(r => r.DroppedFrames),
            o.Readers.Select(r => r.Correction).DefaultIfEmpty(1).Max(), fills.Count > 0 ? fills.Min() : null);
    }

    private void SupervisorMain()
    {
        var nextStatsLog = DateTime.UtcNow.AddSeconds(30);
        while (!_cts.IsCancellationRequested)
        {
            if (DateTime.UtcNow >= nextStatsLog)
            {
                nextStatsLog = DateTime.UtcNow.AddSeconds(60);
                LogDriftStats();
            }
            try
            {
                var changed = _devicesChanged;
                _devicesChanged = false;
                var targets = _targets.GetTargets(changed);
                Reconcile(targets);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Engine supervisor error");
            }
            _wake.WaitOne(1000);
        }
    }

    /// <summary>Drift/buffer health per output, so long sessions can be diagnosed from the log.</summary>
    private void LogDriftStats()
    {
        foreach (var (slot, o) in new[] { (EngineSlot.OutputMonitor, _monitor), (EngineSlot.OutputStream, _stream), (EngineSlot.OutputMic, _micOut) })
        {
            var parts = o.Readers.Select((r, i) => r.IsStarved ? null
                : $"{(o == _micOut ? "Mic" : ((ChannelId)i).ToString())}:{(r.Correction - 1) * 1e6:+0;-0;0} ppm/u{r.UnderrunEvents}/d{r.DroppedFrames}")
                .Where(p => p is not null).ToList();
            if (parts.Count > 0) _logger.LogInformation("Drift {Slot}: {Stats}", slot, string.Join(" ", parts));
        }
    }

    private void Reconcile(EngineTargets t)
    {
        foreach (var slot in Enum.GetValues<EngineSlot>())
        {
            var wanted = slot switch
            {
                EngineSlot.CaptureGame => t.Captures.GetValueOrDefault(ChannelId.Game),
                EngineSlot.CaptureChat => t.Captures.GetValueOrDefault(ChannelId.Chat),
                EngineSlot.CaptureMedia => t.Captures.GetValueOrDefault(ChannelId.Media),
                EngineSlot.CaptureAux => t.Captures.GetValueOrDefault(ChannelId.Aux),
                EngineSlot.CaptureMic => t.Captures.GetValueOrDefault(ChannelId.Mic),
                EngineSlot.OutputMonitor => t.MonitorOutput,
                EngineSlot.OutputStream => t.StreamOutput,
                EngineSlot.OutputMic => t.MicOutput,
                _ => null,
            };
            ReconcileSlot(slot, wanted);
        }
    }

    private void ReconcileSlot(EngineSlot slot, string? wantedId)
    {
        WasapiStream? existing;
        lock (_streamLock) _streams.TryGetValue(slot, out existing);

        if (existing is not null && wantedId is not null &&
            string.Equals(existing.DeviceId, wantedId, StringComparison.OrdinalIgnoreCase) &&
            existing.State == StreamState.Running)
            return;

        if (existing is not null)
        {
            _logger.LogInformation("{Slot}: closing stream on {Device} ({State})", slot, existing.DeviceName, existing.State);
            var err = existing.State == StreamState.Failed ? existing.Error : null;
            existing.Dispose();
            lock (_streamLock)
            {
                _streams[slot] = null;
                _lastAttempt[slot] = (existing.DeviceId, err is null ? DateTime.MinValue : DateTime.UtcNow, err);
            }
        }

        if (wantedId is null)
        {
            lock (_streamLock) _lastAttempt.Remove(slot);
            return;
        }

        lock (_streamLock)
        {
            // Back off 3 s after a failure on the same device.
            if (_lastAttempt.TryGetValue(slot, out var last) && last.error is not null &&
                string.Equals(last.id, wantedId, StringComparison.OrdinalIgnoreCase) &&
                DateTime.UtcNow - last.at < TimeSpan.FromSeconds(3))
                return;
        }

        var stream = CreateStream(slot, wantedId);
        try
        {
            ResetConsumers(slot);
            stream.Start();
            lock (_streamLock)
            {
                _streams[slot] = stream;
                _lastAttempt[slot] = (wantedId, DateTime.UtcNow, null);
            }
        }
        catch (Exception)
        {
            var err = stream.Error;
            stream.Dispose();
            lock (_streamLock) _lastAttempt[slot] = (wantedId, DateTime.UtcNow, err ?? "Failed to open device");
        }
    }

    private void ResetConsumers(EngineSlot slot)
    {
        switch (slot)
        {
            case EngineSlot.OutputMonitor: _monitor.ResetReaders(); break;
            case EngineSlot.OutputStream: _stream.ResetReaders(); break;
            case EngineSlot.OutputMic: _micOut.ResetReaders(); break;
        }
    }

    private WasapiStream CreateStream(EngineSlot slot, string deviceId)
    {
        switch (slot)
        {
            case EngineSlot.CaptureGame:
            case EngineSlot.CaptureChat:
            case EngineSlot.CaptureMedia:
            case EngineSlot.CaptureAux:
            case EngineSlot.CaptureMic:
                var src = _sources[(int)slot]; // EngineSlot capture order == ChannelId order
                return new WasapiCaptureStream(deviceId, slot.ToString(), src.OnCaptured, _logger);
            case EngineSlot.OutputMonitor:
                return new WasapiRenderStream(deviceId, slot.ToString(), (buf, rate) => _monitor.Fill(buf, rate, _gains, Bus.Monitor), _logger);
            case EngineSlot.OutputStream:
                return new WasapiRenderStream(deviceId, slot.ToString(), (buf, rate) => _stream.Fill(buf, rate, _gains, Bus.Stream), _logger);
            case EngineSlot.OutputMic:
                return new WasapiRenderStream(deviceId, slot.ToString(), (buf, rate) => _micOut.FillMic(buf, rate, _gains), _logger);
            default:
                throw new ArgumentOutOfRangeException(nameof(slot));
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _wake.Set();
        _supervisor?.Join(2000);
        try
        {
            if (_notifier is not null) _notifyEnumerator?.UnregisterEndpointNotificationCallback(_notifier);
        }
        catch { }
        _notifyEnumerator?.Dispose();
        lock (_streamLock)
        {
            foreach (var s in _streams.Values) s?.Dispose();
            _streams.Clear();
        }
        _micChain.Dispose(); // after the capture stream is gone, so the native denoiser state is not in use
    }

    /// <summary>One capture source: fans its audio out to one ring per consumer.</summary>
    private sealed class Source
    {
        private readonly MicChain? _chain;
        private float[] _processed = new float[8192 * 2];

        public Source(ChannelId id, MicChain? chain)
        {
            Id = id;
            _chain = chain;
            MonitorRing = new AudioRing(RingFrames);
            StreamRing = new AudioRing(RingFrames);
            MicOutRing = new AudioRing(RingFrames);
            if (Channels.IsAppChannel(id)) Eq = new EqProcessor();
        }

        public ChannelId Id { get; }
        /// <summary>Per-channel EQ (app channels only). Runs before the monitor/stream rings, so both mixes hear it.</summary>
        public EqProcessor? Eq { get; }
        private float[] _eqBuf = new float[8192];
        public AudioRing MonitorRing { get; }
        public AudioRing StreamRing { get; }
        public AudioRing MicOutRing { get; }
        public PeakMeter Meter { get; } = new();

        public void OnCaptured(ReadOnlySpan<float> stereo, int rate)
        {
            Meter.Push(stereo); // raw input level, before the EQ / mic processing
            if (Eq is not null)
            {
                if (_eqBuf.Length < stereo.Length) _eqBuf = new float[stereo.Length * 2]; // rare: only when the device period grows
                var eqd = _eqBuf.AsSpan(0, stereo.Length);
                stereo.CopyTo(eqd);
                Eq.Prepare(rate, 2); // no-op unless the rate changed
                Eq.Process(eqd);
                stereo = eqd;
            }
            if (_chain is not null)
            {
                if (_processed.Length < stereo.Length) _processed = new float[stereo.Length * 2]; // only for unusually large device buffers
                var buf = _processed.AsSpan(0, stereo.Length);
                stereo.CopyTo(buf);
                _chain.Process(buf, rate);
                stereo = buf;
            }
            MonitorRing.SampleRate = rate;
            StreamRing.SampleRate = rate;
            MonitorRing.Write(stereo);
            StreamRing.Write(stereo);
            if (Id == ChannelId.Mic)
            {
                MicOutRing.SampleRate = rate;
                MicOutRing.Write(stereo);
            }
        }
    }

    /// <summary>One render output: a set of drift-compensated readers plus gain ramp state.</summary>
    private sealed class Output
    {
        private readonly float[] _prevGain;
        private float _prevMaster;
        private float[] _tmp = new float[8192];

        public Output(string name, AudioRing[] rings)
        {
            Name = name;
            Readers = rings.Select(r => new DriftReader(r)).ToArray();
            _prevGain = new float[rings.Length];
        }

        public string Name { get; }
        public DriftReader[] Readers { get; }
        public PeakMeter Meter { get; } = new();

        public void ResetReaders()
        {
            foreach (var r in Readers) r.Reset();
        }

        public void Fill(Span<float> buf, int rate, GainTable g, Bus bus)
        {
            buf.Clear();
            if (_tmp.Length < buf.Length) _tmp = new float[buf.Length * 2];
            var tmp = _tmp.AsSpan(0, buf.Length);
            for (var i = 0; i < Readers.Length; i++)
            {
                // Always read, even at zero gain, so the ring stays drained and in sync.
                Readers[i].Read(tmp, rate);
                var target = g.Source((ChannelId)i, bus);
                SampleConverter.MixRamp(tmp, buf, _prevGain[i], target);
                _prevGain[i] = target;
            }
            var master = g.Master(bus);
            SampleConverter.ApplyRampAndClip(buf, _prevMaster, master);
            _prevMaster = master;
            Meter.Push(buf);
        }

        public void FillMic(Span<float> buf, int rate, GainTable g)
        {
            Readers[0].Read(buf, rate);
            SampleConverter.ApplyRampAndClip(buf, _prevMaster, g.MicOut);
            _prevMaster = g.MicOut;
            Meter.Push(buf);
        }
    }

    /// <summary>IMMNotificationClient: callbacks must return fast, so only set a flag.</summary>
    private sealed class Notifier : IMMNotificationClient
    {
        private readonly AudioEngine _engine;
        public Notifier(AudioEngine engine) => _engine = engine;
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => _engine.Poke(true);
        public void OnDeviceAdded(string pwstrDeviceId) => _engine.Poke(true);
        public void OnDeviceRemoved(string deviceId) => _engine.Poke(true);
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) => _engine.Poke(true);
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
