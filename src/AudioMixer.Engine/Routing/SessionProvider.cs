using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace AudioMixer.Engine.Routing;

/// <summary>One app with audio sessions. DeviceIds = render endpoints it currently has sessions on.</summary>
public sealed record AppSession(uint ProcessId, string ProcessName, string DisplayName, bool Active, IReadOnlyList<string> DeviceIds);

public interface ISessionProvider
{
    IReadOnlyList<AppSession> GetSessions();
}

/// <summary>Lists audio sessions on every active render endpoint (read-only).</summary>
public sealed class WasapiSessionProvider : ISessionProvider
{
    public IReadOnlyList<AppSession> GetSessions()
    {
        var byPid = new Dictionary<uint, (string name, string display, bool active, HashSet<string> devices)>();
        var activeDevices = new Dictionary<uint, HashSet<string>>();
        var self = (uint)Environment.ProcessId;
        using var enumerator = new MMDeviceEnumerator();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                try
                {
                    var mgr = device.AudioSessionManager;
                    mgr.RefreshSessions();
                    var sessions = mgr.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        var s = sessions[i];
                        try
                        {
                            if (s.IsSystemSoundsSession) continue;
                            var pid = s.GetProcessID;
                            if (pid == 0 || pid == self) continue;
                            if (s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired) continue;
                            var active = s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
                            if (!byPid.TryGetValue(pid, out var e))
                            {
                                var name = ProcessName(pid);
                                if (name is null || name.Equals("audiodg", StringComparison.OrdinalIgnoreCase)) continue;
                                e = (name, string.IsNullOrWhiteSpace(s.DisplayName) || s.DisplayName.StartsWith('@') ? name : s.DisplayName,
                                    false, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                            }
                            e.devices.Add(device.ID);
                            if (active)
                            {
                                if (!activeDevices.TryGetValue(pid, out var ad)) activeDevices[pid] = ad = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                ad.Add(device.ID);
                            }
                            byPid[pid] = (e.name, e.display, e.active || active, e.devices);
                        }
                        finally
                        {
                            s.Dispose();
                        }
                    }
                }
                catch
                {
                    // Device went away while enumerating sessions.
                }
            }
        }
        return byPid
            // Prefer the devices the app is actively playing on; inactive sessions linger on old devices.
            .Select(kv => new AppSession(kv.Key, kv.Value.name, kv.Value.display, kv.Value.active,
                (activeDevices.TryGetValue(kv.Key, out var ad) ? ad : kv.Value.devices).ToList()))
            .OrderBy(a => a.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? ProcessName(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            return null;
        }
    }
}
