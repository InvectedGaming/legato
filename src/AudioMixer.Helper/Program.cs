using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using AudioMixer.Helper;
using AudioMixer.Helper.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// audiomixer device-rename helper.
//   (no arguments)      run as the Windows service "AudioMixerHelper" (LocalSystem). Installed by scripts\install-helper.ps1.
//   --restore-all       client mode: ask the running service to restore every name it changed (used by uninstall-helper.ps1).
//   --ping              client mode: print the service version.
//   --read-name <id>    read-only: print an endpoint's current description as JSON (uninstall-helper.ps1 uses it to
//                       check that the restore really happened). Does not talk to the service.
// Client modes first check that the pipe is served by the installed service running as LocalSystem.
// The service performs exactly one kind of change: the device description of a Virtual Audio Cable line endpoint.

if (args.Length == 1 && args[0] is "--restore-all" or "--ping")
    return await ClientMode(args[0] == "--ping" ? HelperRequest.Ping() : HelperRequest.RestoreAll());
if (args.Length == 2 && args[0] == "--read-name")
    return ReadName(args[1]);
if (args.Length > 0)
{
    Console.Error.WriteLine("Usage: AudioMixer.Helper.exe [--ping | --restore-all | --read-name <endpointId>]");
    return 2;
}

// The service serves exactly one account, recorded at install time. No configuration, no service.
var eventLog = new EventLogAudit();
SecurityIdentifier allowedUser;
try
{
    allowedUser = ServiceConfig.ReadAllowedUser();
}
catch (Exception ex)
{
    eventLog.Write(AuditKind.Failed, "Not starting: " + ex.Message);
    Console.Error.WriteLine(ex.Message);
    return 1;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = HelperInstall.ServiceName);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<IEndpointStore, MmEndpointStore>();
builder.Services.AddSingleton<IEndpointNameWriter, PropertyStoreNameWriter>();
builder.Services.AddSingleton<IAuditLog>(_ => new RateLimitedAudit(eventLog, flushTimer: true));
builder.Services.AddSingleton<IOriginalsStore>(sp =>
{
    var audit = sp.GetRequiredService<IAuditLog>();
    return new OriginalsFileStore(OriginalsFileStore.DefaultPath, applyAcl: true, onInvalid: m => audit.Write(AuditKind.Failed, m));
});
builder.Services.AddSingleton(sp => new RenameHandler(
    sp.GetRequiredService<IEndpointStore>(), sp.GetRequiredService<IEndpointNameWriter>(),
    sp.GetRequiredService<IOriginalsStore>(), sp.GetRequiredService<IAuditLog>()));
builder.Services.AddHostedService(sp => new PipeServer(sp.GetRequiredService<RenameHandler>(), sp.GetRequiredService<IAuditLog>(),
    sp.GetRequiredService<ILogger<PipeServer>>(), allowedUser));
await builder.Build().RunAsync();
return 0;

static async Task<int> ClientMode(HelperRequest request)
{
    try
    {
        using var pipe = new NamedPipeClientStream(".", HelperProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await pipe.ConnectAsync(cts.Token);
        // Nothing is sent, and no reply is trusted, until the server is the installed service running as LocalSystem.
        new WindowsHelperServerVerifier().Verify(pipe);
        await HelperProtocol.WriteFrameAsync(pipe, request, cts.Token);
        var body = await HelperProtocol.ReadFrameAsync(pipe, HelperProtocol.MaxResponseBytes, cts.Token);
        var r = JsonSerializer.Deserialize<HelperResponse>(body, HelperProtocol.Json)!;
        // Error replies carry no method (it is only reported once the request is accepted).
        var method = string.IsNullOrEmpty(r.Method) ? "" : $" ({r.Method})";
        Console.WriteLine($"helper {r.HelperVersion}{method}: {(r.Ok ? "ok" : r.Code + ": " + r.Message)}");
        foreach (var c in r.Changes) Console.WriteLine($"  {c.EndpointId}: \"{c.PreviousName}\" -> \"{c.Name}\"");
        // Exit codes (install-helper.ps1 reads them): 0 ok, 1 refused for another reason, 3 unreachable, 4 untrusted server,
        // 5 refused because this account is not the one the service serves.
        return r.Ok ? 0 : r.Code == HelperErrors.Forbidden ? 5 : 1;
    }
    catch (HelperServerUntrustedException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 4;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"The helper service is not reachable: {ex.Message}");
        return 3;
    }
}

static int ReadName(string endpointId)
{
    if (!EndpointIdRules.IsWellFormed(endpointId))
    {
        Console.Error.WriteLine("Not an endpoint id.");
        return 2;
    }
    try
    {
        var ep = new MmEndpointStore().Find(endpointId);
        // JSON with non-ASCII escaped, so the caller's console code page cannot change the text.
        Console.WriteLine(JsonSerializer.Serialize(new { id = endpointId, found = ep is not null, name = ep?.DeviceDescription }));
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Could not read the endpoint: {ex.Message}");
        return 3;
    }
}
