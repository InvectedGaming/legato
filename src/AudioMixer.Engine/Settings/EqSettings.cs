using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Model;

namespace AudioMixer.Engine.Settings;

/// <summary>Ranges and fixed design values of the per-channel EQ. The API publishes these as limits.</summary>
public static class EqLimits
{
    public const int BandCount = 10;
    public const double FrequencyMin = 20;
    public const double FrequencyMax = 20000;
    public const double GainMin = -12;
    public const double GainMax = 12;
    public const double QMin = 0.1;
    public const double QMax = 10;
    /// <summary>Range of preamp, bass boost, treble boost and voice clarity (dB).</summary>
    public const double ToneMin = -12;
    public const double ToneMax = 12;
    public const int PresetNameMaxLength = 40;
    public const int MaxUserPresets = 500;

    /// <summary>Bass boost: low shelf at this frequency (Hz), Q 0.7071.</summary>
    public const double BassFrequency = 100;
    /// <summary>Treble boost: high shelf at this frequency (Hz), Q 0.7071.</summary>
    public const double TrebleFrequency = 8000;
    /// <summary>Voice clarity: peaking filter at this frequency (Hz).</summary>
    public const double VoiceClarityFrequency = 3000;
    public const double VoiceClarityQ = 1.0;
    public const double ShelfQ = 0.7071;
    /// <summary>Safety limiter ceiling (linear; 1 = 0 dBFS).</summary>
    public const float LimiterCeiling = 1f;

    /// <summary>Default band centre frequencies (ISO octave bands).</summary>
    public static readonly double[] DefaultFrequencies = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
    public const double DefaultQ = 1.41;

    /// <summary>Channels that have an EQ: the captured app channels and the mic (an EQ stage inside the mic processing chain).</summary>
    public static bool HasEq(ChannelId c) => Channels.IsAppChannel(c) || c == ChannelId.Mic;

    /// <summary>Preset category a channel uses: mic presets apply only to the mic, channel presets only to Game/Chat/Media/Aux.</summary>
    public static EqPresetCategory CategoryFor(ChannelId c) => c == ChannelId.Mic ? EqPresetCategory.Mic : EqPresetCategory.Channel;

    /// <summary>Every channel with an EQ, in API order: Game, Chat, Media, Aux, Mic.</summary>
    public static IReadOnlyList<ChannelId> EqChannels { get; } = Channels.AppChannels.Append(ChannelId.Mic).ToArray();
}

/// <summary>
/// Preset categories. A preset belongs to exactly one: channel presets (EQ of Game/Chat/Media/Aux, with the EQ's own safety limiter)
/// and mic presets (the EQ stage of the mic chain, which never has a limiter of its own because the chain ends in the mic limiter).
/// The category is derived from the preset's channel: Mic means a mic preset; null or an app channel means a channel preset.
/// </summary>
public enum EqPresetCategory
{
    Channel,
    Mic,
}

/// <summary>One parametric band.</summary>
public sealed class EqBandSettings
{
    public bool Enabled { get; set; } = true;
    public EqFilterType Type { get; set; } = EqFilterType.Peaking;
    /// <summary>Hz. NaN until set: a band read from a file without a frequency gets its slot's default (<see cref="EqLimits.DefaultFrequencies"/>)
    /// when normalized, not one fixed value.</summary>
    public double Frequency { get; set; } = double.NaN;
    /// <summary>dB; used by peaking and shelf types.</summary>
    public double Gain { get; set; }
    public double Q { get; set; } = EqLimits.DefaultQ;

    public EqBandSettings Clone() => new() { Enabled = Enabled, Type = Type, Frequency = Frequency, Gain = Gain, Q = Q };

    public void Normalize() => Normalize(-1);

    /// <param name="index">Band slot 0..9, for the default frequency of a band without one (1000 Hz when unknown).</param>
    public void Normalize(int index)
    {
        if (!Enum.IsDefined(Type)) Type = EqFilterType.Peaking;
        Frequency = Clamp(Frequency, EqLimits.FrequencyMin, EqLimits.FrequencyMax,
            index >= 0 && index < EqLimits.DefaultFrequencies.Length ? EqLimits.DefaultFrequencies[index] : 1000);
        Gain = Clamp(Gain, EqLimits.GainMin, EqLimits.GainMax, 0);
        Q = Clamp(Q, EqLimits.QMin, EqLimits.QMax, EqLimits.DefaultQ);
    }

    internal static double Clamp(double v, double min, double max, double fallback) => double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

    public bool ValueEquals(EqBandSettings o) =>
        Enabled == o.Enabled && Type == o.Type && Close(Frequency, o.Frequency) && Close(Gain, o.Gain) && Close(Q, o.Q);

    internal static bool Close(double a, double b) => Math.Abs(a - b) < 1e-6;
}

/// <summary>
/// The full set of EQ values of one channel or preset. Processing order: preamp, the 10 bands, bass boost, treble boost,
/// voice clarity, safety limiter. Instances handed to the audio thread are never mutated afterwards.
/// </summary>
public sealed class EqValues
{
    /// <summary>Global EQ enable. False = the channel passes through untouched (limiter included).</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>General gain before the filters, dB.</summary>
    public double Preamp { get; set; }
    /// <summary>Low shelf at <see cref="EqLimits.BassFrequency"/>, dB.</summary>
    public double BassBoost { get; set; }
    /// <summary>High shelf at <see cref="EqLimits.TrebleFrequency"/>, dB.</summary>
    public double TrebleBoost { get; set; }
    /// <summary>Presence peak at <see cref="EqLimits.VoiceClarityFrequency"/>, dB.</summary>
    public double VoiceClarity { get; set; }
    /// <summary>Output safety limiter (ceiling 0 dBFS).</summary>
    public bool Limiter { get; set; } = true;
    public List<EqBandSettings> Bands { get; set; } = DefaultBands();

    public static List<EqBandSettings> DefaultBands() =>
        EqLimits.DefaultFrequencies.Select(f => new EqBandSettings { Frequency = f }).ToList();

    public static EqValues Flat() => new();

    /// <summary>Flat values for a preset category. Mic values never carry the EQ limiter (the mic chain has its own).</summary>
    public static EqValues Flat(EqPresetCategory category) => new() { Limiter = category != EqPresetCategory.Mic };

    /// <summary><see cref="Normalize"/> plus the category rule: mic values have no EQ limiter.</summary>
    public void Normalize(EqPresetCategory category)
    {
        Normalize();
        if (category == EqPresetCategory.Mic) Limiter = false;
    }

    public EqValues Clone() => new()
    {
        Enabled = Enabled, Preamp = Preamp, BassBoost = BassBoost, TrebleBoost = TrebleBoost, VoiceClarity = VoiceClarity, Limiter = Limiter,
        Bands = Bands.Select(b => b.Clone()).ToList(),
    };

    /// <summary>Exactly <see cref="EqLimits.BandCount"/> bands, all values finite and in range.</summary>
    public void Normalize()
    {
        Preamp = EqBandSettings.Clamp(Preamp, EqLimits.ToneMin, EqLimits.ToneMax, 0);
        BassBoost = EqBandSettings.Clamp(BassBoost, EqLimits.ToneMin, EqLimits.ToneMax, 0);
        TrebleBoost = EqBandSettings.Clamp(TrebleBoost, EqLimits.ToneMin, EqLimits.ToneMax, 0);
        VoiceClarity = EqBandSettings.Clamp(VoiceClarity, EqLimits.ToneMin, EqLimits.ToneMax, 0);
        Bands ??= DefaultBands();
        Bands = Bands.Where(b => b is not null).Take(EqLimits.BandCount).ToList();
        for (var i = Bands.Count; i < EqLimits.BandCount; i++) Bands.Add(new EqBandSettings { Frequency = EqLimits.DefaultFrequencies[i] });
        for (var i = 0; i < Bands.Count; i++) Bands[i].Normalize(i);
    }

    public bool ValueEquals(EqValues o) =>
        Enabled == o.Enabled && Limiter == o.Limiter && EqBandSettings.Close(Preamp, o.Preamp) && EqBandSettings.Close(BassBoost, o.BassBoost) &&
        EqBandSettings.Close(TrebleBoost, o.TrebleBoost) && EqBandSettings.Close(VoiceClarity, o.VoiceClarity) &&
        Bands.Count == o.Bands.Count && Bands.Zip(o.Bands).All(p => p.First.ValueEquals(p.Second));
}

/// <summary>Persisted EQ of one channel: its values and the preset they came from.</summary>
public sealed class ChannelEqSettings
{
    /// <summary>Preset last applied to this channel, or null (custom). "Modified" = values differ from that preset.</summary>
    public string? PresetId { get; set; } = EqPreset.FlatId;
    public EqValues Values { get; set; } = EqValues.Flat();

    public ChannelEqSettings Clone() => new() { PresetId = PresetId, Values = Values.Clone() };

    /// <summary>Default EQ of a channel: Flat (the mic gets the mic Flat preset, without the EQ limiter).</summary>
    public static ChannelEqSettings Default(ChannelId channel) => EqLimits.CategoryFor(channel) == EqPresetCategory.Mic
        ? new ChannelEqSettings { PresetId = EqPreset.MicFlatId, Values = EqValues.Flat(EqPresetCategory.Mic) }
        : new ChannelEqSettings();

    public void Normalize() => Normalize(EqPresetCategory.Channel);

    public void Normalize(EqPresetCategory category)
    {
        Values ??= EqValues.Flat(category);
        Values.Normalize(category);
        if (string.IsNullOrWhiteSpace(PresetId)) PresetId = null;
    }
}

public enum PresetSource
{
    BuiltIn,
    User,
    Sonar,
}

/// <summary>A named set of EQ values. Built-in presets are fixed; user and Sonar-imported ones live in presets.json.</summary>
public sealed class EqPreset
{
    public const string FlatId = "flat";
    public const string MicFlatId = "mic-flat";

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Channel the preset is meant for, or null for any app channel. Mic = a mic preset (see <see cref="Category"/>).
    /// Within the channel category this is only a UI hint: a channel preset can be applied to any of Game/Chat/Media/Aux.</summary>
    public ChannelId? Channel { get; set; }

    /// <summary>Derived from <see cref="Channel"/>: Mic for mic presets, Channel otherwise. Presets apply only within their category.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public EqPresetCategory Category => Channel == ChannelId.Mic ? EqPresetCategory.Mic : EqPresetCategory.Channel;
    public PresetSource Source { get; set; } = PresetSource.User;
    /// <summary>For Sonar imports: the Sonar config id, so a re-import replaces instead of duplicating.</summary>
    public string? SourceId { get; set; }
    public EqValues Values { get; set; } = EqValues.Flat();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool BuiltIn => Source == PresetSource.BuiltIn;

    public EqPreset Clone() => new() { Id = Id, Name = Name, Channel = Channel, Source = Source, SourceId = SourceId, Values = Values.Clone() };
}
