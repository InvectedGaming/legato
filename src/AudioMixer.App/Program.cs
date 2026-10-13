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
// Bad options stop the app before anything starts: one line on stderr, exit code 2 (docs/BEHAVIOUR.md "Process exit codes").
if (MixerHostOptions.Validate(builder.Configuration) is { } configError)
{
    Console.Error.WriteLine($"audiomixer cannot start: {configError}");
    return MixerHostOptions.ExitInvalidArguments;
}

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
    // --fixture-devices (dev/test only): fixed devices, sessions and a fake running engine, never Windows. See conformance/README.md.
    var fixture = o.FixtureDevices;
    if (fixture) logger.LogWarning("FIXTURE DEVICES (--fixture-devices): devices, app sessions and the engine are fake; no audio device is used.");
    return new MixerService(
        new SettingsStore(o.SettingsPath ?? SettingsStore.DefaultPath),
        fixture ? new AudioMixer.App.Fixtures.FixtureEndpoints() : new MmEndpointProvider(),
        new VacBackend(),
        fixture ? new AudioMixer.App.Fixtures.FixtureSessions() : new WasapiSessionProvider(),
        // Simulated routing (--fake-routing, implied by --no-audio) never touches the real, persistent Windows per-app setting.
        o.CreateRoutingStore(),
        logger,
        fixture ? (_, _) => new AudioMixer.App.Fixtures.FixtureEngine(o.FixtureSilent) : o.Audio ? null : (_, _) => new NullAudioEngine())
    {
        // --sonar-db (dev/test only) points the Sonar import at another database file, e.g. the conformance fixture.
        // In fixture mode without it, a path that does not exist (import answers 404), never the real Sonar database.
        SonarSource = o.SonarDbPath is { Length: > 0 } db ? new SonarDatabaseSource(Path.GetFullPath(db))
            : fixture ? new SonarDatabaseSource(Path.Combine(Path.GetTempPath(), "audiomixer-fixture-no-sonar", "database.db"))
            : new SonarDatabaseSource(),
    };
});
builder.Services.AddSingleton<ApiToken>();
// Optional device-rename helper (Windows service, scripts\install-helper.ps1). Without it, deviceRename is false and rename calls answer 503.
// --no-rename-helper, --fixture-devices, --no-audio and --fake-routing (dev/test) never contact it, so a dev instance cannot rename real
// Windows endpoints. --allow-rename-helper opts a --no-audio/--fake-routing instance back in.
builder.Services.AddSingleton<IRenameHelperClient>(sp =>
    sp.GetRequiredService<IOptions<MixerHostOptions>>().Value.RenameHelperDisabledReason is { } why
        ? new AudioMixer.App.Fixtures.DisabledRenameHelperClient(why)
        : new PipeRenameHelperClient());
builder.Services.AddSingleton(sp => new DeviceRenameService(sp.GetRequiredService<MixerService>(), sp.GetRequiredService<IRenameHelperClient>(),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("audiomixer.rename")));
builder.Services.AddSingleton<StateTracker>();
builder.Services.AddHostedService<MixerHost>();
builder.Services.AddHostedService<DeviceRenameHost>(); // after MixerHost, so devices are mapped before names are re-applied

var app = builder.Build();

// One instance per port. Runs before app.Run(), so no audio stream is opened by a second launch. Test hosts (TestServer) skip it.
if (app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>() 
        .GetType().Name.StartsWith("KestrelServer", StringComparison.Ordinal)) // KestrelServerImpl; internal, so match by name
{
    var opts = app.Services.GetRequiredService<IOptions<MixerHostOptions>>().Value;
    var existing = $"http://127.0.0.1:{opts.Port}/";
    switch (await SingleInstance.CheckAsync(opts.Port))
    {
        case StartupCheck.AlreadyRunning:
            Console.WriteLine($"audiomixer is already running at {existing}" + (opts.OpenBrowser ? " - opening it" : ""));
            if (opts.OpenBrowser)
            {
                try { Process.Start(new ProcessStartInfo(existing) { UseShellExecute = true }); }
                catch (Exception ex) { Console.Error.WriteLine($"Could not open the browser: {ex.Message}"); }
            }
            return MixerHostOptions.ExitOk;
        case StartupCheck.PortBusy:
            Console.Error.WriteLine($"audiomixer cannot start: port {opts.Port} is in use by another program. Free it, or pick another port with --port <number>.");
            return MixerHostOptions.ExitPortBusy;
    }
}

app.UseMiddleware<ProblemMiddleware>();
app.UseMiddleware<SameOriginMiddleware>();
app.UseMiddleware<ApiTokenMiddleware>();
app.UseMiddleware<DuplicatePropertyMiddleware>(); // a JSON body with a repeated property is 400 bad_request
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
    if (app.Services.GetRequiredService<MixerService>().RoutingSimulated)
        app.Logger.LogWarning("App routing is SIMULATED ({Why}): routes are kept in memory for this launch only; Windows per-app devices are never changed.",
            o.FakeRouting ? "--fake-routing" : "implied by --no-audio");
    if (o.RenameHelperDisabledReason is { } helperOff)
        app.Logger.LogWarning("Rename helper DISABLED ({Why}): this instance will not contact it and cannot rename Windows devices.", helperOff);
    else if (o.AllowRenameHelper && (!o.Audio || o.FakeRouting))
        app.Logger.LogWarning("Rename helper ENABLED by --allow-rename-helper on a dev instance: renames affect REAL Windows devices.");
    else
        app.Logger.LogInformation("Rename helper enabled: device renames reach the Windows helper service.");
    app.Logger.LogInformation("API token {Token} ({Source}). The UI gets it automatically; other clients need --token or AUDIOMIXER_TOKEN to know it.",
        token.Masked, token.IsOverride ? "from --token/AUDIOMIXER_TOKEN" : "random for this launch");
    if (o.OpenBrowser)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { app.Logger.LogWarning(ex, "Could not open the browser"); }
    }
});

app.Run();
return 0;

/// <summary>Entry point; public so WebApplicationFactory can host it in tests.</summary>
public partial class Program;
