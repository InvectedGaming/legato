using System.Text.Json;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Model;

namespace AudioMixer.Engine.Settings;

/// <summary>Fixed presets shipped with the app. Ids are stable.</summary>
public static class BuiltInPresets
{
    public static readonly IReadOnlyList<EqPreset> All = Build();

    private static List<EqPreset> Build()
    {
        EqPreset P(string id, string name, ChannelId? channel, Action<EqValues> edit)
        {
            var category = channel == ChannelId.Mic ? EqPresetCategory.Mic : EqPresetCategory.Channel;
            var v = EqValues.Flat(category);
            edit(v);
            v.Normalize(category);
            return new EqPreset { Id = id, Name = name, Channel = channel, Source = PresetSource.BuiltIn, Values = v };
        }

        static void Band(EqValues v, int i, double gain, EqFilterType type = EqFilterType.Peaking, double? freq = null, double? q = null)
        {
            var b = v.Bands[i];
            b.Gain = gain;
            b.Type = type;
            if (freq is { } f) b.Frequency = f;
            if (q is { } qq) b.Q = qq;
        }

        return new List<EqPreset>
        {
            P(EqPreset.FlatId, "Flat", null, _ => { }),
            P("bass-boost", "Bass Boost", null, v => { v.BassBoost = 6; v.Preamp = -2; }),
            P("bright", "Bright", null, v => { v.TrebleBoost = 5; Band(v, 7, 2); }),
            P("loudness", "Loudness", null, v => { v.BassBoost = 5; v.TrebleBoost = 4; v.Preamp = -3; }),
            P("footsteps", "Footsteps", ChannelId.Game, v =>
            {
                Band(v, 1, -4); Band(v, 2, -3); Band(v, 6, 3); Band(v, 7, 5); Band(v, 8, 2);
            }),
            P("voice-clarity", "Voice Clarity", ChannelId.Chat, v =>
            {
                Band(v, 0, 0, EqFilterType.HighPass, 80, 0.7071);
                Band(v, 3, -2);
                v.VoiceClarity = 4;
            }),
            P("movie-dialog", "Movie Dialog", ChannelId.Media, v =>
            {
                Band(v, 2, -2); Band(v, 5, 2); Band(v, 6, 3); Band(v, 7, 2); v.BassBoost = 2; v.Preamp = -2;
            }),

            // Mic presets (category mic): voice-oriented, gentle, with headroom for the compressor and limiter after the EQ.
            P(EqPreset.MicFlatId, "Flat", ChannelId.Mic, _ => { }),
            P("mic-broadcast", "Broadcast", ChannelId.Mic, v =>
            {
                Band(v, 0, 0, EqFilterType.HighPass, 90, 0.7071); // rumble and plosive thumps
                Band(v, 2, 2, EqFilterType.Peaking, 140, 1.0);   // chest / proximity body
                Band(v, 4, -3, EqFilterType.Peaking, 350, 1.2);  // boxiness
                Band(v, 7, 3, EqFilterType.Peaking, 4000, 1.0);  // presence
                Band(v, 8, 2, EqFilterType.HighShelf, 10000, 0.7071); // air
                v.Preamp = -2;
            }),
            P("mic-warm", "Warm", ChannelId.Mic, v =>
            {
                Band(v, 0, 0, EqFilterType.HighPass, 70, 0.7071);
                Band(v, 2, 3, EqFilterType.LowShelf, 200, 0.7071);
                Band(v, 7, -2, EqFilterType.Peaking, 5000, 1.0); // softens sibilance and harshness
                v.Preamp = -2;
            }),
            P("mic-clarity", "Clarity", ChannelId.Mic, v =>
            {
                Band(v, 0, 0, EqFilterType.HighPass, 100, 0.7071);
                Band(v, 3, -3, EqFilterType.Peaking, 250, 1.0);  // mud
                v.VoiceClarity = 4;                              // 3 kHz intelligibility
                Band(v, 8, 1.5, EqFilterType.HighShelf, 8000, 0.7071);
                v.Preamp = -1;
            }),
        };
    }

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
