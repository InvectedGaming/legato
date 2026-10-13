using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using AudioMixer.Helper.Protocol;

namespace AudioMixer.Engine.DeviceNames;

/// <summary>Transport to the rename helper service. Throws <see cref="HelperUnavailableException"/> when it cannot be reached.</summary>
public interface IRenameHelperClient
{
    Task<HelperResponse> SendAsync(HelperRequest request, CancellationToken ct = default);
}

/// <summary>The helper is not installed, not running, or did not answer in time.</summary>
public sealed class HelperUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The helper answered with an error (<see cref="HelperErrors"/>).</summary>
public sealed class HelperRejectedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Named-pipe client for \\.\pipe\audiomixer.helper.v1. Connects with identification-level impersonation only, so the
/// SYSTEM service can see who the caller is but can never act as the caller. Before sending anything it checks that the
/// process at the other end is the installed helper service (<see cref="IHelperServerVerifier"/>), so a process that took
/// the pipe name cannot read requests or forge replies.
/// </summary>
public sealed class PipeRenameHelperClient : IRenameHelperClient
{
    private readonly string _pipeName;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _callTimeout;
    private readonly IHelperServerVerifier _verifier;

    public PipeRenameHelperClient(string? pipeName = null, TimeSpan? connectTimeout = null, TimeSpan? callTimeout = null,
        IHelperServerVerifier? verifier = null)
    {
        _verifier = verifier ?? new WindowsHelperServerVerifier();
        _pipeName = pipeName ?? HelperProtocol.PipeName;
        _connectTimeout = connectTimeout ?? TimeSpan.FromMilliseconds(500);
        _callTimeout = callTimeout ?? TimeSpan.FromSeconds(10);
    }

    public async Task<HelperResponse> SendAsync(HelperRequest request, CancellationToken ct = default)
    {
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(_connectTimeout);
            await pipe.ConnectAsync(connect.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or UnauthorizedAccessException)
        {
            if (ct.IsCancellationRequested) throw;
            throw new HelperUnavailableException(ex is UnauthorizedAccessException
                ? "The rename helper refused the connection (it only serves the user who installed it)."
                : "The rename helper service is not running. Install it in two steps: run scripts\\publish-helper.ps1 in a normal PowerShell, then scripts\\install-helper.ps1 -ManifestSha256 <hash> as administrator.", ex);
        }
        try
        {
            // Nothing is sent, and no reply is trusted, until the server is known to be the installed service.
            _verifier.Verify(pipe);
        }
        catch (Exception ex) when (ex is HelperServerUntrustedException or System.ComponentModel.Win32Exception)
        {
            throw new HelperUnavailableException(ex is HelperServerUntrustedException ? ex.Message
                : "Could not check the rename helper service: " + ex.Message, ex);
        }
        try
        {
            using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
            call.CancelAfter(_callTimeout);
            await HelperProtocol.WriteFrameAsync(pipe, request, call.Token).ConfigureAwait(false);
            var body = await HelperProtocol.ReadFrameAsync(pipe, HelperProtocol.MaxResponseBytes, call.Token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<HelperResponse>(body, HelperProtocol.Json)
                ?? throw new HelperUnavailableException("The rename helper sent an empty response.");
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or JsonException or ProtocolException)
        {
            if (ct.IsCancellationRequested) throw;
            throw new HelperUnavailableException("The rename helper did not answer correctly: " + ex.Message, ex);
        }
    }
}
