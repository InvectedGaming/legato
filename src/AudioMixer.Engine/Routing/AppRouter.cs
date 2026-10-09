using AudioMixer.Engine.Backends;
using AudioMixer.Engine.Model;

namespace AudioMixer.Engine.Routing;

/// <summary>Assigns processes to channels by setting their per-app default render endpoint to the channel's cable.</summary>
public sealed class AppRouter
{
    private readonly IAudioPolicyConfig _policy;

    public AppRouter(IAudioPolicyConfig policy)
    {
        _policy = policy;
    }

    /// <summary>Routes the process's console + multimedia render output to the channel's render endpoint.</summary>
    public void Assign(uint processId, ChannelId channel, ChannelEndpointMap map)
    {
        if (!Channels.IsAppChannel(channel))
            throw new ArgumentException($"Apps can only be routed to Game, Chat, Media or Aux (got {channel}).", nameof(channel));
        var render = map.RenderId(channel)
            ?? throw new InvalidOperationException($"No render endpoint mapped for {channel}.");
        var id = DeviceIdFormat.Pack(render, AudioFlow.Render);
        _policy.SetPersistedDefaultAudioEndpoint(processId, AudioFlow.Render, AudioRole.Console, id);
        _policy.SetPersistedDefaultAudioEndpoint(processId, AudioFlow.Render, AudioRole.Multimedia, id);
    }

    /// <summary>Puts the process back on the Windows default output.</summary>
    public void Reset(uint processId)
    {
        _policy.SetPersistedDefaultAudioEndpoint(processId, AudioFlow.Render, AudioRole.Console, null);
        _policy.SetPersistedDefaultAudioEndpoint(processId, AudioFlow.Render, AudioRole.Multimedia, null);
    }

    /// <summary>Clears every app's per-app device preference (including ones set outside this mixer).</summary>
    public void ResetAll() => _policy.ClearAllPersistedApplicationDefaultEndpoints();

    /// <summary>The endpoint ID the process is pinned to, or null if it follows the default.</summary>
    public string? GetAssignedEndpoint(uint processId)
    {
        try
        {
            return DeviceIdFormat.Unpack(_policy.GetPersistedDefaultAudioEndpoint(processId, AudioFlow.Render, AudioRole.Multimedia))
                ?? DeviceIdFormat.Unpack(_policy.GetPersistedDefaultAudioEndpoint(processId, AudioFlow.Render, AudioRole.Console));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Which mixer channel the process is pinned to, or null.</summary>
    public ChannelId? GetChannel(uint processId, ChannelEndpointMap map) => map.ChannelForRenderId(GetAssignedEndpoint(processId));
}
