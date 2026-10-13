using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using AudioMixer.Helper.Protocol;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AudioMixer.Helper;

/// <summary>
/// Pipe DACL. Protected (no inherited entries):
/// - deny NETWORK (S-1-5-2) everything: remote (SMB) clients carry this SID;
/// - allow SYSTEM full control;
/// - allow the one configured user account (the user who installed the helper) read/write/synchronize only.
/// Nobody else gets FILE_CREATE_PIPE_INSTANCE, so no other process can add an instance to this pipe name.
/// The owner is SYSTEM (or the test account). Clients check it: a non-elevated process cannot create a pipe owned by
/// SYSTEM or Administrators.
/// </summary>
public static class PipeAcl
{
    public const PipeAccessRights ClientRights = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;

    /// <param name="allowedUser">The only client account (from the service configuration).</param>
    /// <param name="serverAccount">
    /// Account the server runs as, when it is not SYSTEM (tests run as the current user). It gets full control so it can
    /// create pipe instances, and owns the pipe. The service passes null: SYSTEM is already in the list and owns the pipe.
    /// </param>
    public static PipeSecurity Build(SecurityIdentifier allowedUser, SecurityIdentifier? serverAccount = null)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var s = new PipeSecurity();
        s.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        s.SetOwner(serverAccount ?? system);
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        s.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        if (allowedUser != system && allowedUser != serverAccount)
            s.AddAccessRule(new PipeAccessRule(allowedUser, ClientRights, AccessControlType.Allow));
        if (serverAccount is not null && serverAccount != system)
            s.AddAccessRule(new PipeAccessRule(serverAccount, PipeAccessRights.FullControl, AccessControlType.Allow));
        return s;
    }

    /// <summary>The DACL in SDDL form (for tests and the startup log).</summary>
    public static string Sddl(PipeSecurity s) => s.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
}

/// <summary>Who is at the other end of a connected pipe.</summary>
public interface IPipeClientIdentity
{
    /// <summary>The client's account SID, or null if it cannot be read. Called after the request has been read.</summary>
    SecurityIdentifier? GetClientSid(NamedPipeServerStream pipe);
}

/// <summary>
/// Reads the client SID with ImpersonateNamedPipeClient (the client connects at Identification level, so the token can only be
/// queried, never used to act), then reverts at once. The SID comes from the connection's own token, so it cannot be raced
/// the way a process-id lookup can. The SID is the token's TokenUser (never TokenOwner, which is BUILTIN\Administrators for
/// an elevated admin), so the installing user's elevated and non-elevated sessions both match, and nobody else does.
///
/// While a thread impersonates an Identification-level token, every access check made on its behalf fails, including the
/// file opens behind an assembly load. So the impersonation window contains native calls only (warmed up in the static
/// constructor, so no marshalling stub is built inside the window): impersonate, open the thread token as self, revert.
/// The token is read after reverting. An earlier version ran WindowsIdentity.GetCurrent inside the window; in a fresh
/// service process its first use loaded System.Collections there, the load failed, and every client was refused.
/// </summary>
public sealed class ImpersonationClientIdentity : IPipeClientIdentity
{
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenUser = 1;

    static ImpersonationClientIdentity()
    {
        // Warm-up: bind every P/Invoke used inside the impersonation window. These calls fail harmlessly or do nothing.
        _ = ImpersonateNamedPipeClient(IntPtr.Zero);
        if (OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, 1, out var t) != 0) CloseHandle(t);
        _ = RevertToSelf(); // not impersonating: no-op
    }

    public SecurityIdentifier? GetClientSid(NamedPipeServerStream pipe)
    {
        var token = OpenClientToken(pipe);
        if (token == IntPtr.Zero) return null;
        try
        {
            return TokenUserSid(token);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    /// <summary>The client's token (TOKEN_QUERY), or zero. Only native calls run while impersonating.</summary>
    private static IntPtr OpenClientToken(NamedPipeServerStream pipe)
    {
        var handle = pipe.SafePipeHandle;
        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            var token = IntPtr.Zero;
            if (ImpersonateNamedPipeClient(handle.DangerousGetHandle()) == 0) return IntPtr.Zero;
            try
            {
                // OpenAsSelf: the access check uses the service's own token, not the Identification-level client token.
                if (OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, 1, out token) == 0) token = IntPtr.Zero;
            }
            finally
            {
                // Never keep running as the client.
                if (RevertToSelf() == 0) Environment.FailFast("RevertToSelf failed after ImpersonateNamedPipeClient.");
            }
            return token;
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
    }

    /// <summary>The token's user SID (TokenUser), or null.</summary>
    public static SecurityIdentifier? TokenUserSid(IntPtr token)
    {
        GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out var size);
        if (size == 0) return null;
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetTokenInformation(token, TokenUser, buffer, size, out _) == 0) return null;
            // TOKEN_USER { SID_AND_ATTRIBUTES User { PSID Sid; DWORD Attributes; } }
            return new SecurityIdentifier(Marshal.ReadIntPtr(buffer));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // Blittable signatures (int for BOOL, no SetLastError) so the calls need no marshalling.
    [DllImport("advapi32.dll")]
    private static extern int ImpersonateNamedPipeClient(IntPtr pipe);

    [DllImport("advapi32.dll")]
    private static extern int RevertToSelf();

    [DllImport("advapi32.dll")]
    private static extern int OpenThreadToken(IntPtr thread, uint desiredAccess, int openAsSelf, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern int CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll")]
    private static extern int GetTokenInformation(IntPtr token, int infoClass, IntPtr info, uint length, out uint returnLength);
}

/// <summary>
/// Serves <see cref="HelperProtocol.PipeName"/>. One request per connection.
/// - Several listeners (default 4) serve connections concurrently, so a slow or stalled client holds one listener only.
/// - Each connection has one deadline (default 5 s) covering the read, the reply and the wait for the client to close.
///   All I/O is asynchronous and is cancelled at the deadline or at service stop, so stop always finishes promptly.
/// - The client's SID (from its token) must be the configured user; anyone else gets "forbidden".
/// - The pipe name is never left free: each listener creates its next instance before closing the current one, and an
///   instance created while none of ours exists uses FILE_FLAG_FIRST_PIPE_INSTANCE, so the service fails rather than join a
///   pipe someone else created.
/// </summary>
public sealed class PipeServer : BackgroundService
{
    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(5);
    public const int DefaultListeners = 4;

    private readonly RenameHandler _handler;
    private readonly ILogger<PipeServer> _logger;
    private readonly IAuditLog _audit;
    private readonly string _pipeName;
    private readonly PipeSecurity _security;
    private readonly SecurityIdentifier _allowedClient;
    private readonly IPipeClientIdentity _identity;
    private readonly TimeSpan _deadline;
    private readonly int _listeners;
    private int _live;

    public PipeServer(RenameHandler handler, IAuditLog audit, ILogger<PipeServer> logger, SecurityIdentifier allowedClient)
        : this(handler, audit, logger, HelperProtocol.PipeName, PipeAcl.Build(allowedClient), allowedClient) { }

    public PipeServer(RenameHandler handler, IAuditLog audit, ILogger<PipeServer> logger, string pipeName, PipeSecurity security,
        SecurityIdentifier allowedClient, IPipeClientIdentity? identity = null, TimeSpan? deadline = null, int listeners = DefaultListeners)
    {
        _handler = handler;
        _audit = audit;
        _logger = logger;
        _pipeName = pipeName;
        _security = security;
        _allowedClient = allowedClient;
        _identity = identity ?? new ImpersonationClientIdentity();
        _deadline = deadline ?? DefaultDeadline;
        _listeners = Math.Clamp(listeners, 1, 32);
    }

    /// <summary>Set once the first pipe instance exists (for tests).</summary>
    public TaskCompletionSource Listening { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private NamedPipeServerStream Create()
    {
        // None of our instances exists: insist on creating the first one, so we never join a pipe someone else created.
        var first = Volatile.Read(ref _live) == 0;
        var pipe = NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, _listeners * 2, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None), 4096, 4096, _security);
        Interlocked.Increment(ref _live);
        return pipe;
    }

    private void Release(NamedPipeServerStream pipe)
    {
        try { pipe.Dispose(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Pipe dispose failed"); }
        Interlocked.Decrement(ref _live);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        NamedPipeServerStream first;
        try
        {
            first = Create();
        }
        catch (Exception ex)
        {
            Listening.TrySetException(ex);
            _audit.Write(AuditKind.Failed, $"Could not create pipe {_pipeName} (already in use?): {ex.Message}");
            throw;
        }
        _logger.LogInformation(@"Listening on \\.\pipe\{Pipe} with DACL {Sddl}; serving {Sid} only", _pipeName, PipeAcl.Sddl(_security), _allowedClient.Value);
        _audit.Write(AuditKind.Started, $"audiomixer helper {RenameHandler.HelperVersion} started; pipe {_pipeName}; serving {_allowedClient.Value} only.");
        Listening.TrySetResult();
        var listeners = new Task[_listeners];
        listeners[0] = ListenAsync(first, ct);
        for (var i = 1; i < listeners.Length; i++) listeners[i] = ListenAsync(null, ct);
        await Task.WhenAll(listeners);
    }

    private async Task ListenAsync(NamedPipeServerStream? current, CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                current ??= await CreateWithRetryAsync(ct);
                if (current is null) break;
                try
                {
                    await current.WaitForConnectionAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Waiting for a client failed");
                    Release(current);
                    current = null;
                    continue;
                }
                // Spare instance before this one closes, so the name stays ours.
                NamedPipeServerStream? next = null;
                try { next = Create(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not create the spare pipe instance"); }
                try
                {
                    await ServeAsync(current, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Client connection ended with an error");
                }
                finally
                {
                    Release(current);
                }
                current = next;
            }
        }
        finally
        {
            if (current is not null) Release(current);
        }
    }

    private async Task<NamedPipeServerStream?> CreateWithRetryAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                return Create();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not create a pipe instance; retrying");
                try { await Task.Delay(TimeSpan.FromSeconds(1), ct); }
                catch (OperationCanceledException) { return null; }
            }
        }
        return null;
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(_deadline); // one deadline for read + reply + close
        var token = cts.Token;
        var client = new ClientInfo(ClientProcessId(pipe), null);
        if (IsRemote(pipe))
        {
            _audit.Write(AuditKind.Rejected, $"Rejected a remote pipe client ({client}).");
            return;
        }
        HelperResponse response;
        try
        {
            var body = await HelperProtocol.ReadFrameAsync(pipe, HelperProtocol.MaxRequestBytes, token);
            var sid = _identity.GetClientSid(pipe);
            client = new ClientInfo(client.ProcessId, AccountName(sid), sid?.Value);
            response = sid is not null && sid == _allowedClient ? _handler.Handle(body, client) : Forbidden(client);
        }
        catch (ProtocolException ex)
        {
            _audit.Write(AuditKind.Rejected, $"Rejected ({ex.Code}) from {client}: {ex.Message}");
            response = HelperResponse.Error(RenameHandler.HelperVersion, "", ex.Code, ex.Message);
        }
        await HelperProtocol.WriteFrameAsync(pipe, response, token);
        // Let the client read the reply: wait, within the same deadline, until it closes its end. This never blocks on the
        // client: the read is asynchronous and is cancelled at the deadline or at stop.
        var sink = new byte[64];
        try
        {
            while (await pipe.ReadAsync(sink, token) > 0) { }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
    }

    private HelperResponse Forbidden(ClientInfo client)
    {
        _audit.Write(AuditKind.Rejected, $"Rejected ({HelperErrors.Forbidden}) a client that is not the configured user ({client}).");
        return HelperResponse.Error(RenameHandler.HelperVersion, "", HelperErrors.Forbidden, "This helper only serves the user who installed it.");
    }

    private static string? AccountName(SecurityIdentifier? sid)
    {
        if (sid is null) return null;
        try { return sid.Translate(typeof(NTAccount)).Value; }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException) { return null; }
    }

    private static uint ClientProcessId(NamedPipeServerStream pipe) =>
        GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid) ? pid : 0;

    /// <summary>
    /// Defence in depth on top of the NETWORK deny entry: a client that connected over SMB has a computer name that is not ours.
    /// (For local clients the call fails.)
    /// </summary>
    private static bool IsRemote(NamedPipeServerStream pipe)
    {
        var sb = new StringBuilder(256);
        if (!GetNamedPipeClientComputerName(pipe.SafePipeHandle.DangerousGetHandle(), sb, (uint)sb.Capacity * 2)) return false;
        var name = sb.ToString();
        return name.Length > 0 && !string.Equals(name, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetNamedPipeClientComputerNameW")]
    private static extern bool GetNamedPipeClientComputerName(IntPtr pipe, StringBuilder clientComputerName, uint clientComputerNameLength);
}
