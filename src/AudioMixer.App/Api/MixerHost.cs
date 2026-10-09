using AudioMixer.Engine;

namespace AudioMixer.App.Api;

/// <summary>Starts the mixer and runs the background pumps: meters (~25 Hz, only with meter subscribers) and engine status (1 Hz). App sessions are polled by <see cref="StateTracker"/> only while a WebSocket client is subscribed.</summary>
public sealed class MixerHost : BackgroundService
{
    public const int MeterRateHz = 25;

    private readonly MixerService _service;
    private readonly StateTracker _tracker;
    private readonly ILogger<MixerHost> _logger;

    public MixerHost(MixerService service, StateTracker tracker, ILogger<MixerHost> logger)
    {
        _service = service;
        _tracker = tracker;
        _logger = logger;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _service.Start();
        _tracker.Start();
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _tracker.CloseSubscribers(); // runs before the web server stops, so open WebSockets end promptly
    }

    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.WhenAll(
            Loop(TimeSpan.FromMilliseconds(1000.0 / MeterRateHz), PumpMeters, ct),
            Loop(TimeSpan.FromSeconds(1), () => _tracker.Publish(), ct));

    private bool _lastSilent;

    private void PumpMeters()
    {
        if (!_tracker.HasMeterSubscribers) return;
        var m = ApiMapper.Meters(_service.GetMeters());
        var silent = m is { Game: 0, Chat: 0, Media: 0, Aux: 0, Mic: 0, MicOut: 0, Monitoring: 0, Streaming: 0 };
        if (silent && _lastSilent) return; // one all-zero frame marks the drop to silence, then nothing until audio returns
        _lastSilent = silent;
        _tracker.BroadcastMeters(m);
    }

    private async Task Loop(TimeSpan period, Action tick, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(period);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { tick(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Background update failed"); }
            }
        }
        catch (OperationCanceledException) { }
    }
}
