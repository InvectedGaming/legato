using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace AudioMixer.App;

/// <summary>What startup found on the port.</summary>
public enum StartupCheck
{
    /// <summary>Nothing runs there; start normally.</summary>
    Proceed,
    /// <summary>Another audiomixer already serves this port.</summary>
    AlreadyRunning,
    /// <summary>The port is held by something that is not audiomixer.</summary>
    PortBusy,
}

/// <summary>
/// One audiomixer per port. A per-user named mutex (Local\audiomixer-PORT) marks a running instance; a probe of GET /api/v1/health
/// confirms that the process on the port is ours. Different ports stay independent (dev and test runs).
/// </summary>
public static class SingleInstance
{
    private static Mutex? _held; // kept for the life of the process

    public static string MutexName(int port) => $"Local\audiomixer-{port}";

    /// <summary>True when a loopback listener on <paramref name="port"/> can be opened right now.</summary>
    public static bool IsPortFree(int port)
    {
        try
        {
            var l = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            l.Start();
            l.Stop();
            return true;
        }
        catch (SocketException) { return false; }
    }

    /// <summary>True when the health body looks like audiomixer's (status, version, backend, uptimeSeconds).</summary>
    public static bool LooksLikeHealth(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            var names = doc.RootElement.EnumerateObject().Select(p => p.Name.ToLowerInvariant()).ToHashSet();
            return names.IsSupersetOf(["status", "version", "backend", "uptimeseconds"]);
        }
        catch (JsonException) { return false; }
    }

    public static async Task<bool> ProbeAsync(int port, TimeSpan timeout)
    {
        try
        {
            using var http = new HttpClient { Timeout = timeout };
            using var r = await http.GetAsync($"http://127.0.0.1:{port}/api/v1/health");
            return r.IsSuccessStatusCode && LooksLikeHealth(await r.Content.ReadAsStringAsync());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException) { return false; }
    }

    /// <summary>Takes the per-port mutex. False when another process holds it.</summary>
    public static bool TryAcquire(int port)
    {
        var m = new Mutex(true, MutexName(port), out var created);
        if (!created) { m.Dispose(); return false; }
        _held = m;
        return true;
    }

    /// <summary>Runs the whole startup check. Must run before any audio stream is opened.</summary>
    public static async Task<StartupCheck> CheckAsync(int port)
    {
        var acquired = TryAcquire(port);
        var probe = TimeSpan.FromSeconds(2);
        if (await ProbeAsync(port, probe)) return StartupCheck.AlreadyRunning;
        if (!acquired)
        {
            // A peer holds the mutex but does not answer yet: it may still be starting. Give it a moment.
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(500);
                if (await ProbeAsync(port, probe)) return StartupCheck.AlreadyRunning;
            }
            // Port free but mutex held: the peer is still starting up. Port taken and no health answer: someone else owns it.
            return IsPortFree(port) ? StartupCheck.AlreadyRunning : StartupCheck.PortBusy;
        }
        return IsPortFree(port) ? StartupCheck.Proceed : StartupCheck.PortBusy;
    }
}
