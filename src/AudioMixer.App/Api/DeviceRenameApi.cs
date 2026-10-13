using AudioMixer.Engine;
using AudioMixer.Engine.DeviceNames;
using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Model;
using AudioMixer.Helper.Protocol;

namespace AudioMixer.App.Api;

/// <summary>
/// Windows device names of the virtual cables. The privileged write is done by the optional helper service
/// (AudioMixer.Helper, LocalSystem); these routes only talk to it through <see cref="DeviceRenameService"/>.
/// </summary>
public static class DeviceRenameApi
{
    public static void MapDeviceRename(this RouteGroupBuilder api)
    {
        api.MapGet("/device-names", async (DeviceRenameService svc, StateTracker t, CancellationToken ct) =>
            {
                await svc.CheckAsync(ct); // fresh ping, so a just-installed helper shows up
                return TypedResults.Ok(t.Publish().DeviceNames);
            })
            .WithName("getDeviceNames").WithTags("DeviceNames").WithSummary("Windows names of the virtual cables and the rename helper status (pings the helper)");

        api.MapPatch("/device-names", (DeviceNamesUpdate body, DeviceRenameService svc, StateTracker t) =>
            {
                if (body.ReapplyOnStart is { } r) svc.SetReapplyOnStart(r);
                return TypedResults.Ok(t.Publish().DeviceNames);
            })
            .WithName("updateDeviceNames").WithTags("DeviceNames").WithSummary("Change device-name settings (re-apply at start)")
            .ProducesProblem(400);

        api.MapPost("/channels/{channelId}/rename-device", async (string channelId, DeviceRenameRequest body, DeviceRenameService svc,
                StateTracker t, CancellationToken ct) =>
            {
                if (!ApiMapper.TryParseChannel(channelId, out var id)) throw ApiException.NotFound($"Unknown channel '{channelId}'.");
                return TypedResults.Ok(await Rename(ApiMapper.ToEngine(id), body, svc, t, ct));
            })
            .WithName("renameChannelDevice").WithTags("DeviceNames")
            .WithSummary("Rename the channel's cable in Windows (playback and recording endpoint), or restore the driver name. Needs the helper.")
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(429).ProducesProblem(502).ProducesProblem(503);

        api.MapPost("/master/streaming/rename-device", async (DeviceRenameRequest body, DeviceRenameService svc, StateTracker t, CancellationToken ct) =>
                TypedResults.Ok(await Rename(ChannelId.Stream, body, svc, t, ct)))
            .WithName("renameStreamingDevice").WithTags("DeviceNames")
            .WithSummary("Rename the streaming mix's cable in Windows, or restore the driver name. Needs the helper.")
            .ProducesProblem(400).ProducesProblem(409).ProducesProblem(429).ProducesProblem(502).ProducesProblem(503);
    }

    private static async Task<DeviceRenameResult> Rename(ChannelId channel, DeviceRenameRequest body, DeviceRenameService svc, StateTracker t, CancellationToken ct)
    {
        var restore = body.Restore == true;
        var v = new Validator();
        if (restore && body.Name is not null) v.Add("name", "Omit name when restore is true.");
        if (!restore && body.Name is not null)
        {
            if (!NameRules.TryNormalize(body.Name, out var n, out var why)) v.Add("name", why);
            else if (NameRules.IsDriverLabel(n)) v.Add("name", "Driver labels such as \"Line 3\" are reserved; use restore.");
        }
        v.ThrowIfAny();
        LineRenameResultDto r;
        try { r = await svc.RenameAsync(channel, body.Name, restore, ct); }
        catch (Exception ex) when (ex is ArgumentException or HelperRejectedException { Code: HelperErrors.InvalidName })
        {
            // The name was omitted and the channel's display name is not a valid Windows name, or the helper rejected the name:
            // still a validation problem with the name field (docs/API.md "Errors"), never bad_request (which means a malformed body).
            throw new ApiException(400, ProblemCodes.ValidationFailed, "One or more fields are invalid.",
                new Dictionary<string, string[]> { ["name"] = [ex.Message] });
        }
        var names = t.Publish().DeviceNames;
        return new DeviceRenameResult(r.Line, Target(r.Channel), r.Name,
            r.Endpoints.Select(e => new RenamedEndpoint(e.EndpointId, e.Flow == EndpointFlow.Render ? StreamDirection.Render : StreamDirection.Capture,
                e.PreviousName, e.Name)).ToList(),
            names);
    }

    public static string Target(ChannelId c) => c == ChannelId.Stream ? "streaming" : ApiMapper.WireName(ApiMapper.ToApi(c));

    public static DeviceNames Map(DeviceNamesDto d) => new(
        d.Helper.Available, d.Helper.Version, d.Helper.Method, d.Helper.Available ? null : d.Helper.Error, d.ReapplyOnStart, NameRules.MaxLength,
        d.Lines.Select(l => new DeviceNameLine(l.Line, Target(l.Channel), l.PlaybackName, l.RecordingName, l.AppliedName, l.UpToDate)).ToList());

    /// <summary>Helper errors to problem+json: missing = 503 helper_unavailable, rate limit = 429, refused target = 409, bad name = 400, Windows failure = 502.</summary>
    public static bool TryMapProblem(Exception ex, out int status, out string code)
    {
        (status, code) = ex switch
        {
            HelperUnavailableException => (503, ProblemCodes.HelperUnavailable),
            HelperRejectedException { Code: HelperErrors.RateLimited } => (429, ProblemCodes.RateLimited),
            HelperRejectedException { Code: HelperErrors.InvalidName } => (400, ProblemCodes.ValidationFailed), // only reached outside Rename, which adds errors
            HelperRejectedException { Code: HelperErrors.Failed } => (502, ProblemCodes.HelperFailed),
            HelperRejectedException => (409, ProblemCodes.Conflict),
            _ => (0, ""),
        };
        return status != 0;
    }
}

/// <summary>Pings the helper at start and every 15 s, and re-applies stored names once it is reachable.</summary>
public sealed class DeviceRenameHost : BackgroundService
{
    private readonly DeviceRenameService _service;
    private readonly ILogger<DeviceRenameHost> _logger;
    private readonly TimeSpan _interval;

    public DeviceRenameHost(DeviceRenameService service, ILogger<DeviceRenameHost> logger, Microsoft.Extensions.Options.IOptions<MixerHostOptions> options)
    {
        _service = service;
        _logger = logger;
        _interval = TimeSpan.FromMilliseconds(Math.Max(100, options.Value.HelperPollMs));
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var reapplied = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var status = await _service.CheckAsync(ct);
                    if (status.Available && !reapplied)
                    {
                        reapplied = true;
                        var n = await _service.ReapplyAsync(ct);
                        if (n > 0) _logger.LogInformation("Re-applied the Windows names of {Count} cable line(s)", n);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Rename helper check failed");
                }
                await Task.Delay(_interval, ct);
            }
        }
        catch (OperationCanceledException) { }
    }
}
