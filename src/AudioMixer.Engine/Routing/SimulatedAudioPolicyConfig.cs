namespace AudioMixer.Engine.Routing;

/// <summary>
/// In-memory stand-in for the per-app default endpoint store. Used when routing is simulated (--fake-routing, implied by
/// --no-audio): assignments are kept in this process only and reported back through sessions, and nothing ever reaches
/// IAudioPolicyConfig, so a dev instance cannot move a real app (browser, game, Discord) to another device.
/// Starts empty: it does not read the real Windows preferences either, so every app shows as unrouted until it is routed here.
/// </summary>
public sealed class SimulatedAudioPolicyConfig : IAudioPolicyConfig
{
    private readonly object _lock = new();
    private readonly Dictionary<(uint Pid, AudioFlow Flow, AudioRole Role), string> _store = new();

    public void SetPersistedDefaultAudioEndpoint(uint processId, AudioFlow flow, AudioRole role, string? deviceInterfaceId)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(deviceInterfaceId)) _store.Remove((processId, flow, role));
            else _store[(processId, flow, role)] = deviceInterfaceId;
        }
    }

    public string? GetPersistedDefaultAudioEndpoint(uint processId, AudioFlow flow, AudioRole role)
    {
        lock (_lock) return _store.GetValueOrDefault((processId, flow, role));
    }

    public void ClearAllPersistedApplicationDefaultEndpoints()
    {
        lock (_lock) _store.Clear();
    }

    /// <summary>Number of stored (process, flow, role) entries. For tests.</summary>
    public int Count
    {
        get { lock (_lock) return _store.Count; }
    }
}
