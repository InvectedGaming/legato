using AudioMixer.Engine;
using AudioMixer.Engine.DeviceNames;
using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Dsp.Mic;
using AudioMixer.Helper.Protocol;
using AppSession = AudioMixer.Engine.Routing.AppSession;

namespace AudioMixer.App.Fixtures;

// Dev/test-only stand-ins for --fixture-devices (conformance suite, see conformance/README.md) and --no-rename-helper.
// They replace the Windows endpoint list, the audio sessions and the audio engine with fixed data, so a black-box test run
// gives the same answers on any machine, with or without VAC, and never touches a real device. They are never used unless
// one of those flags is passed. Another implementation of the v1 API must offer the same fixture (conformance/README.md).

/// <summary>The fixed endpoint list: VAC lines 1-6 (playback and recording, plus inactive "Mic N" ports), two outputs, two mics.</summary>
public sealed class FixtureEndpoints : IEndpointProvider
{
    public const string Headphones = "{0.0.0.00000000}.{fixture-headphones}";
    public const string Speakers = "{0.0.0.00000000}.{fixture-speakers}";
    public const string Solocast = "{0.0.1.00000000}.{fixture-solocast}";
    public const string Webcam = "{0.0.1.00000000}.{fixture-webcam}";
    private const string VacPath = @"\\?\root#{83ed7f0e-2028-4956-b0b4-39c76fdaef1d}#0000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\wave";

    public static string VacRender(int line) => $"{{0.0.0.00000000}}.{{00000000-0000-0000-0000-00000000000{line}}}";
    public static string VacCapture(int line) => $"{{0.0.1.00000000}}.{{00000000-0000-0000-0000-00000000010{line}}}";

    private static readonly IReadOnlyList<EndpointInfo> All = Build();

    private static List<EndpointInfo> Build()
    {
        var list = new List<EndpointInfo>();
        for (var i = 1; i <= 6; i++)
        {
            list.Add(new(VacRender(i), $"Line {i} (Virtual Audio Cable)", $"Line {i}", "Virtual Audio Cable", VacPath + i + "_r_rt", EndpointFlow.Render, true));
            list.Add(new(VacCapture(i), $"Line {i} (Virtual Audio Cable)", $"Line {i}", "Virtual Audio Cable", VacPath + i + "_c_rt", EndpointFlow.Capture, true));
            list.Add(new($"{{0.0.1.00000000}}.{{00000000-0000-0000-0000-00000000020{i}}}", $"Mic {i} (Virtual Audio Cable)", $"Mic {i}",
                "Virtual Audio Cable", VacPath + i + "_c_rt", EndpointFlow.Capture, false));
        }
        list.Add(new(Headphones, "Headphones (Fixture Arctis Nova 7)", "Headphones", "Fixture Arctis Nova 7", @"\\?\usb#fixture1", EndpointFlow.Render, true));
        list.Add(new(Speakers, "Speakers (Fixture Realtek)", "Speakers", "Fixture Realtek", @"\\?\hda#fixture1", EndpointFlow.Render, true));
        list.Add(new(Solocast, "Microphone (Fixture SoloCast)", "Microphone", "Fixture SoloCast", @"\\?\usb#fixture2", EndpointFlow.Capture, true));
        list.Add(new(Webcam, "Microphone (Fixture Webcam)", "Microphone", "Fixture Webcam", @"\\?\usb#fixture3", EndpointFlow.Capture, true));
        return list;
    }

    public IReadOnlyList<EndpointInfo> GetEndpoints() => All;

    /// <summary>Windows defaults: the speakers and the webcam mic (so the mixer's own name match picks the headphones).</summary>
    public string? GetDefaultEndpointId(EndpointFlow flow) => flow == EndpointFlow.Render ? Speakers : Webcam;
}

/// <summary>Two fixed app sessions: pid 1111 (active, on the speakers) and pid 2222 (inactive, playing on VAC Line 3 = Media).</summary>
public sealed class FixtureSessions : Engine.Routing.ISessionProvider
{
    public const uint GamePid = 1111;
    public const uint BrowserPid = 2222;

    private static readonly IReadOnlyList<AppSession> List =
    [
        new(GamePid, "fixturegame", "Fixture Game", true, [FixtureEndpoints.Speakers]),
        new(BrowserPid, "fixturebrowser", "Fixture Browser", false, [FixtureEndpoints.VacRender(3)]),
    ];

    public IReadOnlyList<AppSession> GetSessions() => List;
}

/// <summary>
/// An engine that opens nothing but reports every stream running at 48 kHz and a steady signal on Game (pre-fader peak 0.5,
/// about -6 dBFS) and on the monitoring output, so meter frames flow at the meter rate. Mic processing settings are accepted;
/// its meters stay idle. With <paramref name="silent"/> (--fixture-silent) every level is 0.
/// </summary>
public sealed class FixtureEngine(bool silent = false) : NullAudioEngine, IMicProcessingEngine
{
    public void SetMicProcessing(MicChainConfig config) { }

    public MicProcessingMeters TakeMicProcessingMeters() => MicProcessingMeters.Idle;

    public string? NoiseSuppressorError => null;

    public override (float[] sources, float monitor, float stream, float micOut) TakeMeters()
    {
        var level = silent ? 0f : 0.5f;
        var sources = new float[5];
        sources[0] = level;
        return (sources, level, 0, 0);
    }

    public override IReadOnlyList<SlotStatus> GetStatus() =>
        Enum.GetValues<EngineSlot>().Select(s => new SlotStatus(s, "{fixture-" + s + "}", "Fixture " + s, "Running", null, 48000, 0, 0,
            s >= EngineSlot.OutputMonitor ? 1.00002 : 1, s >= EngineSlot.OutputMonitor ? 20.0 : null,
            s >= EngineSlot.OutputMonitor ? true : null)).ToList();
}

/// <summary>The rename helper is never contacted for a dev/test instance (--no-rename-helper, --fixture-devices, --no-audio, --fake-routing), so no Windows endpoint can be renamed.</summary>
public sealed class DisabledRenameHelperClient : IRenameHelperClient
{
    private readonly string _reason;

    /// <param name="flag">The flag that disabled the helper, e.g. "--no-audio".</param>
    public DisabledRenameHelperClient(string flag) => _reason = Describe(flag);

    public static string Describe(string flag) => $"disabled for dev instance ({flag}); pass --allow-rename-helper to use the real helper";

    public Task<HelperResponse> SendAsync(HelperRequest request, CancellationToken ct = default) =>
        throw new HelperUnavailableException(_reason);
}
