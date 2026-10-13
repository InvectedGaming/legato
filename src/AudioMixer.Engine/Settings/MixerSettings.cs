using AudioMixer.Engine.Model;

namespace AudioMixer.Engine.Settings;

public sealed class FaderSettings
{
    /// <summary>0..100 (percent of the fader travel).</summary>
    public double Volume { get; set; } = 100;
    public bool Muted { get; set; }

    public FaderSettings Clone() => new() { Volume = Volume, Muted = Muted };
}

public sealed class ChannelSettings
{
    public FaderSettings Monitor { get; set; } = new();
    public FaderSettings Stream { get; set; } = new();

    public FaderSettings Get(Bus bus) => bus == Bus.Monitor ? Monitor : Stream;
}

public sealed class MasterSettings
{
    public FaderSettings Monitor { get; set; } = new();
    public FaderSettings Stream { get; set; } = new();
    /// <summary>Monitoring output (headphones). Matched by ID first, then by name. Both null in a new file: the Windows default
    /// output is used until the user picks one (docs/BEHAVIOUR.md "Device selection").</summary>
    public string? OutputDeviceId { get; set; }
    public string? OutputDeviceName { get; set; }

    public FaderSettings Get(Bus bus) => bus == Bus.Monitor ? Monitor : Stream;
}

public sealed class MicSettings
{
    /// <summary>Microphone. Matched like the output device; both null in a new file (the Windows default input).</summary>
    public string? InputDeviceId { get; set; }
    public string? InputDeviceName { get; set; }
    /// <summary>Mic level sent to the Mic cable (what Discord etc. hear). Mute here mutes the mic everywhere.</summary>
    public FaderSettings Main { get; set; } = new();
    /// <summary>Sidetone into the monitoring mix. Off by default.</summary>
    public FaderSettings Monitor { get; set; } = new() { Volume = 50, Muted = true };
    /// <summary>Mic into the streaming mix.</summary>
    public FaderSettings Stream { get; set; } = new();
    /// <summary>Mic processing chain (gain, high-pass, noise suppression, gate, compressor, limiter). Added in settings version 2;
    /// older files get the defaults with processing off.</summary>
    public MicProcessingSettings Processing { get; set; } = new();
}

public sealed class MixerSettings
{
    /// <summary>1 = original (eq was a reserved, unused field); 2 = adds mic.processing and per-channel eq; 3 was used by two
    /// separately built branches: the rename build (adds windowsDeviceNames and reapplyDeviceNames) and the mic EQ build (adds
    /// eq.Mic, the EQ stage of the mic chain); 4 = both.
    /// <see cref="Normalize"/> migrates every older shape additively, by the fields present rather than the version number: a v1
    /// file, a v1 file that already carries eq (written by the pre-merge EQ build), a v2 file without eq (written by the pre-merge
    /// mic build), a v2 file without the mic EQ, a rename v3 file (device names, no mic EQ) and a mic EQ v3 file (mic EQ, no device
    /// names). Missing mic processing gets the defaults with processing off; missing eq channels get the flat EQ (the mic: the mic
    /// Flat preset, which is on and transparent, so an upgraded mic sounds exactly as before); missing device names mean no names
    /// applied and re-apply on.</summary>
    public const int CurrentVersion = 4;

    public int Version { get; set; } = CurrentVersion;

    /// <summary>User-editable display names. Never written to Windows.</summary>
    public Dictionary<ChannelId, string> DisplayNames { get; set; } = DefaultNames();

    /// <summary>Game, Chat, Media, Aux.</summary>
    public Dictionary<ChannelId, ChannelSettings> Channels { get; set; } = DefaultChannels();

    public MasterSettings Master { get; set; } = new();
    public MicSettings Mic { get; set; } = new();

    /// <summary>-1 = full Game, 0 = balanced (both 100%), +1 = full Chat. Affects monitoring only.</summary>
    public double ChatMix { get; set; }

    /// <summary>ChatMix channel pair. Balance -1 = left 100% and right silent, +1 = the reverse. Old files without these fields get Game/Chat.</summary>
    public ChannelId ChatMixLeft { get; set; } = ChannelId.Game;
    public ChannelId ChatMixRight { get; set; } = ChannelId.Chat;

    /// <summary>A valid ChatMix pair: two different app channels (Mic and Stream cannot be in the pair).</summary>
    public static bool IsValidChatMixPair(ChannelId left, ChannelId right) =>
        left != right && Model.Channels.IsAppChannel(left) && Model.Channels.IsAppChannel(right);

    /// <summary>Process name (lower-case, no .exe) to the channel the user assigned it to. Informational; Windows stores the real routing.</summary>
    public Dictionary<string, ChannelId> AppAssignments { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Windows names the app gave the virtual cables through the rename helper: line number to device description
    /// (written to both the playback and the recording endpoint). Empty = Windows keeps the driver's "Line N".
    /// </summary>
    public Dictionary<int, string> WindowsDeviceNames { get; set; } = new();

    /// <summary>At start, rename the cables again when Windows shows a different name (a driver update resets them). Needs the helper.</summary>
    public bool ReapplyDeviceNames { get; set; } = true;

    /// <summary>Per-channel EQ (Game, Chat, Media, Aux, and since version 3 Mic). Presets themselves live in presets.json.</summary>
    public Dictionary<ChannelId, ChannelEqSettings>? Eq { get; set; }

    public ChannelEqSettings ChannelEq(ChannelId id)
    {
        Eq ??= new();
        if (!Eq.TryGetValue(id, out var e) || e is null)
            Eq[id] = e = ChannelEqSettings.Default(id);
        return e;
    }

    public static Dictionary<ChannelId, string> DefaultNames() => Model.Channels.All.ToDictionary(c => c, c => c.ToString());

    public static Dictionary<ChannelId, ChannelSettings> DefaultChannels() =>
        Model.Channels.AppChannels.ToDictionary(c => c, _ => new ChannelSettings());

    public ChannelSettings Channel(ChannelId id)
    {
        if (!Channels.TryGetValue(id, out var c))
            Channels[id] = c = new ChannelSettings();
        return c;
    }

    /// <summary>Maximum display-name length (characters, after trimming). The API publishes it as limits.nameMaxLength.</summary>
    public const int NameMaxLength = 40;

    /// <summary>
    /// A display name as stored: trimmed and cut to <see cref="NameMaxLength"/>; empty, whitespace-only, or containing a control
    /// character = the default name (the channel id, e.g. "Game"; "Stream" for the streaming mix). Applied on load, so a
    /// hand-edited file cannot carry a name the API would reject.
    /// </summary>
    public static string NormalizeDisplayName(ChannelId id, string? name)
    {
        var t = (name ?? "").Trim();
        if (t.Length == 0 || t.Any(char.IsControl)) return id.ToString();
        return t.Length > NameMaxLength ? t[..NameMaxLength].TrimEnd() : t;
    }

    public string DisplayName(ChannelId id) =>
        DisplayNames.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? n : id.ToString();

    /// <summary>Fill gaps and clamp values after loading an older or hand-edited file.</summary>
    public void Normalize()
    {
        DisplayNames ??= DefaultNames();
        foreach (var c in Model.Channels.All)
            DisplayNames[c] = NormalizeDisplayName(c, DisplayNames.TryGetValue(c, out var n) ? n : null);
        Channels ??= DefaultChannels();
        foreach (var c in Model.Channels.AppChannels) Channel(c);
        foreach (var k in Channels.Keys.Where(k => !Model.Channels.IsAppChannel(k)).ToList()) Channels.Remove(k);
        Master ??= new MasterSettings();
        Master.Monitor ??= new FaderSettings();
        Master.Stream ??= new FaderSettings();
        Mic ??= new MicSettings();
        Mic.Main ??= new FaderSettings();
        Mic.Monitor ??= new FaderSettings { Volume = 50, Muted = true };
        Mic.Stream ??= new FaderSettings();
        Mic.Processing ??= new MicProcessingSettings();
        Mic.Processing.Normalize();
        // Keys are process names, compared case-insensitively (the last of two keys that differ only in case wins); only app channels.
        var assignments = new Dictionary<string, ChannelId>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in AppAssignments ?? new())
            if (!string.IsNullOrWhiteSpace(kv.Key) && Model.Channels.IsAppChannel(kv.Value)) assignments[kv.Key] = kv.Value;
        AppAssignments = assignments;
        ChatMix = double.IsFinite(ChatMix) ? Math.Clamp(ChatMix, -1, 1) : 0;
        if (!IsValidChatMixPair(ChatMixLeft, ChatMixRight)) { ChatMixLeft = ChannelId.Game; ChatMixRight = ChannelId.Chat; }
        foreach (var f in AllFaders()) f.Volume = double.IsFinite(f.Volume) ? Math.Clamp(f.Volume, 0, 100) : 100;
        Eq ??= new();
        foreach (var k in Eq.Keys.Where(k => !EqLimits.HasEq(k)).ToList()) Eq.Remove(k);
        foreach (var c in EqLimits.EqChannels) ChannelEq(c).Normalize(EqLimits.CategoryFor(c));
        WindowsDeviceNames = (WindowsDeviceNames ?? new())
            .Where(kv => kv.Key is >= 1 and <= 64 && Helper.Protocol.NameRules.TryNormalize(kv.Value, out _, out _) && !Helper.Protocol.NameRules.IsDriverLabel(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Trim());
        Version = CurrentVersion;
    }

    private IEnumerable<FaderSettings> AllFaders()
    {
        foreach (var c in Channels.Values) { yield return c.Monitor; yield return c.Stream; }
        yield return Master.Monitor; yield return Master.Stream;
        yield return Mic.Main; yield return Mic.Monitor; yield return Mic.Stream;
    }
}
