using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;
using Microsoft.Extensions.Logging;

namespace AudioMixer.Engine;

/// <summary>EQ state of one channel, for the API layer.</summary>
/// <param name="Channel">Game, Chat, Media, Aux or Mic.</param>
/// <param name="Values">A copy of the values.</param>
/// <param name="PresetId">Preset last applied, or null.</param>
/// <param name="PresetName">Its name, or null.</param>
/// <param name="Modified">True if the values differ from that preset (false when there is no preset).</param>
public sealed record ChannelEqDto(ChannelId Channel, EqValues Values, string? PresetId, string? PresetName, bool Modified);

/// <summary>
/// Per-channel EQ and presets. The EQ sits on each captured app channel (Game, Chat, Media, Aux) before the split into the
/// monitoring and streaming mixes, so both mixes hear it (as in Sonar). The mic has the same EQ as a stage of its processing
/// chain (after the gate, before the compressor; without the EQ limiter, because the chain ends in its own limiter).
/// Values live in settings.json (MixerSettings.Eq); user and imported presets live in presets.json next to it.
/// Presets have a category (<see cref="EqPresetCategory"/>): mic presets apply only to the mic, channel presets only to the app channels.
/// </summary>
public sealed partial class MixerService
{
    private PresetStore? _presetStore;
    private readonly Dictionary<ChannelId, EqValues> _pushedEq = new();

    /// <summary>Where Sonar presets are imported from. Tests replace it with a fixture.</summary>
    public ISonarConfigSource SonarSource { get; set; } = new SonarDatabaseSource();

    private PresetStore PresetsLocked => _presetStore ??= new PresetStore(PresetStore.PathFor(_store.Path));

    public string PresetsPath { get { lock (_lock) return PresetsLocked.Path; } }

    private static void RequireEqChannel(ChannelId c)
    {
        if (!EqLimits.HasEq(c)) throw new KeyNotFoundException($"Channel '{c}' has no EQ.");
    }

    public IReadOnlyList<ChannelEqDto> GetEq()
    {
        lock (_lock) return EqLimits.EqChannels.Select(EqDtoLocked).ToList();
    }

    public ChannelEqDto GetEq(ChannelId channel)
    {
        RequireEqChannel(channel);
        lock (_lock) return EqDtoLocked(channel);
    }

    private ChannelEqDto EqDtoLocked(ChannelId c)
    {
        var e = _settings.ChannelEq(c);
        var preset = e.PresetId is null ? null : PresetsLocked.Find(e.PresetId);
        return new ChannelEqDto(c, e.Values.Clone(), preset?.Id, preset?.Name, preset is not null && !preset.Values.ValueEquals(e.Values));
    }

    public IReadOnlyList<EqPreset> GetPresets()
    {
        lock (_lock) return PresetsLocked.All.Select(p => p.Clone()).ToList();
    }

    public EqPreset GetPreset(string id)
    {
        lock (_lock) return (PresetsLocked.Find(id) ?? throw new KeyNotFoundException($"Unknown preset '{id}'.")).Clone();
    }

    /// <summary>Edits a channel's EQ values atomically. The result is normalized (clamped). The preset link is kept, so the channel shows as modified.</summary>
    public ChannelEqDto UpdateEq(ChannelId channel, Action<EqValues> edit)
    {
        RequireEqChannel(channel);
        lock (_lock)
        {
            var e = _settings.ChannelEq(channel);
            var v = e.Values.Clone();
            edit(v);
            v.Normalize(EqLimits.CategoryFor(channel));
            e.Values = v;
        }
        return AfterEqChange(channel);
    }

    /// <summary>Copies a preset's values into a channel and links the channel to it (not modified). The preset must be of the
    /// channel's category (InvalidOperationException otherwise): mic presets only on the mic, channel presets only on Game..Aux.</summary>
    public ChannelEqDto ApplyPreset(ChannelId channel, string presetId)
    {
        RequireEqChannel(channel);
        lock (_lock)
        {
            var p = PresetsLocked.Find(presetId) ?? throw new KeyNotFoundException($"Unknown preset '{presetId}'.");
            CheckCategory(p, channel);
            var e = _settings.ChannelEq(channel);
            e.Values = p.Values.Clone();
            e.PresetId = p.Id;
        }
        _logger.LogInformation("Applied preset {Preset} to {Channel}", presetId, channel);
        return AfterEqChange(channel);
    }

    private static void CheckCategory(EqPreset p, ChannelId channel)
    {
        if (p.Category == EqLimits.CategoryFor(channel)) return;
        throw new InvalidOperationException(p.Category == EqPresetCategory.Mic
            ? $"'{p.Name}' is a mic preset; it can only be applied to the mic."
            : $"'{p.Name}' is a channel preset; the mic takes mic presets only.");
    }

    private ChannelEqDto AfterEqChange(ChannelId channel)
    {
        PushEq();
        AfterChange();
        return GetEq(channel);
    }

    /// <summary>Validates and normalizes a preset name. Throws ArgumentException.</summary>
    public static string CheckPresetName(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) throw new ArgumentException("Preset name is required.");
        if (n.Length > EqLimits.PresetNameMaxLength) throw new ArgumentException($"Preset name must be at most {EqLimits.PresetNameMaxLength} characters.");
        if (n.Any(char.IsControl)) throw new ArgumentException("Preset name must not contain control characters.");
        return n;
    }

    /// <summary>
    /// Creates a user preset from explicit values or from a channel's current EQ (exactly one of them). The category follows the
    /// channel hint, or <paramref name="fromChannel"/> when there is no hint: channel Mic (or copying the mic) makes a mic preset.
    /// A hint of the other category than <paramref name="fromChannel"/> is an ArgumentException.
    /// </summary>
    public EqPreset CreatePreset(string name, ChannelId? channel, EqValues? values, ChannelId? fromChannel)
    {
        name = CheckPresetName(name);
        if (channel is { } c) RequireEqChannel(c);
        if ((values is null) == (fromChannel is null)) throw new ArgumentException("Give either values or fromChannel.");
        if (fromChannel is { } fc)
        {
            RequireEqChannel(fc);
            if (channel is { } hint && EqLimits.CategoryFor(hint) != EqLimits.CategoryFor(fc))
                throw new ArgumentException("channel and fromChannel must both be the mic, or both app channels (mic and channel presets are separate).");
            if (channel is null && fc == ChannelId.Mic) channel = ChannelId.Mic;
        }
        var category = channel is { } ch ? EqLimits.CategoryFor(ch) : EqPresetCategory.Channel;
        EqPreset preset;
        lock (_lock)
        {
            if (PresetsLocked.Stored.Count >= EqLimits.MaxUserPresets)
                throw new InvalidOperationException($"At most {EqLimits.MaxUserPresets} presets can be stored.");
            var v = values?.Clone() ?? _settings.ChannelEq(fromChannel!.Value).Values.Clone();
            v.Normalize(category);
            preset = new EqPreset { Id = PresetStore.NewId(), Name = name, Channel = channel, Source = PresetSource.User, Values = v };
            PresetsLocked.Upsert(preset);
            // Saving a channel's EQ as a preset links the channel to it, like Sonar's "save as".
            if (fromChannel is { } src) _settings.ChannelEq(src).PresetId = preset.Id;
            SavePresetsLocked();
        }
        AfterChange();
        return preset.Clone();
    }

    /// <summary>Changes a user or imported preset. Built-in presets are read-only (InvalidOperationException). The category cannot
    /// change: a mic preset keeps channel Mic, a channel preset cannot get channel Mic (ArgumentException).</summary>
    /// <param name="setChannel">True to change the channel hint to <paramref name="channel"/> (which may be null = any app channel).</param>
    public EqPreset UpdatePreset(string id, string? name, bool setChannel, ChannelId? channel, EqValues? values)
    {
        if (name is not null) name = CheckPresetName(name);
        if (setChannel && channel is { } c) RequireEqChannel(c);
        EqPreset copy;
        lock (_lock)
        {
            var p = PresetsLocked.Find(id) ?? throw new KeyNotFoundException($"Unknown preset '{id}'.");
            if (p.BuiltIn) throw new InvalidOperationException("Built-in presets cannot be changed. Save a copy instead.");
            if (setChannel && (channel is { } nc ? EqLimits.CategoryFor(nc) : EqPresetCategory.Channel) != p.Category)
                throw new ArgumentException(p.Category == EqPresetCategory.Mic
                    ? "A mic preset stays a mic preset: its channel is always mic."
                    : "A channel preset cannot become a mic preset. Create a mic preset instead.");
            if (name is not null) p.Name = name;
            if (setChannel) p.Channel = channel;
            if (values is not null)
            {
                var v = values.Clone();
                v.Normalize(p.Category);
                p.Values = v;
            }
            SavePresetsLocked();
            copy = p.Clone();
        }
        AfterChange();
        return copy;
    }

    /// <summary>Deletes a user or imported preset. Channels linked to it keep their values and become custom (no preset).</summary>
    public void DeletePreset(string id)
    {
        lock (_lock)
        {
            var p = PresetsLocked.Find(id) ?? throw new KeyNotFoundException($"Unknown preset '{id}'.");
            if (p.BuiltIn) throw new InvalidOperationException("Built-in presets cannot be deleted.");
            PresetsLocked.Remove(id);
            foreach (var e in _settings.Eq!.Values)
                if (e.PresetId == id) e.PresetId = null;
            SavePresetsLocked();
        }
        AfterChange();
    }

    /// <summary>
    /// Imports SteelSeries Sonar configs as presets (read-only, from a copy of Sonar's database). By default only the user's own
    /// configs are imported; <paramref name="includeBuiltIn"/> also imports SteelSeries' shipped presets. Re-importing a config
    /// replaces the earlier import of it. Mic configs (role 3) become mic presets; Sonar's mic-only features (noise reduction,
    /// gate, compressor and so on) are not imported and are listed in IgnoredFields. Unknown roles are skipped and reported.
    /// </summary>
    public SonarImportResult ImportSonar(bool includeBuiltIn)
    {
        var source = SonarSource;
        IReadOnlyList<SonarConfigRow> rows;
        try { rows = source.ReadConfigs(); }
        catch (FileNotFoundException ex) { throw new KeyNotFoundException(ex.Message); }
        catch (Exception ex) when (ex is not KeyNotFoundException and not ArgumentException)
        {
            throw new InvalidOperationException("Could not read the Sonar database: " + ex.Message, ex);
        }

        var imported = new List<SonarImportedItem>();
        var skipped = new List<SonarSkippedItem>();
        var builtInSkipped = 0;
        lock (_lock)
        {
            foreach (var row in rows)
            {
                if (row.IsPreset && !includeBuiltIn)
                {
                    builtInSkipped++;
                    continue;
                }
                if (SonarImport.ChannelForRole(row.Role) is not { } channel)
                {
                    skipped.Add(new SonarSkippedItem(row.Name, row.Role, $"Unknown Sonar role {row.Role}."));
                    continue;
                }
                SonarMapped mapped;
                try { mapped = SonarImport.Map(row.Data, EqLimits.CategoryFor(channel)); }
                catch (System.Text.Json.JsonException ex)
                {
                    skipped.Add(new SonarSkippedItem(row.Name, row.Role, "Invalid config JSON: " + ex.Message));
                    continue;
                }
                var existing = PresetsLocked.Stored.FirstOrDefault(p => p.Source == PresetSource.Sonar && p.SourceId == row.Id);
                if (existing is null && PresetsLocked.Stored.Count >= EqLimits.MaxUserPresets)
                {
                    skipped.Add(new SonarSkippedItem(row.Name, row.Role, $"Preset limit ({EqLimits.MaxUserPresets}) reached."));
                    continue;
                }
                var preset = new EqPreset
                {
                    Id = existing?.Id ?? PresetStore.NewId(),
                    Name = SonarImport.PresetName(channel, row.Name),
                    Channel = channel,
                    Source = PresetSource.Sonar,
                    SourceId = row.Id,
                    Values = mapped.Values,
                };
                PresetsLocked.Upsert(preset);
                imported.Add(new SonarImportedItem(preset.Clone(), existing is not null, mapped.IgnoredFields, mapped.Warnings));
            }
            if (imported.Count > 0) SavePresetsLocked();
        }
        _logger.LogInformation("Sonar import from {Source}: {Imported} imported, {Skipped} skipped, {BuiltIn} built-in presets not requested",
            source.Description, imported.Count, skipped.Count, builtInSkipped);
        if (imported.Count > 0) AfterChange();
        return new SonarImportResult(source.Description, imported, skipped, builtInSkipped);
    }

    private void SavePresetsLocked()
    {
        try { PresetsLocked.Save(); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saving presets failed");
            throw new InvalidOperationException("Saving presets failed: " + ex.Message, ex);
        }
    }

    /// <summary>Hands changed EQ values to the audio engine (a reference swap; the engine crossfades). The mic EQ goes to the
    /// mic chain with the rest of the mic processing settings.</summary>
    private void PushEq()
    {
        lock (_lock)
        {
            foreach (var c in Channels.AppChannels)
            {
                var v = _settings.ChannelEq(c).Values;
                if (_pushedEq.TryGetValue(c, out var last) && last.ValueEquals(v)) continue;
                var snapshot = v.Clone();
                _pushedEq[c] = snapshot;
                _engine.SetChannelEq(c, snapshot);
            }
            PushMicProcessing();
        }
    }

    /// <summary>Snapshot of the mic EQ last handed to the mic chain. Reused while the values are unchanged, so the chain only
    /// crossfades its EQ when the EQ really changed. Call under _lock.</summary>
    private EqValues MicEqSnapshotLocked()
    {
        var v = _settings.ChannelEq(ChannelId.Mic).Values;
        if (_pushedEq.TryGetValue(ChannelId.Mic, out var last) && last.ValueEquals(v)) return last;
        var snapshot = v.Clone();
        snapshot.Limiter = false; // the mic chain ends in its own limiter; never double-limit
        _pushedEq[ChannelId.Mic] = snapshot;
        return snapshot;
    }
}
