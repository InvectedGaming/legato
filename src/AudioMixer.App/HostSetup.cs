using AudioMixer.App.Api;
using Microsoft.Extensions.Options;

namespace AudioMixer.App;

/// <summary>Host options, section "AudioMixer". Sources: appsettings.json, AUDIOMIXER_PORT / AUDIOMIXER_SETTINGS / AUDIOMIXER_NO_BROWSER / AUDIOMIXER_NO_AUDIO, command line.</summary>
public sealed class MixerHostOptions
{
    public const string Section = "AudioMixer";
    public const int DefaultPort = 47800;

    public int Port { get; set; } = DefaultPort;
    public string? SettingsPath { get; set; }
    public bool OpenBrowser { get; set; } = true;
    /// <summary>When false, no audio streams are opened (devices and sessions are still read). For UI work next to a running mixer.</summary>
    public bool Audio { get; set; } = true;
    /// <summary>Dev override for the per-launch API token (--token / AUDIOMIXER_TOKEN). Null = generate a random one. Never logged in full.</summary>
    public string? Token { get; set; }
    /// <summary>Interval of the app-session poll while a WebSocket client is connected (ms). Default 2000.</summary>
    public int SessionPollMs { get; set; } = 2000;
    /// <summary>Interval of the rename-helper ping (ms). Default 15000.</summary>
    public int HelperPollMs { get; set; } = 15000;

    public static readonly Dictionary<string, string> SwitchMappings = new()
    {
        ["--port"] = "AudioMixer:Port",
        ["--settings"] = "AudioMixer:SettingsPath",
        ["--token"] = "AudioMixer:Token",
    };

    /// <summary>--no-browser is a bare flag; the configuration parser needs key=value.</summary>
    public static string[] NormalizeArgs(string[] args) =>
        args.Select(a => a switch
        {
            "--no-browser" => "--AudioMixer:OpenBrowser=false",
            "--no-audio" => "--AudioMixer:Audio=false",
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
