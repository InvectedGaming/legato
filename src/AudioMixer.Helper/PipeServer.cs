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
/// - allow INTERACTIVE (S-1-5-4, users logged on at the console or over RDP) read/write/synchronize only.
/// Nobody else gets FILE_CREATE_PIPE_INSTANCE, so no other process can add an instance to this pipe name.
/// </summary>
public static class PipeAcl
{
    public const PipeAccessRights ClientRights = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;

    /// <param name="serverAccount">
    /// Account the server runs as, when it is not SYSTEM (tests run as the current user). It gets full control so it can
    /// create pipe instances. The service passes null: SYSTEM is already in the list.
    /// </param>
    public static PipeSecurity Build(SecurityIdentifier? serverAccount = null)
    {
        var s = new PipeSecurity();
        s.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), ClientRights, AccessControlType.Allow));
        if (serverAccount is not null && !serverAccount.IsWellKnown(WellKnownSidType.LocalSystemSid))
            s.AddAccessRule(new PipeAccessRule(serverAccount, PipeAccessRights.FullControl, AccessControlType.Allow));
        return s;
    }

    /// <summary>The DACL in SDDL form (for tests and the startup log).</summary>
    public static string Sddl(PipeSecurity s) => s.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
}

/// <summary>
/// Serves <see cref="HelperProtocol.PipeName"/>. One request per connection, handled one at a time, with a 5 s deadline.
/// Two pipe instances at most: the next instance is created before the current one is closed, so the name is never free
/// for another process to claim; the first is created with FILE_FLAG_FIRST_PIPE_INSTANCE, so the service fails to start
/// if someone else already owns the name.
/// </summary>
public sealed class PipeServer : BackgroundService
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    private readonly RenameHandler _handler;
    private readonly ILogger<PipeServer> _logger;
    private readonly IAuditLog _audit;
    private readonly string _pipeName;
    private readonly PipeSecurity _security;

    public PipeServer(RenameHandler handler, IAuditLog audit, ILogger<PipeServer> logger)
        : this(handler, audit, logger, HelperProtocol.PipeName, PipeAcl.Build()) { }

    public PipeServer(RenameHandler handler, IAuditLog audit, ILogger<PipeServer> logger, string pipeName, PipeSecurity security)
    {
        _handler = handler;
        _audit = audit;
        _logger = logger;
        _pipeName = pipeName;
        _security = security;
    }

    /// <summary>Set once the first pipe instance exists (for tests).</summary>
    public TaskCompletionSource Listening { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private NamedPipeServerStream Create(bool first) =>
        NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, 2, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            4096, 4096, _security);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        NamedPipeServerStream? next;
        try
        {
            next = Create(first: true);
        }
        catch (Exception ex)
        {
            Listening.TrySetException(ex);
            _audit.Write(AuditKind.Failed, $"Could not create pipe {_pipeName} (already in use?): {ex.Message}");
            throw;
        }
        _logger.LogInformation(@"Listening on \\.\pipe\{Pipe} with DACL {Sddl}", _pipeName, PipeAcl.Sddl(_security));
        _audit.Write(AuditKind.Started, $"audiomixer helper {RenameHandler.HelperVersion} started; pipe {_pipeName}.");
        Listening.TrySetResult();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var current = next!;
                next = null;
                try
                {
                    await current.WaitForConnectionAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    current.Dispose();
                    break;
                }
                try { next = Create(first: false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not create the spare pipe instance"); }
                await using (current)
                {
                    try { await ServeAsync(current, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "Client connection ended with an error");
                    }
                }
                next ??= Create(first: true); // no instance is left, so this one must be the first again
            }
        }
        finally
        {
            next?.Dispose();
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(Deadline);
        var client = Identify(pipe);
        if (IsRemote(pipe))
        {
            _audit.Write(AuditKind.Rejected, $"Rejected a remote pipe client ({client}).");
            return;
        }
        HelperResponse response;
        try
        {
            var body = await HelperProtocol.ReadFrameAsync(pipe, HelperProtocol.MaxRequestBytes, cts.Token);
            response = _handler.Handle(body, client);
        }
        catch (ProtocolException ex)
        {
            _audit.Write(AuditKind.Rejected, $"Rejected ({ex.Code}) from {client}: {ex.Message}");
            response = HelperResponse.Error(RenameHandler.HelperVersion, "", ex.Code, ex.Message);
        }
        await HelperProtocol.WriteFrameAsync(pipe, response, cts.Token);
        try { pipe.WaitForPipeDrain(); } catch (IOException) { }
    }

    private static ClientInfo Identify(NamedPipeServerStream pipe)
    {
        var handle = pipe.SafePipeHandle.DangerousGetHandle();
        GetNamedPipeClientProcessId(handle, out var pid);
        string? user = null;
        try { user = pipe.GetImpersonationUserName(); } catch { }
        return new ClientInfo(pid, user);
    }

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
