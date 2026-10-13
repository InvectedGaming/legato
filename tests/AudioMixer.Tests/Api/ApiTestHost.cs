using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AudioMixer.App.Api;
using AudioMixer.Engine;
using AudioMixer.Engine.Backends;
using AudioMixer.Engine.DeviceNames;
using AudioMixer.Tests.Helper;
using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Routing;
using AudioMixer.Engine.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using AppSession = AudioMixer.Engine.Routing.AppSession;

namespace AudioMixer.Tests.Api;

/// <summary>
/// Hosts the real App (routes, middleware, OpenAPI) on TestServer with fake devices, sessions, routing store and engine.
/// Nothing here touches Windows: no device is opened, no per-app route or default device is changed.
/// </summary>
public sealed class ApiTestHost : WebApplicationFactory<Program>
{
    public const int Port = 47899;
    /// <summary>The API token every test host runs with (set through AudioMixer:Token).</summary>
    public const string Token = "test-token-0123456789abcdefghijklmnopqrstuvwxyz";
    public static readonly Uri BaseUri = new($"http://127.0.0.1:{Port}");

    /// <summary>True: the engine reports every stream stopped (health status "down").</summary>
    public bool EngineDown { get; init; }
    /// <summary>Session poll interval for tests (ms).</summary>
    public int SessionPollMs { get; init; } = 100;

    public FakeEndpoints Endpoints { get; } = new();
    public FakeSessions Sessions { get; } = new();
    public FakePolicy Policy { get; } = new();
    /// <summary>Use the app's in-memory SimulatedAudioPolicyConfig (as --fake-routing / --no-audio do) instead of <see cref="Policy"/>.</summary>
    public bool SimulatedRouting { get; init; }
    public SimulatedAudioPolicyConfig SimulatedPolicy { get; } = new();
    public FakeEngine Engine { get; } = new();
    public FixtureSonarSource Sonar { get; } = new();
    /// <summary>The device-rename helper; not installed unless a test sets Installed (or HelperInstalled).</summary>
    public FakeRenameHelper RenameHelper => _renameHelper ??= new FakeRenameHelper(Endpoints) { Installed = HelperInstalled };
    private FakeRenameHelper? _renameHelper;
    /// <summary>Start with the rename helper reachable.</summary>
    public bool HelperInstalled { get; init; }
    public const string DefaultSettingsJson = """
        { "master": { "outputDeviceName": "Headphones (2- Arctis Nova 7 Gen 2)" }, "mic": { "inputDeviceName": "Microphone (3- HyperX SoloCast)" } }
        """;

    /// <summary>Settings file content to start with (null = <see cref="DefaultSettingsJson"/>).</summary>
    public string? InitialSettingsJson { get; init; }
    public string SettingsPath { get; } = Path.Combine(Path.GetTempPath(), "audiomixer-tests", Guid.NewGuid().ToString("n"), "settings.json");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("AudioMixer:Port", Port.ToString());
        builder.UseSetting("AudioMixer:OpenBrowser", "false");
        builder.UseSetting("AudioMixer:Audio", "false");
        builder.UseSetting("AudioMixer:Token", Token);
        builder.UseSetting("AudioMixer:SessionPollMs", SessionPollMs.ToString());
        builder.UseSetting("AudioMixer:HelperPollMs", "200");
        // A new settings file selects the Windows default devices (the speakers here). Most tests were written against the
        // headphones and the SoloCast, so start from a file that names them, unless the test brings its own settings.
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, InitialSettingsJson ?? DefaultSettingsJson);
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<IRenameHelperClient>();
            s.AddSingleton<IRenameHelperClient>(RenameHelper);
            s.RemoveAll<MixerService>();
            s.AddSingleton(sp => new MixerService(new SettingsStore(SettingsPath), Endpoints, new VacBackend(), Sessions,
                SimulatedRouting ? SimulatedPolicy : Policy,
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("test"), (_, _) => EngineDown ? new NullAudioEngine() : Engine)
            {
                SonarSource = Sonar, // never the real Sonar database
            });
        });
    }

    /// <summary>A client that sends the API token (Authorization: Bearer).</summary>
    public HttpClient Client()
    {
        var c = AnonymousClient();
        c.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
        return c;
    }

    /// <summary>A client that sends no token.</summary>
    public HttpClient AnonymousClient() => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = BaseUri, AllowAutoRedirect = false });

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(Path.GetDirectoryName(SettingsPath)!, true); } catch { }
    }
}

public sealed class FakeEndpoints : IEndpointProvider
{
    public const string Headphones = "{0.0.0.00000000}.{headphones}";
    public const string Speakers = "{0.0.0.00000000}.{speakers}";
    public const string Solocast = "{0.0.1.00000000}.{solocast}";
    public const string Webcam = "{0.0.1.00000000}.{webcam}";
    private const string VacPath = @"\\?\root#{83ed7f0e-2028-4956-b0b4-39c76fdaef1d}#0000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\wave";

    // Well-formed MMDevice ids (the rename helper rejects anything else) and real VAC wave-filter paths.
    public static string VacRender(int line) => $"{{0.0.0.00000000}}.{{00000000-0000-0000-0000-00000000000{line}}}";
    public static string VacCapture(int line) => $"{{0.0.1.00000000}}.{{00000000-0000-0000-0000-00000000010{line}}}";

    public List<EndpointInfo> All { get; } = Build();

    /// <summary>What Windows would do after a device-description write: description and friendly name change.</summary>
    public void SetDescription(string id, string description)
    {
        lock (All)
        {
            var i = All.FindIndex(e => e.Id == id);
            if (i >= 0) All[i] = All[i] with { DeviceDescription = description, FriendlyName = $"{description} ({All[i].InterfaceName})" };
        }
    }

    private static List<EndpointInfo> Build()
    {
        var list = new List<EndpointInfo>();
        for (var i = 1; i <= 6; i++)
        {
            list.Add(new(VacRender(i), $"Line {i} (Virtual Audio Cable)", $"Line {i}", "Virtual Audio Cable", VacPath + i + "_r_rt", EndpointFlow.Render, true));
            list.Add(new(VacCapture(i), $"Line {i} (Virtual Audio Cable)", $"Line {i}", "Virtual Audio Cable", VacPath + i + "_c_rt", EndpointFlow.Capture, true));
            // Inactive VAC port types that share the line's wave filter.
            list.Add(new($"{{0.0.1.00000000}}.{{00000000-0000-0000-0000-00000000020{i}}}", $"Mic {i} (Virtual Audio Cable)", $"Mic {i}", "Virtual Audio Cable", VacPath + i + "_c_rt", EndpointFlow.Capture, false));
        }
        list.Add(new(Headphones, "Headphones (2- Arctis Nova 7 Gen 2)", "Headphones", "Arctis Nova 7 Gen 2", @"\\?\usb#1", EndpointFlow.Render, true));
        list.Add(new(Speakers, "Speakers (Realtek)", "Speakers", "Realtek", @"\\?\hda#1", EndpointFlow.Render, true));
        list.Add(new(Solocast, "Microphone (3- HyperX SoloCast)", "Microphone", "HyperX SoloCast", @"\\?\usb#2", EndpointFlow.Capture, true));
        list.Add(new(Webcam, "Microphone (Webcam)", "Microphone", "Webcam", @"\\?\usb#3", EndpointFlow.Capture, true));
        return list;
    }

    public IReadOnlyList<EndpointInfo> GetEndpoints()
    {
        lock (All) return All.ToList();
    }

    public string? GetDefaultEndpointId(EndpointFlow flow) => flow == EndpointFlow.Render ? Speakers : Webcam;
}

public sealed class FakeSessions : ISessionProvider
{
    public const uint GamePid = 1111;
    public const uint BrowserPid = 2222;

    private readonly object _lock = new();
    private List<AppSession> _list = new()
    {
        new(GamePid, "game", "Some Game", true, new[] { FakeEndpoints.Speakers }),
        new(BrowserPid, "browser", "browser", false, new[] { FakeEndpoints.VacRender(3) }),
    };

    private int _calls;

    /// <summary>How many times the sessions were enumerated (each enumeration is the slow Windows call).</summary>
    public int Calls => Volatile.Read(ref _calls);

    public IReadOnlyList<AppSession> GetSessions()
    {
        Interlocked.Increment(ref _calls);
        lock (_lock) return _list.ToList();
    }

    public void Set(IEnumerable<AppSession> sessions)
    {
        lock (_lock) _list = sessions.ToList();
    }
}

public sealed class FakePolicy : IAudioPolicyConfig
{
    private readonly object _lock = new();
    public readonly Dictionary<(uint, AudioFlow, AudioRole), string?> Store = new();
    public int ClearAllCalls;

    public void SetPersistedDefaultAudioEndpoint(uint pid, AudioFlow flow, AudioRole role, string? id)
    {
        lock (_lock) Store[(pid, flow, role)] = id;
    }

    public string? GetPersistedDefaultAudioEndpoint(uint pid, AudioFlow flow, AudioRole role)
    {
        lock (_lock) return Store.GetValueOrDefault((pid, flow, role));
    }

    public void ClearAllPersistedApplicationDefaultEndpoints()
    {
        lock (_lock)
        {
            ClearAllCalls++;
            Store.Clear();
        }
    }
}

/// <summary>Engine fake: reports every stream as running and returns settable meter peaks. Records the mic processing config it is given.</summary>
public sealed class FakeEngine : NullAudioEngine, IMicProcessingEngine
{
    private readonly object _lock = new();
    private Engine.Dsp.Mic.MicProcessingMeters _micMeters = Engine.Dsp.Mic.MicProcessingMeters.Idle;

    /// <summary>Last mic processing config pushed by MixerService.</summary>
    public Engine.Dsp.Mic.MicChainConfig? MicConfig { get; private set; }

    public void SetMicProcessing(Engine.Dsp.Mic.MicChainConfig config) => MicConfig = config;

    public void SetMicMeters(Engine.Dsp.Mic.MicProcessingMeters m)
    {
        lock (_lock) _micMeters = m;
    }

    public Engine.Dsp.Mic.MicProcessingMeters TakeMicProcessingMeters()
    {
        lock (_lock) return _micMeters;
    }

    public string? NoiseSuppressorError => null;
    private float[] _sources = new float[5];
    private float _monitor;

    public void SetMeters(float game, float monitor)
    {
        lock (_lock)
        {
            _sources = new float[5];
            _sources[0] = game;
            _monitor = monitor;
        }
    }

    public override (float[] sources, float monitor, float stream, float micOut) TakeMeters()
    {
        lock (_lock) return ((float[])_sources.Clone(), _monitor, 0, 0);
    }

    public override IReadOnlyList<SlotStatus> GetStatus() =>
        Enum.GetValues<EngineSlot>().Select(s => new SlotStatus(s, "{dev-" + s + "}", "Device " + s, "Running", null, 48000, 0, 0,
            s >= EngineSlot.OutputMonitor ? 1.00002 : 1)).ToList();
}

/// <summary>Shared helpers for contract tests.</summary>
public static class ApiAssert
{
    public static readonly JsonSerializerOptions Json = ApiJson.Options;

    public static string RepoRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", ".."));

    public static async Task<T> Read<T>(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<T>(Json))!;

    public static async Task<JsonObject> Problem(HttpResponseMessage r, int status, string code)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True((int)r.StatusCode == status, $"Expected {status}, got {(int)r.StatusCode}: {body}");
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        var o = JsonNode.Parse(body)!.AsObject();
        Assert.Equal(status, o["status"]!.GetValue<int>());
        Assert.Equal(code, o["code"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(o["title"]?.GetValue<string>()));
        return o;
    }

    public static long StateVersion(HttpResponseMessage r) => long.Parse(r.Headers.GetValues(ApiEndpoints.VersionHeader).Single());
}
