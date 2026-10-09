using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Model;

namespace AudioMixer.Engine.Backends;

/// <summary>Render + capture endpoint pair of one virtual cable assigned to a channel.</summary>
public sealed record ChannelEndpoints(ChannelId Channel, int Line, EndpointInfo? Render, EndpointInfo? Capture)
{
    public bool IsComplete => Render is { IsActive: true } && Capture is { IsActive: true };
}

/// <summary>Result of mapping the six channels to virtual-driver endpoints.</summary>
public sealed class ChannelEndpointMap
{
    public ChannelEndpointMap(string backendName, IReadOnlyDictionary<ChannelId, ChannelEndpoints> channels, IReadOnlyList<string> problems)
    {
        BackendName = backendName;
        Channels = channels;
        Problems = problems;
    }

    public string BackendName { get; }
    public IReadOnlyDictionary<ChannelId, ChannelEndpoints> Channels { get; }
    public IReadOnlyList<string> Problems { get; }

    public ChannelEndpoints? Get(ChannelId id) => Channels.TryGetValue(id, out var c) ? c : null;

    public string? RenderId(ChannelId id) => Get(id)?.Render?.Id;
    public string? CaptureId(ChannelId id) => Get(id)?.Capture?.Id;

    /// <summary>All endpoint IDs owned by the virtual driver (so they can be excluded from real-device pickers).</summary>
    public HashSet<string> AllEndpointIds { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reverse lookup: which channel owns this render endpoint.</summary>
    public ChannelId? ChannelForRenderId(string? endpointId)
    {
        if (endpointId is null) return null;
        foreach (var (k, v) in Channels)
            if (v.Render is not null && string.Equals(v.Render.Id, endpointId, StringComparison.OrdinalIgnoreCase))
                return k;
        return null;
    }

    public static ChannelEndpointMap Empty(string backend, string problem) =>
        new(backend, new Dictionary<ChannelId, ChannelEndpoints>(), new[] { problem });
}

/// <summary>
/// Swappable virtual-audio-driver layer. Maps each channel to a render endpoint and a capture endpoint
/// of the driver in use (VAC today; another driver later).
/// </summary>
public interface IVirtualDriverBackend
{
    string Name { get; }

    /// <summary>True if the endpoint belongs to this driver.</summary>
    bool Owns(EndpointInfo endpoint);

    ChannelEndpointMap Map(IReadOnlyList<EndpointInfo> endpoints);
}
