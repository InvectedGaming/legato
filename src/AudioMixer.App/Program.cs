using System.Diagnostics;
using System.Net;
using AudioMixer.App;
using AudioMixer.App.Api;
using AudioMixer.Engine;
using AudioMixer.Engine.Backends;
using AudioMixer.Engine.DeviceNames;
using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Routing;
using AudioMixer.Engine.Settings;
using Microsoft.Extensions.Options;

// Host: wires the engine to the local-only v1 API (REST + WebSocket) and serves the static UI in wwwroot.
// All audio/routing logic lives in AudioMixer.Engine; all API shaping lives in Api/.

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>(), ContentRootPath = AppContext.BaseDirectory });
// Precedence (low to high): appsettings.json, AUDIOMIXER_* environment variables, command line.
builder.Configuration.AddInMemoryCollection(MixerHostOptions.FromEnvironment());
builder.Configuration.AddCommandLine(MixerHostOptions.NormalizeArgs(args), MixerHostOptions.SwitchMappings);
builder.Services.Configure<MixerHostOptions>(builder.Configuration.GetSection(MixerHostOptions.Section));

builder.WebHost.ConfigureKestrel((ctx, k) =>
{
    var port = ctx.Configuration.GetSection(MixerHostOptions.Section).Get<MixerHostOptions>()?.Port ?? MixerHostOptions.DefaultPort;
    k.Listen(IPAddress.Loopback, port); // 127.0.0.1 only
});
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });

builder.Services.ConfigureHttpJsonOptions(o => ApiJson.Configure(o.SerializerOptions));
builder.Services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(o => ApiJson.Configure(o.JsonSerializerOptions)); // for the OpenAPI generator
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true); // binding errors become problem+json
builder.Services.AddProblemDetails(o => o.CustomizeProblemDetails = c =>
{
    c.ProblemDetails.Extensions.TryAdd("code", ProblemWriter.DefaultCode(c.ProblemDetails.Status ?? 500));
});
builder.Services.AddApiDocs();

builder.Services.AddSingleton(sp =>
{
    var o = sp.GetRequiredService<IOptions<MixerHostOptions>>().Value;
    var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("audiomixer");
    return new MixerService(
        new SettingsStore(o.SettingsPath ?? SettingsStore.DefaultPath),
        new MmEndpointProvider(),
        new VacBackend(),
        new WasapiSessionProvider(),
        new WindowsAudioPolicyConfig(),
        logger,
        o.Audio ? null : (_, _) => new NullAudioEngine());
});
builder.Services.AddSingleton<ApiToken>();
// Optional device-rename helper (Windows service, scripts\install-helper.ps1). Without it, deviceRename is false and rename calls answer 503.
builder.Services.AddSingleton<IRenameHelperClient>(_ => new PipeRenameHelperClient());
builder.Services.AddSingleton(sp => new DeviceRenameService(sp.GetRequiredService<MixerService>(), sp.GetRequiredService<IRenameHelperClient>(),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("audiomixer.rename")));
builder.Services.AddSingleton<StateTracker>();
builder.Services.AddHostedService<MixerHost>();
builder.Services.AddHostedService<DeviceRenameHost>(); // after MixerHost, so devices are mapped before names are re-applied

var app = builder.Build();

app.UseMiddleware<ProblemMiddleware>();
app.UseMiddleware<SameOriginMiddleware>();
app.UseMiddleware<ApiTokenMiddleware>();
app.UseStatusCodePages(); // bodiless 404/405 under /api become problem+json
app.UseMiddleware<IndexPageMiddleware>(); // serves index.html with the API token injected (same-origin loads only)
app.UseStaticFiles();
app.UseWebSockets();
app.UseSwagger(o => o.RouteTemplate = "api/{documentName}/openapi.json");
app.MapGet(ApiEndpoints.Prefix + "/events.schema.json",
        (Swashbuckle.AspNetCore.Swagger.ISwaggerProvider p) => Results.Text(EventsSchema.Build(EventsSchema.OpenApiJson(p)), "application/schema+json"))
    .ExcludeFromDescription();
app.MapApiV1();

app.Lifetime.ApplicationStarted.Register(() =>
{
    var o = app.Services.GetRequiredService<IOptions<MixerHostOptions>>().Value;
    var url = $"http://127.0.0.1:{o.Port}/";
    var token = app.Services.GetRequiredService<ApiToken>();
    app.Logger.LogInformation("UI at {Url}, API at {Url}api/v1{Mode}", url, url, o.Audio ? "" : " (no-audio mode: no streams are opened)");
    app.Logger.LogInformation("API token {Token} ({Source}). The UI gets it automatically; other clients need --token or AUDIOMIXER_TOKEN to know it.",
        token.Masked, token.IsOverride ? "from --token/AUDIOMIXER_TOKEN" : "random for this launch");
    if (o.OpenBrowser)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { app.Logger.LogWarning(ex, "Could not open the browser"); }
    }
});

app.Run();

/// <summary>Entry point; public so WebApplicationFactory can host it in tests.</summary>
public partial class Program;
