using AudioMixer.Engine;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;
using ModelChannels = AudioMixer.Engine.Model.Channels;

namespace AudioMixer.App.Api;

/// <summary>Engine DTOs to the v1 contract. All derived values (dB, levels, ppm, health, labels) are computed here, never in a UI.</summary>
public static class ApiMapper
{
    public const string ApiVersion = "1.0.0";

    public static ApiChannelId ToApi(ChannelId c) => c switch
    {
        ChannelId.Game => ApiChannelId.Game,
        ChannelId.Chat => ApiChannelId.Chat,
        ChannelId.Media => ApiChannelId.Media,
        ChannelId.Aux => ApiChannelId.Aux,
        ChannelId.Mic => ApiChannelId.Mic,
        _ => throw new ArgumentOutOfRangeException(nameof(c), c, "Not an input channel."),
    };

    public static ChannelId ToEngine(ApiChannelId c) => c switch
    {
        ApiChannelId.Game => ChannelId.Game,
        ApiChannelId.Chat => ChannelId.Chat,
        ApiChannelId.Media => ChannelId.Media,
        ApiChannelId.Aux => ChannelId.Aux,
        ApiChannelId.Mic => ChannelId.Mic,
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    /// <summary>Wire id ("game") to channel. Exact, lower-case match only.</summary>
    public static bool TryParseChannel(string? id, out ApiChannelId channel)
    {
        foreach (var c in Enum.GetValues<ApiChannelId>())
        {
            if (string.Equals(WireName(c), id, StringComparison.Ordinal))
            {
                channel = c;
                return true;
            }
        }
        channel = default;
        return false;
    }

    public static string WireName<T>(T value) where T : struct, Enum
    {
        var s = value.ToString();
        return char.ToLowerInvariant(s[0]) + s[1..];
    }

    private static Fader F(FaderDto f) => new(f.Volume, f.Muted, MeterScale.GainToDb(MixMath.FaderToGain(f.Volume)));

    private static VirtualDevice V(VirtualLineDto v, bool appsRecord) =>
        new(v.Line, v.RenderEndpoint, v.CaptureEndpoint, appsRecord ? v.CaptureEndpoint : v.RenderEndpoint, v.Mapped);

    private static Device D(DeviceDto d, string? selectedId) =>
        new(d.Id, d.Name, d.IsDefault, string.Equals(d.Id, selectedId, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<Channel> Channels(MixerStateDto s)
    {
        var g = s.Gains;
        EffectiveGain Eff(ChannelId c) => new(MeterScale.GainToDb(g.Total(c, Bus.Monitor)), MeterScale.GainToDb(g.Total(c, Bus.Stream)));
        var list = s.Channels.Select(c => new Channel(ToApi(c.Id), c.Name, c.Id.ToString(), ChannelKind.Playback, true,
            null, F(c.Monitor), F(c.Stream), Eff(c.Id), V(c.Virtual, appsRecord: false))).ToList();
        var m = s.Mic;
        list.Add(new Channel(ApiChannelId.Mic, m.Name, ChannelId.Mic.ToString(), ChannelKind.Microphone, false,
            F(m.Main), F(m.Monitor), F(m.Stream), Eff(ChannelId.Mic), V(m.Virtual, appsRecord: true)));
        return list;
    }

    public static Master Master(MixerStateDto s)
    {
        var m = s.Master;
        var outId = m.OutputDevice?.Id;
        return new Master(
            new MasterMix(MixId.Monitoring, "Monitoring", "Monitoring", false, F(m.Monitor),
                m.OutputDevice is null ? null : D(m.OutputDevice, outId), null),
            new MasterMix(MixId.Streaming, m.StreamName, ChannelId.Stream.ToString() /* the name an empty rename restores */, true, F(m.Stream), null, V(m.StreamVirtual, appsRecord: true)));
    }

    public static ChatMix ChatMix(MixerStateDto s)
    {
        var (left, right) = MixMath.ChatMix(s.ChatMix);
        double Level(ChannelId c) => Math.Round((c == s.ChatMixLeft ? left : c == s.ChatMixRight ? right : 1f) * 100, 1);
        return new ChatMix(s.ChatMix, ToApi(s.ChatMixLeft), ToApi(s.ChatMixRight), Level(s.ChatMixLeft), Level(s.ChatMixRight),
            Level(ChannelId.Game), Level(ChannelId.Chat));
    }

    public static Devices Devices(MixerStateDto s)
    {
        var outId = s.Master.OutputDevice?.Id;
        var inId = s.Mic.InputDevice?.Id;
        return new Devices(s.Outputs.Select(d => D(d, outId)).ToList(), s.Inputs.Select(d => D(d, inId)).ToList(), outId, inId);
    }

    public static AppSession Session(AppDto a)
    {
        var route = a.Channel is not null ? SessionRoute.Channel : a.PinnedEndpointId is not null ? SessionRoute.OtherDevice : SessionRoute.Default;
        ApiChannelId? ch = a.Channel is { } c && ModelChannels.IsAppChannel(c) ? ToApi(c) : null;
        return new AppSession(a.Pid, a.ProcessName, a.DisplayName, a.Active, route, ch,
            route == SessionRoute.OtherDevice ? a.PinnedEndpointName : null,
            a.PlayingOn.Select(p => new PlayingOn(p.Name, p.Channel is { } pc && pc != ChannelId.Stream ? ToApi(pc) : null)).ToList());
    }

    public static EngineStatus Engine(MixerStateDto s)
    {
        var streams = s.Engine.Select(Stream).ToList();
        var problems = s.Problems.Concat(streams.Where(x => x.Error is not null).Select(x => $"{x.Id}: {x.Error}")).ToList();
        var outputsRunning = streams.Count(x => x.Direction == StreamDirection.Render && x.State == StreamState.Running);
        var status = outputsRunning == 0 ? HealthStatus.Down
            : problems.Count > 0 || streams.Any(x => x.DeviceId is not null && x.State != StreamState.Running) ? HealthStatus.Degraded
            : HealthStatus.Ok;
        return new EngineStatus(s.Backend, status, problems, streams);
    }

    private static EngineStream Stream(SlotStatus st)
    {
        var (dir, target) = st.Slot switch
        {
            EngineSlot.CaptureGame => (StreamDirection.Capture, "game"),
            EngineSlot.CaptureChat => (StreamDirection.Capture, "chat"),
            EngineSlot.CaptureMedia => (StreamDirection.Capture, "media"),
            EngineSlot.CaptureAux => (StreamDirection.Capture, "aux"),
            EngineSlot.CaptureMic => (StreamDirection.Capture, "mic"),
            EngineSlot.OutputMonitor => (StreamDirection.Render, "monitoring"),
            EngineSlot.OutputStream => (StreamDirection.Render, "streaming"),
            EngineSlot.OutputMic => (StreamDirection.Render, "micOut"),
            _ => (StreamDirection.Capture, st.Slot.ToString()),
        };
        var state = Enum.TryParse<StreamState>(st.State, true, out var parsed) ? parsed : StreamState.Stopped;
        return new EngineStream(WireName(st.Slot), dir, target, state, st.DeviceId, st.DeviceName, st.Error,
            st.SampleRate > 0 ? st.SampleRate : null, st.Underruns, st.DroppedFrames,
            dir == StreamDirection.Render && st.SampleRate > 0 ? MeterScale.CorrectionToPpm(st.Correction) : null);
    }

    public static Meters Meters(MetersDto m)
    {
        double S(ChannelId c) => m.Sources.TryGetValue(c, out var v) ? MeterScale.ToLevel(v) : 0;
        return new Meters(S(ChannelId.Game), S(ChannelId.Chat), S(ChannelId.Media), S(ChannelId.Aux), S(ChannelId.Mic),
            MeterScale.ToLevel(m.MicOut), MeterScale.ToLevel(m.Monitor), MeterScale.ToLevel(m.Stream), MicProcessingMapper.Meters(m.MicProcessing));
    }

    /// <param name="meterRateHz">Meter rate.</param>
    /// <param name="deviceRename">True when the rename helper answers (capabilities.deviceRename).</param>
    /// <param name="deviceRenameError">Why it does not (deviceRenameError), ignored when it does.</param>
    /// <param name="routingSimulated">True when app routing is simulated (routingSimulated).</param>
    public static VersionInfo Version(int meterRateHz, bool deviceRename = false, string? deviceRenameError = null, bool routingSimulated = false) => new(
        ApiVersion,
        typeof(ApiMapper).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
        new Capabilities(Channels: true, ChannelRename: true, ChatMix: true, DeviceSelection: true, AppRouting: true, Meters: true,
            SettingsBackup: true, Eq: true, Presets: true, MicProcessing: true, DeviceRename: deviceRename, AppIcons: false, MicEq: true),
        new Limits(0, 100, MixerService.MaxNameLength, -1, 1, meterRateHz, MeterScale.FloorDb,
            Enum.GetValues<ApiChannelId>(),
            ModelChannels.AppChannels.Select(ToApi).ToList(),
            Enum.GetValues<MixId>(),
            EqMapper.Ranges(),
            MicProcessingMapper.Limits()),
        deviceRename ? null : deviceRenameError ?? "The rename helper has not been checked yet.",
        routingSimulated);

    public static SettingsInfo Settings(string path, MixerSettings settings) =>
        new(path, System.Text.Json.JsonSerializer.SerializeToElement(settings, SettingsStore.JsonOptions));
}
