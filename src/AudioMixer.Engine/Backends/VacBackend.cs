using System.Text.RegularExpressions;
using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Model;

namespace AudioMixer.Engine.Backends;

/// <summary>
/// Virtual Audio Cable 4.x backend. Endpoints are identified by properties, never by hardcoded endpoint GUIDs:
/// 1. VAC ownership: device path {233164c8-1b2c-4c7d-bc68-b671687a2567},1 contains the VAC product GUID,
///    or (fallback) interface name {b3f8fa53-0004-438e-9003-51a46e139bfc},6 == "Virtual Audio Cable".
/// 2. Line number: DeviceDesc {a45c254e-df1c-4efd-8020-67d146a850e0},2 == "Line N". When the description was renamed
///    (Sound settings, or the rename helper writes it), the wave filter in the device path gives the line: it ends in
///    "\wave&lt;N&gt;_r_rt" (render) or "\wave&lt;N&gt;_c_rt" (capture). The inactive "Mic N" and "S/PDIF N" capture endpoints share
///    that filter, so their descriptions exclude them. Last fallback: friendly name "Line N (Virtual Audio Cable)".
/// </summary>
public sealed partial class VacBackend : IVirtualDriverBackend
{
    public const string VacProductGuid = "83ed7f0e-2028-4956-b0b4-39c76fdaef1d";
    public const string VacInterfaceName = "Virtual Audio Cable";

    public static readonly IReadOnlyDictionary<ChannelId, int> DefaultLines = new Dictionary<ChannelId, int>
    {
        [ChannelId.Game] = 1,
        [ChannelId.Chat] = 2,
        [ChannelId.Media] = 3,
        [ChannelId.Aux] = 4,
        [ChannelId.Mic] = 5,
        [ChannelId.Stream] = 6,
    };

    private readonly IReadOnlyDictionary<ChannelId, int> _lines;

    public VacBackend(IReadOnlyDictionary<ChannelId, int>? lines = null)
    {
        _lines = lines ?? DefaultLines;
    }

    public string Name => "Virtual Audio Cable";

    public bool Owns(EndpointInfo e)
    {
        if (e.DevicePath is not null && e.DevicePath.Contains(VacProductGuid, StringComparison.OrdinalIgnoreCase))
            return true;
        return string.Equals(e.InterfaceName?.Trim(), VacInterfaceName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Line number of a VAC "Line" endpoint, or null for Mic/S-PDIF/unknown endpoints.</summary>
    public static int? LineNumber(EndpointInfo e)
    {
        var m = LineDescRegex().Match(e.DeviceDescription ?? string.Empty);
        if (m.Success) return int.Parse(m.Groups[1].Value);
        if (string.IsNullOrEmpty(e.DeviceDescription))
        {
            m = LineFriendlyRegex().Match(e.FriendlyName ?? string.Empty);
            if (m.Success) return int.Parse(m.Groups[1].Value);
        }
        // Renamed line endpoint: the description is a user name, the device path still names the cable's wave filter.
        if (!OtherPortRegex().IsMatch(e.DeviceDescription ?? string.Empty)
            && e.DevicePath is not null && e.DevicePath.Contains(VacProductGuid, StringComparison.OrdinalIgnoreCase))
        {
            m = WaveFilterRegex().Match(e.DevicePath);
            if (m.Success && (m.Groups[2].Value == "r") == (e.Flow == EndpointFlow.Render)) return int.Parse(m.Groups[1].Value);
        }
        return null;
    }

    public ChannelEndpointMap Map(IReadOnlyList<EndpointInfo> endpoints)
    {
        var problems = new List<string>();
        var vac = endpoints.Where(Owns).ToList();
        var all = new HashSet<string>(vac.Select(e => e.Id), StringComparer.OrdinalIgnoreCase);
        if (vac.Count == 0)
            return new ChannelEndpointMap(Name, new Dictionary<ChannelId, ChannelEndpoints>(),
                new[] { "No Virtual Audio Cable endpoints found. Is VAC installed?" }) { AllEndpointIds = all };

        var result = new Dictionary<ChannelId, ChannelEndpoints>();
        foreach (var (channel, line) in _lines)
        {
            var render = Pick(vac, EndpointFlow.Render, line, channel, problems);
            var capture = Pick(vac, EndpointFlow.Capture, line, channel, problems);
            result[channel] = new ChannelEndpoints(channel, line, render, capture);
        }
        return new ChannelEndpointMap(Name, result, problems) { AllEndpointIds = all };
    }

    private static EndpointInfo? Pick(List<EndpointInfo> vac, EndpointFlow flow, int line, ChannelId channel, List<string> problems)
    {
        var candidates = vac.Where(e => e.Flow == flow && LineNumber(e) == line)
            .OrderByDescending(e => e.IsActive)
            .ToList();
        if (candidates.Count == 0)
        {
            problems.Add($"{channel}: no VAC Line {line} {flow.ToString().ToLowerInvariant()} endpoint.");
            return null;
        }
        if (!candidates[0].IsActive)
            problems.Add($"{channel}: VAC Line {line} {flow.ToString().ToLowerInvariant()} endpoint is not active.");
        if (candidates.Count(c => c.IsActive) > 1)
            problems.Add($"{channel}: more than one active VAC Line {line} {flow.ToString().ToLowerInvariant()} endpoint; using the first.");
        return candidates[0];
    }

    [GeneratedRegex(@"^\s*Line\s+(\d+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LineDescRegex();

    [GeneratedRegex(@"^\s*Line\s+(\d+)\s*\(Virtual Audio Cable\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LineFriendlyRegex();

    /// <summary>VAC's other capture port types; they share the line's wave filter but are not the line endpoint.</summary>
    [GeneratedRegex(@"^\s*(Mic|S/PDIF)\s*\d+\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex OtherPortRegex();

    [GeneratedRegex(@"\\wave(\d+)_([rc])_rt$", RegexOptions.IgnoreCase)]
    private static partial Regex WaveFilterRegex();
}
