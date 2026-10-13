using AudioMixer.App.Api;
using Microsoft.Extensions.Options;

namespace AudioMixer.App;

/// <summary>Host options, section "AudioMixer". Sources: appsettings.json, AUDIOMIXER_PORT / AUDIOMIXER_SETTINGS / AUDIOMIXER_NO_BROWSER / AUDIOMIXER_NO_AUDIO / AUDIOMIXER_FAKE_ROUTING, command line.</summary>
public sealed class MixerHostOptions
{
    public const string Section = "AudioMixer";
    public const int DefaultPort = 47800;

    public int Port { get; set; } = DefaultPort;
    public string? SettingsPath { get; set; }
    public bool OpenBrowser { get; set; } = true;
    /// <summary>When false, no audio streams are opened (devices and sessions are still read). For UI work next to a running mixer.</summary>
    public bool Audio { get; set; } = true;
    /// <summary>When true, per-app routing is simulated in memory and Windows per-app device preferences are never changed
    /// (--fake-routing / AUDIOMIXER_FAKE_ROUTING). --no-audio implies it: see <see cref="RoutingSimulated"/>.</summary>
    public bool FakeRouting { get; set; }
    /// <summary>Effective routing mode: simulated with --fake-routing, and always without audio, so a dev instance never moves real apps.</summary>
    public bool RoutingSimulated => FakeRouting || !Audio;

    /// <summary>The per-app routing store for this launch: in memory when <see cref="RoutingSimulated"/>, else the real Windows one.</summary>
    public AudioMixer.Engine.Routing.IAudioPolicyConfig CreateRoutingStore() => RoutingSimulated
        ? new AudioMixer.Engine.Routing.SimulatedAudioPolicyConfig()
        : new AudioMixer.Engine.Routing.WindowsAudioPolicyConfig();
    /// <summary>Dev override for the per-launch API token (--token / AUDIOMIXER_TOKEN). Null = generate a random one. Never logged in full.</summary>
    public string? Token { get; set; }
    /// <summary>Interval of the app-session poll while a WebSocket client is connected (ms). Default 2000.</summary>
    public int SessionPollMs { get; set; } = 2000;
    /// <summary>Interval of the rename-helper ping (ms). Default 15000.</summary>
    public int HelperPollMs { get; set; } = 15000;
    /// <summary>
    /// Dev/test only (--fixture-devices / AUDIOMIXER_FIXTURE_DEVICES): fixed endpoints, sessions and a fake running engine instead of
    /// Windows (<see cref="Fixtures.FixtureEndpoints"/>). Used by the conformance suite. Implies <see cref="NoRenameHelper"/>.
    /// </summary>
    public bool FixtureDevices { get; set; }
    /// <summary>Dev/test only (--fixture-silent / AUDIOMIXER_FIXTURE_SILENT), with <see cref="FixtureDevices"/>: the fake engine reports silence (every meter level 0).</summary>
    public bool FixtureSilent { get; set; }
    /// <summary>Dev/test only (--no-rename-helper / AUDIOMIXER_NO_RENAME_HELPER): never contact the rename helper service.</summary>
    public bool NoRenameHelper { get; set; }
    /// <summary>
    /// Dev/test opt-in (--allow-rename-helper / AUDIOMIXER_ALLOW_RENAME_HELPER): let a --no-audio or --fake-routing instance contact the real
    /// rename helper anyway. Does not override --no-rename-helper or --fixture-devices (fake endpoints must never reach the real helper).
    /// </summary>
    public bool AllowRenameHelper { get; set; }
    /// <summary>
    /// Why the rename helper is not contacted, or null when it is. --no-rename-helper, --fixture-devices, --no-audio and --fake-routing each
    /// disable it, so a dev instance cannot rename real Windows endpoints; <see cref="AllowRenameHelper"/> re-enables it for the last two.
    /// </summary>
    public string? RenameHelperDisabledReason =>
        NoRenameHelper ? "--no-rename-helper"
        : FixtureDevices ? "--fixture-devices"
        : AllowRenameHelper ? null
        : !Audio ? "--no-audio"
        : FakeRouting ? "--fake-routing"
        : null;
    /// <summary>True when the rename helper must not be contacted.</summary>
    public bool RenameHelperDisabled => RenameHelperDisabledReason is not null;
    /// <summary>Dev/test only (--sonar-db / AUDIOMIXER_SONAR_DB): read the Sonar import from this database file instead of Sonar's own.</summary>
    public string? SonarDbPath { get; set; }

    /// <summary>
    /// Validates the configuration before anything starts (docs/BEHAVIOUR.md "Process exit codes"). Returns null when it is usable,
    /// else a one-line reason; the caller prints it and exits with <see cref="ExitInvalidArguments"/>.
    /// </summary>
    public static string? Validate(IConfiguration config)
    {
        MixerHostOptions? o;
        try { o = config.GetSection(Section).Get<MixerHostOptions>(); }
        catch (InvalidOperationException ex) { return "invalid option value: " + (ex.InnerException?.Message ?? ex.Message); }
        o ??= new MixerHostOptions();
        if (o.Port is < 1 or > 65535) return $"--port must be 1 to 65535 (got {o.Port}).";
        if (!string.IsNullOrEmpty(o.Token) && !Api.ApiToken.IsValidOverride(o.Token)) return Api.ApiToken.OverrideRule;
        return null;
    }

    /// <summary>Exit code: the app ran and stopped normally, or another audiomixer already serves the port (it hands over and exits).</summary>
    public const int ExitOk = 0;
    /// <summary>Exit code: the port is held by a program that is not audiomixer.</summary>
    public const int ExitPortBusy = 1;
    /// <summary>Exit code: invalid command line or environment (bad --port, bad --token). Nothing was started.</summary>
    public const int ExitInvalidArguments = 2;

    public static readonly Dictionary<string, string> SwitchMappings = new()
    {
        ["--port"] = "AudioMixer:Port",
        ["--settings"] = "AudioMixer:SettingsPath",
        ["--token"] = "AudioMixer:Token",
        ["--sonar-db"] = "AudioMixer:SonarDbPath",
    };

    /// <summary>--no-browser is a bare flag; the configuration parser needs key=value.</summary>
    public static string[] NormalizeArgs(string[] args) =>
        args.Select(a => a switch
        {
            "--no-browser" => "--AudioMixer:OpenBrowser=false",
            "--no-audio" => "--AudioMixer:Audio=false",
            "--fake-routing" => "--AudioMixer:FakeRouting=true",
            "--fixture-devices" => "--AudioMixer:FixtureDevices=true",
            "--fixture-silent" => "--AudioMixer:FixtureSilent=true",
            "--no-rename-helper" => "--AudioMixer:NoRenameHelper=true",
            "--allow-rename-helper" => "--AudioMixer:AllowRenameHelper=true",
            _ => a,
        }).ToArray();

    public static Dictionary<string, string?> FromEnvironment()
    {
        var d = new Dictionary<string, string?>();
        if (Environment.GetEnvironmentVariable("AUDIOMIXER_PORT") is { Length: > 0 } p) d["AudioMixer:Port"] = p;
        if (Environment.GetEnvironmentVariable("AUDIOMIXER_SETTINGS") is { Length: > 0 } s) d["AudioMixer:SettingsPath"] = s;
        if (Environment.GetEnvironmentVariable("AUDIOMIXER_TOKEN") is { Length: > 0 } tk) d["AudioMixer:Token"] = tk;
        if (Environment.GetEnvironmentVariable("AUDIOMIXER_NO_BROWSER") is { Length: > 0 } nb && nb != "0") d["AudioMixer:OpenBrowser"] = "false";
        if (Environment.GetEnvironmentVariable("AUDIOMIXER_NO_AUDIO") is { Length: > 0 } na && na != "0") d["AudioMixer:Audio"] = "false";
        if (Environment.GetEnvironmentVariable("AUDIOMIXER_FAKE_ROUTING") is { Length: > 0 } fr && fr != "0") d["AudioMixer:FakeRouting"] = "true";
        if (Environment.GetEnvironmentVariable("AUDIOMIXER_FIXTURE_DEVICES") is { Length: > 0 } fx && fx != "0") d["AudioMixer:FixtureDevices"] = "true";
        if (Environment.GetEnvironmentVariable("AUDIOMIXER_FIXTURE_SILENT") is { Length: > 0 } fs && fs != "0") d["AudioMixer:FixtureSilent"] = "true";
        if (Environment.GetEnvironmentVariable("AUDIOMIXER_NO_RENAME_HELPER") is { Length: > 0 } nh && nh != "0") d["AudioMixer:NoRenameHelper"] = "true";
        if (Environment.GetEnvironmentVariable("AUDIOMIXER_ALLOW_RENAME_HELPER") is { Length: > 0 } ah && ah != "0") d["AudioMixer:AllowRenameHelper"] = "true";
        if (Environment.GetEnvironmentVariable("AUDIOMIXER_SONAR_DB") is { Length: > 0 } sd) d["AudioMixer:SonarDbPath"] = sd;
        return d;
    }
}

/// <summary>
/// DNS-rebinding and cross-site protection: the Host must be our loopback address and port, and a browser Origin (if sent)
/// must be our own origin. Applies to every request, including mutating routes and the WebSocket upgrade.
/// Non-browser clients send no Origin and are allowed (they cannot be driven by a web page).
/// </summary>
public sealed class SameOriginMiddleware
{
    private readonly RequestDelegate _next;
    private readonly string[] _hosts;

    public SameOriginMiddleware(RequestDelegate next, IOptions<MixerHostOptions> options)
    {
        _next = next;
        var port = options.Value.Port;
        _hosts = new[] { $"127.0.0.1:{port}", $"localhost:{port}" };
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var host = ctx.Request.Host.Value ?? string.Empty;
        var origin = ctx.Request.Headers.Origin.ToString();
        var originOk = string.IsNullOrEmpty(origin) || _hosts.Any(h => string.Equals(origin, $"http://{h}", StringComparison.OrdinalIgnoreCase));
        if (!_hosts.Contains(host, StringComparer.OrdinalIgnoreCase) || !originOk)
        {
            await ProblemWriter.WriteAsync(ctx, StatusCodes.Status403Forbidden, ProblemCodes.Forbidden,
                "Only same-origin requests to the loopback address are allowed.");
            return;
        }
        await _next(ctx);
    }
}
