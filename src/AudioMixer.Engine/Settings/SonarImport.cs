using System.Text.Json;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Model;
using Microsoft.Data.Sqlite;

namespace AudioMixer.Engine.Settings;

/// <summary>One row of Sonar's <c>configs</c> table.</summary>
/// <param name="Id">Sonar config id (uuid).</param>
/// <param name="Name">Config name.</param>
/// <param name="Role">The <c>vad</c> column: 1 Game, 2 Chat, 3 Mic, 4 Media, 5 Aux.</param>
/// <param name="Data">The config JSON.</param>
/// <param name="IsPreset">True for presets shipped by SteelSeries; false for the user's own configs.</param>
public sealed record SonarConfigRow(string Id, string Name, int Role, string Data, bool IsPreset);

/// <summary>Where Sonar configs come from (the real database, or a fixture in tests).</summary>
public interface ISonarConfigSource
{
    /// <summary>Human-readable origin, reported back to the caller.</summary>
    string Description { get; }

    /// <summary>Reads every config. Throws <see cref="FileNotFoundException"/> when Sonar is not installed.</summary>
    IReadOnlyList<SonarConfigRow> ReadConfigs();
}

/// <summary>
/// Reads SteelSeries Sonar's SQLite database. The original is never opened: the file (plus any -wal/-shm journal) is copied to a
/// private temp folder, the copy is opened read-only, and the folder is deleted afterwards.
/// </summary>
public sealed class SonarDatabaseSource : ISonarConfigSource
{
    public static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SteelSeries", "GG", "apps", "sonar", "db", "database.db");

    public SonarDatabaseSource(string? path = null) => DatabasePath = path ?? DefaultPath;

    public string DatabasePath { get; }

    public string Description => DatabasePath;

    public IReadOnlyList<SonarConfigRow> ReadConfigs()
    {
        if (!File.Exists(DatabasePath)) throw new FileNotFoundException("SteelSeries Sonar database not found.", DatabasePath);
        var dir = Path.Combine(Path.GetTempPath(), "audiomixer-sonar-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var copy = Path.Combine(dir, "database.db");
            CopyShared(DatabasePath, copy);
            foreach (var suffix in new[] { "-wal", "-shm" })
                if (File.Exists(DatabasePath + suffix)) CopyShared(DatabasePath + suffix, copy + suffix);
            var cs = new SqliteConnectionStringBuilder { DataSource = copy, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
            using var conn = new SqliteConnection(cs);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, name, vad, data, is_preset FROM configs ORDER BY vad, is_preset, name";
            using var r = cmd.ExecuteReader();
            var rows = new List<SonarConfigRow>();
            while (r.Read())
                rows.Add(new SonarConfigRow(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetInt64(4) != 0));
            return rows;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>Copies a file that another process may hold open (read access only, sharing read/write/delete).</summary>
    private static void CopyShared(string from, string to)
    {
        using var src = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }
}

/// <summary>A Sonar config mapped to our EQ values.</summary>
/// <param name="Values">Normalized EQ values.</param>
/// <param name="IgnoredFields">Sonar fields that were present but not imported (unsupported features or unknown keys), as JSON paths.</param>
/// <param name="Warnings">Values that had to be changed (out of range, unknown filter type).</param>
public sealed record SonarMapped(EqValues Values, IReadOnlyList<string> IgnoredFields, IReadOnlyList<string> Warnings);

public sealed record SonarImportedItem(EqPreset Preset, bool Replaced, IReadOnlyList<string> IgnoredFields, IReadOnlyList<string> Warnings);

public sealed record SonarSkippedItem(string Name, int Role, string Reason);

public sealed record SonarImportResult(string Source, IReadOnlyList<SonarImportedItem> Imported, IReadOnlyList<SonarSkippedItem> Skipped, int BuiltInSkipped);

/// <summary>Maps Sonar's per-config JSON (<c>configs.data</c>) to <see cref="EqValues"/>. Pure; tested against fixture JSON.</summary>
public static class SonarImport
{
    /// <summary>
    /// configs.vad to channel. Derived from the database contents (preset names per role), not from the VAD driver role ids
    /// (the driver numbers its roles differently: Chat 0x1, Game 0x2, ChatCapture 0x3, ...):
    /// 1 Game (per-game presets), 2 Chat (has chat noise reduction), 3 Mic (has mic-specific presets), 4 Media, 5 Aux.
    /// Mic configs become mic presets (<see cref="EqPresetCategory.Mic"/>). Unknown roles map to null.
    /// </summary>
    public static ChannelId? ChannelForRole(int role) => role switch
    {
        1 => ChannelId.Game,
        2 => ChannelId.Chat,
        3 => ChannelId.Mic,
        4 => ChannelId.Media,
        5 => ChannelId.Aux,
        _ => null,
    };

    public static EqFilterType? FilterType(string? sonarType) => sonarType switch
    {
        "peakingEQ" => EqFilterType.Peaking,
        "lowShelving" => EqFilterType.LowShelf,
        "highShelving" => EqFilterType.HighShelf,
        "lowPass" => EqFilterType.LowPass,
        "highPass" => EqFilterType.HighPass,
        "notchFilter" => EqFilterType.Notch,
        _ => null,
    };

    private static readonly HashSet<string> TopLevel = new() { "bassBoostState", "trebleBoostState", "voiceClarityState", "generalGain", "parametricEQ", "globalEnableState" };
    private static readonly HashSet<string> FilterKeys = new() { "enabled", "frequency", "gain", "qFactor", "type" };

    /// <summary>
    /// Maps one config. Throws <see cref="JsonException"/> if the JSON is not an object. Only the EQ part is mapped (parametricEQ,
    /// bass/treble boost, voice clarity, generalGain as preamp, globalEnableState); every other key, including the mic-only
    /// processing of mic configs (noise reduction, gate, compressor, ...), is listed in IgnoredFields.
    /// For <see cref="EqPresetCategory.Mic"/> the values have no EQ limiter (the mic chain has its own).
    /// </summary>
    public static SonarMapped Map(string json, EqPresetCategory category = EqPresetCategory.Channel)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Config data is not a JSON object.");
        var ignored = new List<string>();
        var warnings = new List<string>();
        var v = EqValues.Flat(category);

        foreach (var p in root.EnumerateObject())
            if (!TopLevel.Contains(p.Name)) ignored.Add(p.Name);

        if (root.TryGetProperty("globalEnableState", out var ge) && ge.ValueKind is JsonValueKind.True or JsonValueKind.False)
            v.Enabled = ge.GetBoolean();
        v.Preamp = Num(root, "generalGain", 0, warnings, EqLimits.ToneMin, EqLimits.ToneMax);
        v.BassBoost = Tone(root, "bassBoostState", warnings);
        v.TrebleBoost = Tone(root, "trebleBoostState", warnings);
        v.VoiceClarity = Tone(root, "voiceClarityState", warnings);

        if (root.TryGetProperty("parametricEQ", out var peq) && peq.ValueKind == JsonValueKind.Object)
        {
            var eqOn = !peq.TryGetProperty("enabled", out var pe) || pe.ValueKind != JsonValueKind.False;
            foreach (var p in peq.EnumerateObject())
            {
                if (p.Name == "enabled") continue;
                if (!TryFilterIndex(p.Name, out var idx) || p.Value.ValueKind != JsonValueKind.Object)
                {
                    ignored.Add("parametricEQ." + p.Name);
                    continue;
                }
                var path = "parametricEQ." + p.Name;
                var f = p.Value;
                foreach (var k in f.EnumerateObject())
                    if (!FilterKeys.Contains(k.Name)) ignored.Add(path + "." + k.Name);
                var band = v.Bands[idx];
                band.Enabled = eqOn && (!f.TryGetProperty("enabled", out var be) || be.ValueKind != JsonValueKind.False);
                band.Frequency = Num(f, "frequency", band.Frequency, warnings, EqLimits.FrequencyMin, EqLimits.FrequencyMax, path);
                band.Gain = Num(f, "gain", 0, warnings, EqLimits.GainMin, EqLimits.GainMax, path);
                band.Q = Num(f, "qFactor", 0.7071, warnings, EqLimits.QMin, EqLimits.QMax, path);
                var typeName = f.TryGetProperty("type", out var te) && te.ValueKind == JsonValueKind.String ? te.GetString() : "peakingEQ";
                if (FilterType(typeName) is { } t) band.Type = t;
                else
                {
                    band.Enabled = false;
                    ignored.Add($"{path}.type ({typeName})");
                    warnings.Add($"{path}: unknown filter type '{typeName}', band disabled.");
                }
            }
            // parametricEQ.enabled false switches the whole parametric EQ off: every band, also those the config does not list.
            if (!eqOn)
                foreach (var b in v.Bands) b.Enabled = false;
        }
        v.Normalize(category);
        return new SonarMapped(v, ignored, warnings);
    }

    private static bool TryFilterIndex(string name, out int index)
    {
        index = -1;
        if (!name.StartsWith("filter", StringComparison.Ordinal) || !int.TryParse(name.AsSpan(6), out var n)) return false;
        if (n < 1 || n > EqLimits.BandCount) return false;
        index = n - 1;
        return true;
    }

    private static double Tone(JsonElement root, string key, List<string> warnings)
    {
        if (!root.TryGetProperty(key, out var s) || s.ValueKind != JsonValueKind.Object) return 0;
        if (s.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.False) return 0;
        return Num(s, "value", 0, warnings, EqLimits.ToneMin, EqLimits.ToneMax, key);
    }

    private static double Num(JsonElement obj, string key, double fallback, List<string> warnings, double min, double max, string? path = null)
    {
        if (!obj.TryGetProperty(key, out var e) || e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out var d) || !double.IsFinite(d)) return fallback;
        if (d < min || d > max)
        {
            // "<field path>: ..." (the path prefix is normative, docs/BEHAVIOUR.md "Sonar import"); numbers in invariant culture.
            warnings.Add(FormattableString.Invariant($"{(path is null ? key : path + "." + key)}: {d} clamped to {min}..{max}."));
            d = Math.Clamp(d, min, max);
        }
        return d;
    }

    /// <summary>Preset name for an import: "Sonar Game: Custom", at most the preset name limit.</summary>
    public static string PresetName(ChannelId channel, string name)
    {
        var n = $"Sonar {channel}: {(string.IsNullOrWhiteSpace(name) ? "Unnamed" : name.Trim())}";
        n = new string(n.Where(c => !char.IsControl(c)).ToArray());
        return n.Length > EqLimits.PresetNameMaxLength ? n[..EqLimits.PresetNameMaxLength] : n;
    }
}
