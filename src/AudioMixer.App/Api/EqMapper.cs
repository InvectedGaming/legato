using AudioMixer.Engine;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;
using EngineEqLimits = AudioMixer.Engine.Settings.EqLimits;

namespace AudioMixer.App.Api;

/// <summary>Engine EQ/preset types to the v1 contract and back.</summary>
public static class EqMapper
{
    public const int ResponsePointsMax = 1024;
    public const int ResponsePointsDefault = 128;
    public const int ResponseSampleRate = 48000;

    public static EqBandType ToApi(EqFilterType t) => (EqBandType)(int)t;

    public static EqFilterType ToEngine(EqBandType t) => (EqFilterType)(int)t;

    public static PresetOrigin ToApi(PresetSource s) => s switch
    {
        PresetSource.BuiltIn => PresetOrigin.BuiltIn,
        PresetSource.Sonar => PresetOrigin.Sonar,
        _ => PresetOrigin.User,
    };

    public static EqParameters Parameters(EqValues v) => new(v.Enabled, v.Preamp, v.BassBoost, v.TrebleBoost, v.VoiceClarity, v.Limiter,
        v.Bands.Select(b => new EqBand(b.Enabled, ToApi(b.Type), b.Frequency, b.Gain, b.Q)).ToList());

    public static ChannelEq ChannelEq(ChannelEqDto d) =>
        new(ApiMapper.ToApi(d.Channel), d.PresetId, d.PresetName, d.Modified, Parameters(d.Values));

    public static IReadOnlyList<ChannelEq> ChannelEqs(IEnumerable<ChannelEqDto> list) => list.Select(ChannelEq).ToList();

    public static PresetCategory ToApi(EqPresetCategory c) => c == EqPresetCategory.Mic ? PresetCategory.Mic : PresetCategory.Channel;

    public static Preset Preset(EqPreset p) =>
        new(p.Id, p.Name, p.BuiltIn, ToApi(p.Source), p.Channel is { } c ? ApiMapper.ToApi(c) : null, Parameters(p.Values), ToApi(p.Category));

    public static IReadOnlyList<Preset> Presets(IEnumerable<EqPreset> list) => list.Select(Preset).ToList();

    public static SonarImportReport Report(SonarImportResult r) => new(r.Source,
        r.Imported.Select(i => new SonarImportedPreset(Preset(i.Preset), i.Replaced, i.IgnoredFields, i.Warnings)).ToList(),
        r.Skipped.Select(s => new SonarSkippedConfig(s.Name, s.Role, s.Reason)).ToList(),
        r.BuiltInSkipped);

    public static EqRanges Ranges() => new(
        EngineEqLimits.EqChannels.Select(ApiMapper.ToApi).ToList(),
        EngineEqLimits.BandCount, EngineEqLimits.FrequencyMin, EngineEqLimits.FrequencyMax, EngineEqLimits.GainMin, EngineEqLimits.GainMax,
        EngineEqLimits.QMin, EngineEqLimits.QMax, EngineEqLimits.ToneMin, EngineEqLimits.ToneMax,
        EngineEqLimits.BassFrequency, EngineEqLimits.TrebleFrequency, EngineEqLimits.VoiceClarityFrequency,
        MeterScale.Round(20 * Math.Log10(EngineEqLimits.LimiterCeiling), 2), EngineEqLimits.PresetNameMaxLength, ResponsePointsMax);

    /// <summary>Validates an EQ update (field paths prefixed with <paramref name="prefix"/>). Mic values cannot turn the EQ limiter on.</summary>
    public static void Validate(Validator v, string prefix, EqUpdate? u, EqPresetCategory category = EqPresetCategory.Channel)
    {
        if (u is null) return;
        if (category == EqPresetCategory.Mic && u.Limiter == true)
            v.Add(prefix + "limiter", "The mic EQ has no limiter: the mic chain ends in its own (micProcessing.limiter).");
        v.Range(prefix + "preamp", u.Preamp, EngineEqLimits.ToneMin, EngineEqLimits.ToneMax);
        v.Range(prefix + "bassBoost", u.BassBoost, EngineEqLimits.ToneMin, EngineEqLimits.ToneMax);
        v.Range(prefix + "trebleBoost", u.TrebleBoost, EngineEqLimits.ToneMin, EngineEqLimits.ToneMax);
        v.Range(prefix + "voiceClarity", u.VoiceClarity, EngineEqLimits.ToneMin, EngineEqLimits.ToneMax);
        if (u.Bands is null) return;
        var seen = new HashSet<int>();
        for (var i = 0; i < u.Bands.Count; i++)
        {
            var b = u.Bands[i];
            var p = $"{prefix}bands[{i}]";
            if (b is null)
            {
                v.Add(p, "Must be an object.");
                continue;
            }
            if (b.Index is not { } idx) v.Add(p + ".index", "Required.");
            else if (idx < 0 || idx >= EngineEqLimits.BandCount) v.Add(p + ".index", $"Must be between 0 and {EngineEqLimits.BandCount - 1}.");
            else if (!seen.Add(idx)) v.Add(p + ".index", "Each band index may appear only once.");
            v.Range(p + ".frequency", b.Frequency, EngineEqLimits.FrequencyMin, EngineEqLimits.FrequencyMax);
            v.Range(p + ".gain", b.Gain, EngineEqLimits.GainMin, EngineEqLimits.GainMax);
            v.Range(p + ".q", b.Q, EngineEqLimits.QMin, EngineEqLimits.QMax);
        }
    }

    /// <summary>Applies a validated update to engine values.</summary>
    public static void Apply(EqValues v, EqUpdate? u)
    {
        if (u is null) return;
        if (u.Enabled is { } en) v.Enabled = en;
        if (u.Preamp is { } pre) v.Preamp = pre;
        if (u.BassBoost is { } bass) v.BassBoost = bass;
        if (u.TrebleBoost is { } tre) v.TrebleBoost = tre;
        if (u.VoiceClarity is { } vc) v.VoiceClarity = vc;
        if (u.Limiter is { } lim) v.Limiter = lim;
        foreach (var b in u.Bands ?? [])
        {
            var band = v.Bands[b.Index!.Value];
            if (b.Enabled is { } be) band.Enabled = be;
            if (b.Type is { } t) band.Type = ToEngine(t);
            if (b.Frequency is { } f) band.Frequency = f;
            if (b.Gain is { } g) band.Gain = g;
            if (b.Q is { } q) band.Q = q;
        }
    }

    /// <summary>Log-spaced magnitude response of a channel's EQ.</summary>
    public static EqResponse Response(ChannelEqDto d, int points)
    {
        var freqs = new double[points];
        var lo = Math.Log(EngineEqLimits.FrequencyMin);
        var hi = Math.Log(EngineEqLimits.FrequencyMax);
        for (var i = 0; i < points; i++) freqs[i] = Math.Exp(lo + (hi - lo) * i / (points - 1));
        var db = new double[points];
        EqProcessor.Response(d.Values, freqs, db, ResponseSampleRate);
        return new EqResponse(ApiMapper.ToApi(d.Channel), d.Values.Enabled, ResponseSampleRate,
            freqs.Select((f, i) => new EqResponsePoint(MeterScale.Round(f, 2), MeterScale.Round(db[i], 3))).ToList());
    }
}
