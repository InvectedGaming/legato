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

    /// <summary>Channels that have an EQ: the captured app channels (the mic path is a separate feature).</summary>
    public static bool HasEq(ChannelId c) => Channels.IsAppChannel(c);
}

/// <summary>One parametric band.</summary>
public sealed class EqBandSettings
{
    public bool Enabled { get; set; } = true;
    public EqFilterType Type { get; set; } = EqFilterType.Peaking;
    public double Frequency { get; set; } = 1000;
    /// <summary>dB; used by peaking and shelf types.</summary>
    public double Gain { get; set; }
    public double Q { get; set; } = EqLimits.DefaultQ;

    public EqBandSettings Clone() => new() { Enabled = Enabled, Type = Type, Frequency = Frequency, Gain = Gain, Q = Q };

    public void Normalize()
    {
        if (!Enum.IsDefined(Type)) Type = EqFilterType.Peaking;
        Frequency = Clamp(Frequency, EqLimits.FrequencyMin, EqLimits.FrequencyMax, 1000);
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
        foreach (var b in Bands) b.Normalize();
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

    public void Normalize()
    {
        Values ??= EqValues.Flat();
        Values.Normalize();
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

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Channel the preset is meant for (a UI hint and filter), or null for any channel. Any preset can be applied to any EQ channel.</summary>
    public ChannelId? Channel { get; set; }
    public PresetSource Source { get; set; } = PresetSource.User;
    /// <summary>For Sonar imports: the Sonar config id, so a re-import replaces instead of duplicating.</summary>
    public string? SourceId { get; set; }
    public EqValues Values { get; set; } = EqValues.Flat();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool BuiltIn => Source == PresetSource.BuiltIn;

    public EqPreset Clone() => new() { Id = Id, Name = Name, Channel = Channel, Source = Source, SourceId = SourceId, Values = Values.Clone() };
}
