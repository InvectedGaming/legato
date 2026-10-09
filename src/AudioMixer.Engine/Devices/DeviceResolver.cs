using System.Text.RegularExpressions;

namespace AudioMixer.Engine.Devices;

/// <summary>Picks real (non-virtual) devices for the monitoring output and the mic input. Pure logic, testable.</summary>
public static partial class DeviceResolver
{
    /// <summary>Real devices of a flow: active, and not owned by the virtual driver (prevents feedback loops).</summary>
    public static List<EndpointInfo> RealDevices(IEnumerable<EndpointInfo> all, EndpointFlow flow, ISet<string> virtualIds) =>
        all.Where(e => e.Flow == flow && e.IsActive && !virtualIds.Contains(e.Id))
            .OrderBy(e => e.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Resolution order: saved ID, exact saved name, saved name ignoring Windows' "N- " instance prefix
    /// (it changes when a USB device moves port), the Windows default (if real), then the first real device.
    /// </summary>
    public static EndpointInfo? Resolve(IReadOnlyList<EndpointInfo> candidates, string? savedId, string? savedName, string? windowsDefaultId)
    {
        if (candidates.Count == 0) return null;
        if (savedId is not null)
        {
            var byId = candidates.FirstOrDefault(c => string.Equals(c.Id, savedId, StringComparison.OrdinalIgnoreCase));
            if (byId is not null) return byId;
        }
        if (!string.IsNullOrWhiteSpace(savedName))
        {
            var exact = candidates.FirstOrDefault(c => string.Equals(c.FriendlyName, savedName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
            var norm = NormalizeName(savedName);
            var loose = candidates.FirstOrDefault(c => NormalizeName(c.FriendlyName) == norm);
            if (loose is not null) return loose;
        }
        if (windowsDefaultId is not null)
        {
            var def = candidates.FirstOrDefault(c => string.Equals(c.Id, windowsDefaultId, StringComparison.OrdinalIgnoreCase));
            if (def is not null) return def;
        }
        return candidates[0];
    }

    /// <summary>"Headphones (2- Arctis Nova 7 Gen 2)" becomes "headphones (arctis nova 7 gen 2)".</summary>
    public static string NormalizeName(string name) => InstancePrefix().Replace(name, "(").Trim().ToLowerInvariant();

    [GeneratedRegex(@"\(\s*\d+\s*-\s*")]
    private static partial Regex InstancePrefix();
}
