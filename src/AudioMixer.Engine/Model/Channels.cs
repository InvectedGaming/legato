namespace AudioMixer.Engine.Model;

/// <summary>The six mixer channels. Game..Aux are app-facing inputs, Mic is the processed microphone, Stream is the streaming mix.</summary>
public enum ChannelId
{
    Game,
    Chat,
    Media,
    Aux,
    Mic,
    Stream,
}

/// <summary>The two output mixes every input feeds.</summary>
public enum Bus
{
    Monitor,
    Stream,
}

public static class Channels
{
    /// <summary>Channels that apps can be routed to; each has a Monitor and a Stream fader.</summary>
    public static readonly IReadOnlyList<ChannelId> AppChannels = new[] { ChannelId.Game, ChannelId.Chat, ChannelId.Media, ChannelId.Aux };

    public static readonly IReadOnlyList<ChannelId> All = Enum.GetValues<ChannelId>();

    public static bool IsAppChannel(ChannelId id) => id is ChannelId.Game or ChannelId.Chat or ChannelId.Media or ChannelId.Aux;
}
