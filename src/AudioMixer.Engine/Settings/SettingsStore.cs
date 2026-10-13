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

    /// <summary>
    /// Path of the one-time backup kept when a file written by an older version is migrated: <c>settings.json.bak-v&lt;old&gt;</c>
    /// (docs/BEHAVIOUR.md "Settings file").
    /// </summary>
    public string BackupPath(int oldVersion) => Path + ".bak-v" + oldVersion;

    public MixerSettings Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                var bytes = File.ReadAllBytes(Path);
                var s = JsonSerializer.Deserialize<MixerSettings>(new System.Text.UTF8Encoding(false).GetString(StripBom(bytes)), JsonOptions);
                if (s is not null)
                {
                    var fileVersion = s.Version; // what the file says; Normalize sets the current version
                    s.Normalize();
                    if (fileVersion < MixerSettings.CurrentVersion) KeepBackup(fileVersion, bytes);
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

    private static ReadOnlySpan<byte> StripBom(byte[] b) =>
        b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF ? b.AsSpan(3) : b;

    /// <summary>Copies the original bytes of an older file to <see cref="BackupPath"/> before it is rewritten as version 4.
    /// An existing backup is never overwritten, so it keeps the first migrated original.</summary>
    private void KeepBackup(int fileVersion, byte[] bytes)
    {
        try
        {
            using var f = new FileStream(BackupPath(fileVersion), FileMode.CreateNew, FileAccess.Write);
            f.Write(bytes);
        }
        catch (IOException) { } // already there (or not writable): the migration goes ahead without a new backup
        catch (UnauthorizedAccessException) { }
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
