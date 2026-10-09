using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AudioMixer.Engine;
using AudioMixer.Engine.Backends;
using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Routing;
using AudioMixer.Engine.Settings;

// Thin host: wires the engine to a local-only web UI. All audio/routing logic lives in AudioMixer.Engine.

var port = 47800;
string? settingsPath = null;
var openBrowser = true;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port" when i + 1 < args.Length: port = int.Parse(args[++i]); break;
        case "--settings" when i + 1 < args.Length: settingsPath = args[++i]; break;
        case "--no-browser": openBrowser = false; break;
    }
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>(), ContentRootPath = AppContext.BaseDirectory });
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port)); // 127.0.0.1 only
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });

var app = builder.Build();
var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("audiomixer");
var json = new JsonSerializerOptions(SettingsStore.JsonOptions) { WriteIndented = false };

var service = new MixerService(
    new SettingsStore(settingsPath ?? SettingsStore.DefaultPath),
    new MmEndpointProvider(),
    new VacBackend(),
    new WasapiSessionProvider(),
    new WindowsAudioPolicyConfig(),
    logger);
service.Start();
app.Lifetime.ApplicationStopping.Register(service.Dispose);

var allowedHosts = new[] { $"127.0.0.1:{port}", $"localhost:{port}" };

// DNS-rebinding and cross-site protection: only our own origin may talk to us.
app.Use(async (ctx, next) =>
{
    var host = ctx.Request.Host.Value ?? string.Empty;
    var origin = ctx.Request.Headers.Origin.ToString();
    var originOk = string.IsNullOrEmpty(origin) || allowedHosts.Any(h => origin == $"http://{h}");
    if (!allowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase) || !originOk)
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseWebSockets();

app.MapGet("/api/state", () => Results.Json(service.GetState(), json));
app.MapGet("/api/apps", () => Results.Json(service.ListApps(), json));

app.MapPost("/api/command", async (HttpRequest req) =>
{
    if (!req.HasJsonContentType()) return Results.StatusCode(415);
    using var doc = await JsonDocument.ParseAsync(req.Body);
    var c = doc.RootElement;
    try
    {
        var type = c.GetProperty("type").GetString();
        switch (type)
        {
            case "fader":
                service.SetFader(c.GetProperty("target").GetString()!, Str(c, "bus"), Num(c, "volume"), Bool(c, "muted"));
                break;
            case "chatmix":
                service.SetChatMix(c.GetProperty("value").GetDouble());
                break;
            case "rename":
                service.Rename(Enum.Parse<ChannelId>(c.GetProperty("channel").GetString()!, true), c.GetProperty("name").GetString() ?? "");
                break;
            case "output":
                service.SetOutputDevice(c.GetProperty("id").GetString()!);
                break;
            case "micInput":
                service.SetMicDevice(c.GetProperty("id").GetString()!);
                break;
            case "assignApp":
                var ch = Str(c, "channel");
                service.AssignApp(c.GetProperty("pid").GetUInt32(),
                    string.IsNullOrEmpty(ch) || ch == "default" ? null : Enum.Parse<ChannelId>(ch, true));
                break;
            case "resetAllApps":
                service.ResetAllApps();
                break;
            case "refreshDevices":
                service.RefreshDevices();
                break;
            default:
                return Results.BadRequest(new { error = $"Unknown command '{type}'." });
        }
        return Results.Json(new { ok = true, version = service.Version }, json);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException or PlatformNotSupportedException or System.Runtime.InteropServices.COMException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// WebSocket: pushes meters ~25x/s and the full state whenever it changes.
app.Map("/ws", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    var lastVersion = -1L;
    var lastStatePush = DateTime.MinValue;
    var ct = ctx.RequestAborted;
    try
    {
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            // State: on change, and every 2 s so engine status (stream health) stays fresh.
            if (service.Version != lastVersion || DateTime.UtcNow - lastStatePush > TimeSpan.FromSeconds(2))
            {
                lastVersion = service.Version;
                lastStatePush = DateTime.UtcNow;
                await Send(ws, new { type = "state", data = service.GetState() }, ct);
            }
            await Send(ws, new { type = "meters", data = service.GetMeters() }, ct);
            await Task.Delay(40, ct);
        }
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException) { }
});

var url = $"http://127.0.0.1:{port}/";
app.Lifetime.ApplicationStarted.Register(() =>
{
    logger.LogInformation("UI at {Url}", url);
    if (openBrowser)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { logger.LogWarning(ex, "Could not open the browser"); }
    }
});

app.Run();
return;

async Task Send(WebSocket ws, object payload, CancellationToken ct)
{
    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, json));
    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
}

static string? Str(JsonElement e, string name) =>
    e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

static double? Num(JsonElement e, string name) =>
    e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

static bool? Bool(JsonElement e, string name) =>
    e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
