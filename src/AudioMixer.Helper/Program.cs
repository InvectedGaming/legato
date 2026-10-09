using System.IO.Pipes;
using System.Security.Principal;
using AudioMixer.Helper;
using AudioMixer.Helper.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// audiomixer device-rename helper.
//   (no arguments)   run as the Windows service "AudioMixerHelper" (LocalSystem). Installed by scripts\install-helper.ps1.
//   --restore-all    client mode: ask the running service to restore every name it changed (used by uninstall-helper.ps1).
//   --ping           client mode: print the service version.
// The service performs exactly one kind of change: the device description of a Virtual Audio Cable line endpoint.

if (args.Length == 1 && args[0] is "--restore-all" or "--ping")
    return await ClientMode(args[0] == "--ping" ? HelperRequest.Ping() : HelperRequest.RestoreAll());
if (args.Length > 0)
{
    Console.Error.WriteLine("Usage: AudioMixer.Helper.exe [--ping | --restore-all]");
    return 2;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "AudioMixerHelper");
builder.Services.AddSingleton<IEndpointStore, MmEndpointStore>();
builder.Services.AddSingleton<IEndpointNameWriter, PropertyStoreNameWriter>();
builder.Services.AddSingleton<IOriginalsStore>(_ => new OriginalsFileStore(OriginalsFileStore.DefaultPath, applyAcl: true));
builder.Services.AddSingleton<IAuditLog, EventLogAudit>();
builder.Services.AddSingleton(sp => new RenameHandler(
    sp.GetRequiredService<IEndpointStore>(), sp.GetRequiredService<IEndpointNameWriter>(),
    sp.GetRequiredService<IOriginalsStore>(), sp.GetRequiredService<IAuditLog>()));
builder.Services.AddHostedService<PipeServer>();
await builder.Build().RunAsync();
return 0;

static async Task<int> ClientMode(HelperRequest request)
{
    try
    {
        using var pipe = new NamedPipeClientStream(".", HelperProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await pipe.ConnectAsync(cts.Token);
        await HelperProtocol.WriteFrameAsync(pipe, request, cts.Token);
        var body = await HelperProtocol.ReadFrameAsync(pipe, HelperProtocol.MaxResponseBytes, cts.Token);
        var r = System.Text.Json.JsonSerializer.Deserialize<HelperResponse>(body, HelperProtocol.Json)!;
        Console.WriteLine($"helper {r.HelperVersion} ({r.Method}): {(r.Ok ? "ok" : r.Code + ": " + r.Message)}");
        foreach (var c in r.Changes) Console.WriteLine($"  {c.EndpointId}: \"{c.PreviousName}\" -> \"{c.Name}\"");
        return r.Ok ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"The helper service is not reachable: {ex.Message}");
        return 3;
    }
}
