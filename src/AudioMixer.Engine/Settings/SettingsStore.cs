using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioMixer.Engine.Settings;

/// <summary>Loads/saves <see cref="MixerSettings"/> as JSON. Writes atomically (temp file + replace).</summary>
public sealed class SettingsStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // Enum names are written as declared ("Game", "Peaking"); reading accepts any letter case but never numbers (docs/BEHAVIOUR.md "Settings file").
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) },
    };

    public SettingsStore(string path)
    {
        Path = path;
    }

    public string Path { get; }

    public static string DefaultPath =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "audiomixer", "settings.json");

    public MixerSettings Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                var s = JsonSerializer.Deserialize<MixerSettings>(File.ReadAllText(Path), JsonOptions);
                if (s is not null)
                {
                    s.Normalize();
                    return s;
                }
            }
        }
        catch (Exception)
        {
            // Corrupt file: keep a copy for the user and start fresh.
            try { File.Copy(Path, Path + ".corrupt", overwrite: true); } catch { }
        }
        var fresh = new MixerSettings();
        fresh.Normalize();
        return fresh;
    }

    public void Save(MixerSettings settings)
    {
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = Serialize(settings);
        try
        {
            if (File.Exists(Path) && File.ReadAllText(Path) == json) return; // nothing changed: leave the file alone
        }
        catch (IOException) { }
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, Path, overwrite: true);
    }

    public static string Serialize(MixerSettings s) => JsonSerializer.Serialize(s, JsonOptions);

    public static MixerSettings Deserialize(string json)
    {
        var s = JsonSerializer.Deserialize<MixerSettings>(json, JsonOptions) ?? new MixerSettings();
        s.Normalize();
        return s;
    }

    public static MixerSettings DeepClone(MixerSettings s) => Deserialize(Serialize(s));

    public static MicProcessingSettings DeepClone(MicProcessingSettings s)
    {
        var copy = JsonSerializer.Deserialize<MicProcessingSettings>(JsonSerializer.Serialize(s, JsonOptions), JsonOptions) ?? new MicProcessingSettings();
        copy.Normalize();
        return copy;
    }
}
