using AudioMixer.Engine.Backends;
using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Model;
using AudioMixer.Helper.Protocol;
using Microsoft.Extensions.Logging;

namespace AudioMixer.Engine.DeviceNames;

/// <summary>Rename helper reachability, from the last ping.</summary>
/// <param name="Available">True when the helper answered the last ping.</param>
/// <param name="Version">Helper version, when available.</param>
/// <param name="Method">Rename method the helper uses, when available.</param>
/// <param name="Error">Why it is unavailable, when not.</param>
public sealed record HelperStatus(bool Available, string? Version, string? Method, string? Error)
{
    public static readonly HelperStatus Unknown = new(false, null, null, "Not checked yet.");
}

/// <summary>Windows names of one cable line.</summary>
/// <param name="Channel">Channel or mix on the line (Stream = the streaming mix).</param>
/// <param name="Line">Line number.</param>
/// <param name="PlaybackName">Device description of the playback endpoint, null if missing.</param>
/// <param name="RecordingName">Device description of the recording endpoint, null if missing.</param>
/// <param name="AppliedName">Name the app set through the helper, null if none.</param>
public sealed record DeviceNameLineDto(ChannelId Channel, int Line, string? PlaybackName, string? RecordingName, string? AppliedName)
{
    /// <summary>True when both endpoints show the applied name (or no name was applied).</summary>
    public bool UpToDate => AppliedName is null || (Matches(PlaybackName) && Matches(RecordingName));

    private bool Matches(string? n) => n is null || string.Equals(n, AppliedName, StringComparison.Ordinal);
}

public sealed record DeviceNamesDto(HelperStatus Helper, bool ReapplyOnStart, IReadOnlyList<DeviceNameLineDto> Lines);

/// <summary>One endpoint change made by a rename or restore.</summary>
public sealed record EndpointRenameDto(string EndpointId, EndpointFlow Flow, string PreviousName, string Name);

public sealed record LineRenameResultDto(ChannelId Channel, int Line, string Name, IReadOnlyList<EndpointRenameDto> Endpoints);

/// <summary>
/// Renames the Windows endpoints of a cable line through the helper service, remembers the names in the settings and
/// re-applies them at start. The helper does the privileged write and its own validation; this class checks first so
/// the API can answer with precise errors without a round trip.
/// </summary>
public sealed class DeviceRenameService
{
    private readonly MixerService _mixer;
    private readonly IRenameHelperClient _client;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HelperStatus _status = HelperStatus.Unknown;

    public DeviceRenameService(MixerService mixer, IRenameHelperClient client, ILogger logger)
    {
        _mixer = mixer;
        _client = client;
        _logger = logger;
    }

    /// <summary>Raised after the helper status or a Windows name changed.</summary>
    public event Action? Changed;

    public HelperStatus Status => Volatile.Read(ref _status);

    /// <summary>Why a ping reply means "unavailable", in words a user can act on.</summary>
    internal static string PingError(HelperResponse r) => r.Code == HelperErrors.Forbidden
        ? $"The helper refused this account ({r.Code}): {r.Message} Reinstall it from this Windows account, or see Event Viewer > Application, source \"audiomixer helper\"."
        : $"The helper answered with an error ({r.Code}): {r.Message}";

    /// <summary>Pings the helper and updates <see cref="Status"/>.</summary>
    public async Task<HelperStatus> CheckAsync(CancellationToken ct = default)
    {
        HelperStatus next;
        try
        {
            var r = await _client.SendAsync(HelperRequest.Ping(), ct).ConfigureAwait(false);
            next = r.Ok ? new HelperStatus(true, r.HelperVersion, r.Method, null) : new HelperStatus(false, r.HelperVersion, r.Method, PingError(r));
        }
        catch (HelperUnavailableException ex)
        {
            next = new HelperStatus(false, null, null, ex.Message);
        }
        var old = Interlocked.Exchange(ref _status, next);
        if (old != next)
        {
            _logger.LogInformation("Rename helper: {Status}", next.Available ? $"available ({next.Version}, {next.Method})" : next.Error);
            Raise();
        }
        return next;
    }

    public DeviceNamesDto GetNames()
    {
        var settings = _mixer.GetSettingsCopy();
        var map = _mixer.Map;
        var lines = map.Channels.Values.OrderBy(c => c.Line)
            .Select(c => new DeviceNameLineDto(c.Channel, c.Line, c.Render?.DeviceDescription, c.Capture?.DeviceDescription,
                settings.WindowsDeviceNames.GetValueOrDefault(c.Line)))
            .ToList();
        return new DeviceNamesDto(Status, settings.ReapplyDeviceNames, lines);
    }

    public void SetReapplyOnStart(bool enabled)
    {
        _mixer.SetReapplyDeviceNames(enabled);
        Raise();
    }

    /// <summary>
    /// Renames (or restores) both endpoints of the channel's line. <paramref name="name"/> null = the channel's display name.
    /// Throws ArgumentException (bad name), InvalidOperationException (no line), HelperUnavailableException, HelperRejectedException.
    /// </summary>
    public async Task<LineRenameResultDto> RenameAsync(ChannelId channel, string? name, bool restore, CancellationToken ct = default)
    {
        string target = string.Empty;
        if (!restore)
        {
            var raw = name ?? _mixer.GetSettingsCopy().DisplayName(channel);
            if (!NameRules.TryNormalize(raw, out target, out var why)) throw new ArgumentException(why);
            if (NameRules.IsDriverLabel(target)) throw new ArgumentException("Driver labels such as \"Line 3\" are reserved; restore the line instead.");
        }
        var ends = _mixer.Map.Get(channel);
        if (ends is null || (ends.Render is null && ends.Capture is null))
            throw new InvalidOperationException($"{channel} has no virtual cable line to rename.");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var changes = new List<EndpointRenameDto>();
        try
        {
            foreach (var ep in new[] { ends.Render, ends.Capture })
            {
                if (ep is null) continue;
                var r = await _client.SendAsync(restore ? HelperRequest.Restore(ep.Id) : HelperRequest.Rename(ep.Id, target), ct).ConfigureAwait(false);
                if (!r.Ok)
                {
                    if (restore && r.Code == HelperErrors.NotRenamed) continue; // nothing to undo on this endpoint
                    throw new HelperRejectedException(r.Code ?? HelperErrors.Failed, r.Message ?? "The helper refused the change.");
                }
                foreach (var c in r.Changes) changes.Add(new EndpointRenameDto(c.EndpointId, ep.Flow, c.PreviousName, c.Name));
            }
            _mixer.SetWindowsDeviceName(ends.Line, restore ? null : target);
        }
        finally
        {
            _gate.Release();
            if (changes.Count > 0) _mixer.RefreshDevices(); // re-read names (also when a later endpoint failed)
            Raise();
        }
        var final = restore ? changes.FirstOrDefault()?.Name ?? $"Line {ends.Line}" : target;
        _logger.LogInformation("{Action} line {Line} ({Channel}) to \"{Name}\" in Windows", restore ? "Restored" : "Renamed", ends.Line, channel, final);
        return new LineRenameResultDto(channel, ends.Line, final, changes);
    }

    /// <summary>
    /// Re-applies the stored names to lines whose Windows name differs (e.g. after a VAC update reset them to "Line N").
    /// Does nothing when the setting is off or the helper is unavailable. Returns the number of lines renamed.
    /// </summary>
    public async Task<int> ReapplyAsync(CancellationToken ct = default)
    {
        var settings = _mixer.GetSettingsCopy();
        if (!settings.ReapplyDeviceNames || settings.WindowsDeviceNames.Count == 0) return 0;
        if (!Status.Available && !(await CheckAsync(ct).ConfigureAwait(false)).Available) return 0;
        var count = 0;
        foreach (var line in GetNames().Lines.Where(l => !l.UpToDate))
        {
            try
            {
                await RenameAsync(line.Channel, line.AppliedName, restore: false, ct).ConfigureAwait(false);
                count++;
            }
            catch (Exception ex) when (ex is HelperRejectedException or HelperUnavailableException or ArgumentException or InvalidOperationException)
            {
                _logger.LogWarning("Could not re-apply the Windows name of line {Line}: {Error}", line.Line, ex.Message);
            }
        }
        return count;
    }

    private void Raise()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
