using AudioMixer.Helper.Protocol;

namespace AudioMixer.Helper;

/// <summary>
/// The helper's only logic: validate one request and perform it. Transport-free so it is tested with fakes.
/// Rules:
/// - The target is re-read from Windows on every request. It must exist and its device path must contain the VAC driver GUID.
/// - Rename only touches VAC line endpoints: the description is "Line N", or the helper renamed it before (original stored).
/// - Names follow <see cref="NameRules"/>; driver labels ("Line 3") are refused so the app's line mapping cannot be confused.
/// - The original name is stored before the first write, so restore always has it.
/// - Mutating ops are rate-limited separately from pings, per client SID. Every change and every rejection is audited
///   (the audit sink caps rejections, see <see cref="RateLimitedAudit"/>).
/// </summary>
public sealed class RenameHandler
{
    public const string VacDriverGuid = "83ed7f0e-2028-4956-b0b4-39c76fdaef1d";

    private readonly IEndpointStore _endpoints;
    private readonly IEndpointNameWriter _writer;
    private readonly IOriginalsStore _originals;
    private readonly IAuditLog _audit;
    private readonly PerClientLimiter _mutations;
    private readonly PerClientLimiter _pings;
    private readonly object _gate = new();

    /// <param name="mutations">Creates each client's limiter for rename/restore (default 24 per minute).</param>
    /// <param name="pings">Creates each client's limiter for ping (default 120 per minute).</param>
    public RenameHandler(IEndpointStore endpoints, IEndpointNameWriter writer, IOriginalsStore originals, IAuditLog audit,
        Func<SlidingWindowLimiter>? mutations = null, Func<SlidingWindowLimiter>? pings = null)
    {
        _endpoints = endpoints;
        _writer = writer;
        _originals = originals;
        _audit = audit;
        // 6 lines x 2 endpoints = 12 writes per full rename; allow two full passes per minute.
        _mutations = new PerClientLimiter(mutations ?? (() => new SlidingWindowLimiter(24, TimeSpan.FromMinutes(1))));
        _pings = new PerClientLimiter(pings ?? (() => new SlidingWindowLimiter(120, TimeSpan.FromMinutes(1))));
    }

    public static string HelperVersion => typeof(RenameHandler).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static bool IsVac(HelperEndpoint e) =>
        e.DevicePath is not null && e.DevicePath.Contains(VacDriverGuid, StringComparison.OrdinalIgnoreCase);

    /// <summary>Handles one raw request frame body.</summary>
    public HelperResponse Handle(ReadOnlySpan<byte> body, ClientInfo client)
    {
        HelperRequest request;
        try
        {
            request = HelperProtocol.ParseRequest(body);
        }
        catch (ProtocolException ex)
        {
            return Reject(ex.Code, ex.Message, client, "request");
        }
        return Handle(request, client);
    }

    public HelperResponse Handle(HelperRequest r, ClientInfo client)
    {
        var limiter = r.Op == HelperOps.Ping ? _pings : _mutations;
        if (!limiter.TryAcquire(client.Sid ?? "unknown"))
        {
            _audit.Write(AuditKind.RateLimited, $"Rate limit hit for '{r.Op}' from {client}.");
            return Error(HelperErrors.RateLimited, "Too many requests; try again in a minute.");
        }
        try
        {
            lock (_gate)
            {
                return r.Op switch
                {
                    HelperOps.Ping => HelperResponse.Success(HelperVersion, _writer.Method),
                    HelperOps.Rename => Rename(r.EndpointId!, r.Name!, client),
                    HelperOps.Restore => Restore(r.EndpointId!, client),
                    HelperOps.RestoreAll => RestoreAll(client),
                    _ => Reject(HelperErrors.BadRequest, "Unknown op.", client, r.Op),
                };
            }
        }
        catch (Exception ex)
        {
            _audit.Write(AuditKind.Failed, $"'{r.Op}' on {r.EndpointId ?? "-"} from {client} failed: {ex.GetType().Name} 0x{ex.HResult:X8}.");
            return Error(HelperErrors.Failed, $"Windows refused the change ({ex.GetType().Name}, 0x{ex.HResult:X8}).");
        }
    }

    private HelperResponse Rename(string id, string rawName, ClientInfo client)
    {
        NameRules.TryNormalize(rawName, out var name, out _); // already validated by ParseRequest
        var ep = _endpoints.Find(id);
        if (ep is null) return Reject(HelperErrors.NotFound, "No such endpoint.", client, id);
        if (!IsVac(ep)) return Reject(HelperErrors.NotVac, "Only Virtual Audio Cable endpoints can be renamed.", client, id);
        var original = _originals.Get(id);
        if (original is null && !NameRules.IsLineLabel(ep.DeviceDescription))
            return Reject(HelperErrors.NotVac, "Only Virtual Audio Cable line endpoints (\"Line N\") can be renamed.", client, id);
        var originalName = original?.Name ?? ep.DeviceDescription!.Trim();
        if (NameRules.IsDriverLabel(name) && !string.Equals(name, originalName, StringComparison.OrdinalIgnoreCase))
            return Reject(HelperErrors.InvalidName, "Driver labels such as \"Line 3\" are reserved; use restore to go back to the original name.", client, id);

        if (original is null) _originals.Set(id, new OriginalName(originalName, ep.IsRender, DateTime.UtcNow));
        var previous = ep.DeviceDescription ?? string.Empty;
        if (!string.Equals(previous, name, StringComparison.Ordinal)) _writer.SetDeviceDescription(id, name);
        _audit.Write(AuditKind.Renamed, $"Renamed {(ep.IsRender ? "playback" : "recording")} endpoint {id} from \"{previous}\" to \"{name}\" (original \"{originalName}\", {client}).");
        return HelperResponse.Success(HelperVersion, _writer.Method, [new EndpointNameChange(id, previous, name, originalName)]);
    }

    private HelperResponse Restore(string id, ClientInfo client)
    {
        var original = _originals.Get(id);
        if (original is null) return Reject(HelperErrors.NotRenamed, "The helper has not renamed this endpoint.", client, id);
        var ep = _endpoints.Find(id);
        if (ep is null) return Reject(HelperErrors.NotFound, "No such endpoint.", client, id);
        if (!IsVac(ep)) return Reject(HelperErrors.NotVac, "Only Virtual Audio Cable endpoints can be renamed.", client, id);
        var change = RestoreOne(ep, original);
        _audit.Write(AuditKind.Restored, $"Restored endpoint {id} from \"{change.PreviousName}\" to \"{change.Name}\" ({client}).");
        return HelperResponse.Success(HelperVersion, _writer.Method, [change]);
    }

    private HelperResponse RestoreAll(ClientInfo client)
    {
        var changes = new List<EndpointNameChange>();
        var failures = new List<string>();
        foreach (var (id, original) in _originals.All())
        {
            var ep = _endpoints.Find(id);
            if (ep is null)
            {
                // The endpoint is gone (driver removed); nothing to restore, so forget it.
                _originals.Remove(id);
                continue;
            }
            if (!IsVac(ep))
            {
                failures.Add($"{id}: not a VAC endpoint");
                continue;
            }
            try { changes.Add(RestoreOne(ep, original)); }
            catch (Exception ex) { failures.Add($"{id}: 0x{ex.HResult:X8}"); }
        }
        _audit.Write(failures.Count == 0 ? AuditKind.Restored : AuditKind.Failed,
            $"Restore all: {changes.Count} endpoint(s) restored, {failures.Count} failed{(failures.Count > 0 ? " (" + string.Join("; ", failures) + ")" : "")} ({client}).");
        return failures.Count == 0
            ? HelperResponse.Success(HelperVersion, _writer.Method, changes)
            : new HelperResponse(false, HelperErrors.Failed, $"{failures.Count} endpoint(s) could not be restored: {string.Join("; ", failures)}",
                HelperVersion, _writer.Method, changes);
    }

    private EndpointNameChange RestoreOne(HelperEndpoint ep, OriginalName original)
    {
        var previous = ep.DeviceDescription ?? string.Empty;
        if (!string.Equals(previous, original.Name, StringComparison.Ordinal)) _writer.SetDeviceDescription(ep.Id, original.Name);
        _originals.Remove(ep.Id);
        return new EndpointNameChange(ep.Id, previous, original.Name, original.Name);
    }

    private HelperResponse Reject(string code, string message, ClientInfo client, string target)
    {
        // Only the code and validated ids reach the log; raw request text never does.
        var safeTarget = EndpointIdRules.IsWellFormed(target) || target is HelperOps.Ping or HelperOps.Rename or HelperOps.Restore or HelperOps.RestoreAll or "request" ? target : "?";
        _audit.Write(AuditKind.Rejected, $"Rejected ({code}) {safeTarget} from {client}: {message}");
        return Error(code, message);
    }

    private HelperResponse Error(string code, string message) => HelperResponse.Error(HelperVersion, _writer.Method, code, message);
}
