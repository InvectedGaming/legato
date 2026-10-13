using AudioMixer.Engine.DeviceNames;
using AudioMixer.Engine.Devices;
using AudioMixer.Helper;
using AudioMixer.Helper.Protocol;
using AudioMixer.Tests.Api;

namespace AudioMixer.Tests.Helper;

/// <summary>Endpoint store over a list (no Windows calls).</summary>
public sealed class ListEndpointStore : IEndpointStore
{
    private readonly Func<IEnumerable<HelperEndpoint>> _source;

    public ListEndpointStore(Func<IEnumerable<HelperEndpoint>> source) => _source = source;

    public ListEndpointStore(params HelperEndpoint[] endpoints) : this(() => endpoints) { }

    public HelperEndpoint? Find(string endpointId) => _source().FirstOrDefault(e => string.Equals(e.Id, endpointId, StringComparison.OrdinalIgnoreCase));

    public static ListEndpointStore Over(FakeEndpoints eps) =>
        new(() => eps.GetEndpoints().Select(e => new HelperEndpoint(e.Id, e.DeviceDescription, "{2}." + e.DevicePath, e.Flow == EndpointFlow.Render)));
}

/// <summary>Records writes; optionally applies them to a <see cref="FakeEndpoints"/> like Windows would; can be told to fail.</summary>
public sealed class RecordingWriter : IEndpointNameWriter
{
    private readonly FakeEndpoints? _apply;
    private readonly Dictionary<string, string>? _descriptions;

    public RecordingWriter(FakeEndpoints? apply = null, Dictionary<string, string>? descriptions = null)
    {
        _apply = apply;
        _descriptions = descriptions;
    }

    public List<(string Id, string Name)> Writes { get; } = new();
    public bool Fail { get; set; }

    public string Method => "fake";

    public void SetDeviceDescription(string endpointId, string name)
    {
        if (Fail) throw new UnauthorizedAccessException("Access is denied.");
        lock (Writes) Writes.Add((endpointId, name));
        _apply?.SetDescription(endpointId, name);
        if (_descriptions is not null) _descriptions[endpointId] = name;
    }
}

public sealed class MemoryOriginals : IOriginalsStore
{
    private readonly Dictionary<string, OriginalName> _d = new(StringComparer.OrdinalIgnoreCase);

    public OriginalName? Get(string endpointId) { lock (_d) return _d.GetValueOrDefault(endpointId); }
    public void Set(string endpointId, OriginalName original) { lock (_d) _d[endpointId] = original; }
    public void Remove(string endpointId) { lock (_d) _d.Remove(endpointId); }
    public IReadOnlyDictionary<string, OriginalName> All() { lock (_d) return new Dictionary<string, OriginalName>(_d); }
}

public sealed class ListAudit : IAuditLog
{
    public List<(AuditKind Kind, string Message)> Entries { get; } = new();

    public void Write(AuditKind kind, string message)
    {
        lock (Entries) Entries.Add((kind, message));
    }
}

/// <summary>
/// The app's view of the helper in API tests: the real <see cref="RenameHandler"/> (validation, originals, rate limits)
/// over the fake endpoints, with the request going through the real JSON codec. <see cref="Installed"/> = false behaves
/// like a missing service.
/// </summary>
public sealed class FakeRenameHelper : IRenameHelperClient
{
    public FakeRenameHelper(FakeEndpoints endpoints)
    {
        Writer = new RecordingWriter(endpoints);
        Handler = new RenameHandler(ListEndpointStore.Over(endpoints), Writer, Originals, Audit);
    }

    public bool Installed { get; set; }
    /// <summary>Answers every request with "forbidden", like a helper installed for another account.</summary>
    public bool Refuses { get; set; }
    public RecordingWriter Writer { get; }
    public MemoryOriginals Originals { get; } = new();
    public ListAudit Audit { get; } = new();
    public RenameHandler Handler { get; }
    public List<HelperRequest> Requests { get; } = new();

    public Task<HelperResponse> SendAsync(HelperRequest request, CancellationToken ct = default)
    {
        if (!Installed) throw new HelperUnavailableException("The rename helper service is not running. Install it in two steps: run scripts\\publish-helper.ps1 in a normal PowerShell, then scripts\\install-helper.ps1 -ManifestSha256 <hash> as administrator.");
        lock (Requests) Requests.Add(request);
        if (Refuses) return Task.FromResult(HelperResponse.Error(RenameHandler.HelperVersion, "", HelperErrors.Forbidden, "This helper only serves the user who installed it."));
        var frame = HelperProtocol.Encode(request);
        return Task.FromResult(Handler.Handle(frame.AsSpan(4), new ClientInfo(1234, "TEST\\user")));
    }
}

/// <summary>Collects log lines (with exceptions) for assertions and diagnostics.</summary>
public sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
{
    public List<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Lines) Lines.Add($"{logLevel}: {formatter(state, exception)} {exception}");
    }
}

/// <summary>
/// Server check for tests, where the server runs as the test user, not SYSTEM. With an expected owner it reads the real pipe
/// facts (server pid and pipe owner) and requires this process and that owner; without one it accepts any server.
/// Can be told to reject everything.
/// </summary>
public sealed class TestServerVerifier : IHelperServerVerifier
{
    private readonly System.Security.Principal.SecurityIdentifier? _owner;

    public TestServerVerifier(System.Security.Principal.SecurityIdentifier? expectedOwner = null) => _owner = expectedOwner;

    public bool Reject { get; init; }
    public PipeServerFacts? LastFacts { get; private set; }

    public void Verify(System.IO.Pipes.NamedPipeClientStream pipe)
    {
        if (Reject) throw new HelperServerUntrustedException("test: not the helper service");
        if (_owner is null) return;
        var facts = LastFacts = WindowsHelperServerVerifier.ReadPipeFacts(pipe.SafePipeHandle);
        if (facts.ServerProcessId != (uint)Environment.ProcessId) throw new HelperServerUntrustedException($"server pid {facts.ServerProcessId}");
        if (facts.PipeOwnerSid != _owner.Value) throw new HelperServerUntrustedException($"pipe owner {facts.PipeOwnerSid}");
    }
}

/// <summary>Client identity for tests: returns a fixed SID and counts calls (it is only called after a request frame was read).</summary>
public sealed class FixedClientIdentity(System.Security.Principal.SecurityIdentifier? sid) : IPipeClientIdentity
{
    public int Calls;

    public System.Security.Principal.SecurityIdentifier? GetClientSid(System.IO.Pipes.NamedPipeServerStream pipe)
    {
        Interlocked.Increment(ref Calls);
        return sid;
    }
}
