using System.Text.Json;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Model;

namespace AudioMixer.Engine.Settings;

/// <summary>
/// Fixed presets shipped with the app. Ids are stable. The values live in spec/presets.builtin.json (embedded in this assembly),
/// the single source of truth that every implementation of the API must match (docs/BEHAVIOUR.md "Built-in presets").
/// </summary>
public static class BuiltInPresets
{
    public const string ResourceName = "spec.presets.builtin.json";

    public static readonly IReadOnlyList<EqPreset> All = Load();

    private static List<EqPreset> Load()
    {
        using var stream = typeof(BuiltInPresets).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        using var doc = JsonDocument.Parse(stream);
        return Parse(doc.RootElement);
    }

    /// <summary>Parses the spec file (the API Preset shape). Strict: anything out of range or inconsistent throws, so a bad edit of
    /// the spec fails every test instead of being silently clamped.</summary>
    public static List<EqPreset> Parse(JsonElement root)
    {
        var list = new List<EqPreset>();
        foreach (var p in root.GetProperty("presets").EnumerateArray())
        {
            var id = p.GetProperty("id").GetString()!;
            var channel = p.GetProperty("channel").ValueKind == JsonValueKind.Null ? (ChannelId?)null : ParseChannel(p.GetProperty("channel").GetString());
            var category = channel == ChannelId.Mic ? EqPresetCategory.Mic : EqPresetCategory.Channel;
            var expectedCategory = category == EqPresetCategory.Mic ? "mic" : "channel";
            if (p.GetProperty("category").GetString() != expectedCategory) throw Bad(id, "category does not follow channel");
            if (!p.GetProperty("builtIn").GetBoolean() || p.GetProperty("origin").GetString() != "builtIn") throw Bad(id, "not marked built-in");
            var e = p.GetProperty("eq");
            var v = new EqValues
            {
                Enabled = e.GetProperty("enabled").GetBoolean(),
                Preamp = e.GetProperty("preamp").GetDouble(),
                BassBoost = e.GetProperty("bassBoost").GetDouble(),
                TrebleBoost = e.GetProperty("trebleBoost").GetDouble(),
                VoiceClarity = e.GetProperty("voiceClarity").GetDouble(),
                Limiter = e.GetProperty("limiter").GetBoolean(),
                Bands = e.GetProperty("bands").EnumerateArray().Select(b => new EqBandSettings
                {
                    Enabled = b.GetProperty("enabled").GetBoolean(),
                    Type = ParseType(id, b.GetProperty("type").GetString()),
                    Frequency = b.GetProperty("frequency").GetDouble(),
                    Gain = b.GetProperty("gain").GetDouble(),
                    Q = b.GetProperty("q").GetDouble(),
                }).ToList(),
            };
            if (v.Bands.Count != EqLimits.BandCount) throw Bad(id, $"needs {EqLimits.BandCount} bands");
            if (category == EqPresetCategory.Mic && v.Limiter) throw Bad(id, "a mic preset cannot have the EQ limiter on");
            var normalized = v.Clone();
            normalized.Normalize(category);
            if (!normalized.ValueEquals(v)) throw Bad(id, "a value is out of range");
            if (list.Any(x => x.Id == id)) throw Bad(id, "duplicate id");
            list.Add(new EqPreset { Id = id, Name = p.GetProperty("name").GetString()!, Channel = channel, Source = PresetSource.BuiltIn, Values = v });
        }
        return list;
    }

    private static InvalidOperationException Bad(string id, string why) => new($"spec/presets.builtin.json, preset '{id}': {why}.");

    private static ChannelId ParseChannel(string? wire) => wire switch
    {
        "game" => ChannelId.Game,
        "chat" => ChannelId.Chat,
        "media" => ChannelId.Media,
        "aux" => ChannelId.Aux,
        "mic" => ChannelId.Mic,
        _ => throw new InvalidOperationException($"spec/presets.builtin.json: unknown channel '{wire}'."),
    };

    private static EqFilterType ParseType(string id, string? wire) => wire switch
    {
        "peaking" => EqFilterType.Peaking,
        "lowShelf" => EqFilterType.LowShelf,
        "highShelf" => EqFilterType.HighShelf,
        "lowPass" => EqFilterType.LowPass,
        "highPass" => EqFilterType.HighPass,
        "notch" => EqFilterType.Notch,
        _ => throw Bad(id, $"unknown band type '{wire}'"),
    };

    public static EqPreset? Find(string id) => All.FirstOrDefault(p => p.Id == id);
}

/// <summary>
/// User and imported presets, persisted as presets.json next to settings.json (atomic writes). Not thread-safe: the caller locks.
/// </summary>
public sealed class PresetStore
{
    private sealed class Document
    {
        public int Version { get; set; } = 1;
        public List<EqPreset> Presets { get; set; } = new();
    }

    private List<EqPreset> _presets;

    public PresetStore(string path)
    {
        Path = path;
        _presets = Load(path);
    }

    public string Path { get; }

    public static string PathFor(string settingsPath) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(settingsPath)) ?? ".", "presets.json");

    /// <summary>Built-ins first, then stored presets in creation order.</summary>
    public IReadOnlyList<EqPreset> All => BuiltInPresets.All.Concat(_presets).ToList();

    public IReadOnlyList<EqPreset> Stored => _presets;

    public EqPreset? Find(string id) => BuiltInPresets.Find(id) ?? _presets.FirstOrDefault(p => p.Id == id);

    public void Upsert(EqPreset preset)
    {
        if (preset.BuiltIn) throw new InvalidOperationException("Built-in presets cannot be stored.");
        var i = _presets.FindIndex(p => p.Id == preset.Id);
        if (i >= 0) _presets[i] = preset;
        else _presets.Add(preset);
    }

    public bool Remove(string id) => _presets.RemoveAll(p => p.Id == id) > 0;

    public static string NewId() => "u-" + Guid.NewGuid().ToString("n")[..12];

    private static List<EqPreset> Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new();
            var doc = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), SettingsStore.JsonOptions);
            var list = new List<EqPreset>();
            foreach (var p in doc?.Presets ?? new())
            {
                if (p is null || string.IsNullOrWhiteSpace(p.Id) || p.Source == PresetSource.BuiltIn || BuiltInPresets.Find(p.Id) is not null) continue;
                if (list.Any(x => x.Id == p.Id)) continue;
                p.Name = string.IsNullOrWhiteSpace(p.Name) ? p.Id : p.Name.Trim();
                if (p.Name.Length > EqLimits.PresetNameMaxLength) p.Name = p.Name[..EqLimits.PresetNameMaxLength];
                if (p.Channel is { } c && !EqLimits.HasEq(c)) p.Channel = null;
                p.Values ??= EqValues.Flat(p.Category);
                p.Values.Normalize(p.Category);
                list.Add(p);
            }
            return list;
        }
        catch (Exception)
        {
            try { File.Copy(path, path + ".corrupt", overwrite: true); } catch { }
            return new();
        }
    }

    public void Save()
    {
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new Document { Presets = _presets }, SettingsStore.JsonOptions));
        File.Move(tmp, Path, overwrite: true);
    }
}
