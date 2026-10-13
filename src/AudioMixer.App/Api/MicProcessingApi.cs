using AudioMixer.Engine;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Dsp.Mic;
using AudioMixer.Engine.Settings;

namespace AudioMixer.App.Api;

/// <summary>Engine mic-processing types to the v1 contract (derived values such as status, latency and effective compressor parameters are computed here).</summary>
public static class MicProcessingMapper
{
    public const string DenoiserEngine = "rnnoise";

    public static MicProcessing Map(MixerStateDto s)
    {
        var p = s.Mic.Processing;
        var micStream = s.Engine.FirstOrDefault(x => x.Slot == EngineSlot.CaptureMic);
        var running = micStream is { State: "Running" };
        var rate = micStream?.SampleRate ?? 0;
        var available = s.Mic.NoiseSuppressorError is null;
        string? status =
            !available ? s.Mic.NoiseSuppressorError
            : !p.Enabled ? "Mic processing is off."
            : !p.NoiseSuppression.Enabled ? "Noise suppression is off."
            : !running ? "The mic is not running."
            : !NoiseSuppressor.SupportsRate(rate) ? $"The mic runs at {rate} Hz; noise suppression supports {SincResampler.MinRate}..{SincResampler.MaxRate} Hz."
            : null;
        var active = status is null;
        var resampled = running && rate != NoiseSuppressor.SampleRate && NoiseSuppressor.SupportsRate(rate);
        var nsLatency = MeterScale.Round(NoiseSuppressor.LatencyMsAt(running ? rate : NoiseSuppressor.SampleRate), 2);
        var c = p.Compressor;
        var eff = c.Mode == CompressorMode.Manual
            ? SimpleCompressor.Manual(c.ThresholdDb, c.Ratio, c.AttackMs, c.ReleaseMs, c.KneeDb, c.MakeupDb)
            : SimpleCompressor.Effective(c.Amount);
        return new MicProcessing(p.Enabled, Enum.GetValues<MicStageId>(), active ? nsLatency : 0,
            new MicInputGain(p.InputGain.Enabled, p.InputGain.GainDb),
            new MicHighPass(p.HighPass.Enabled, p.HighPass.FrequencyHz),
            new MicNoiseSuppression(p.NoiseSuppression.Enabled, p.NoiseSuppression.Strength, DenoiserEngine, available, active, status, nsLatency,
                resampled),
            new MicGate(p.Gate.Enabled, p.Gate.ThresholdDb, p.Gate.HysteresisDb, p.Gate.AttackMs, p.Gate.HoldMs, p.Gate.ReleaseMs, p.Gate.RangeDb),
            new MicCompressor(c.Enabled, c.Mode == CompressorMode.Manual ? MicCompressorMode.Manual : MicCompressorMode.Simple, c.Amount,
                c.ThresholdDb, c.Ratio, c.AttackMs, c.ReleaseMs, c.KneeDb, c.MakeupDb,
                new MicCompressorParams(eff.ThresholdDb, eff.Ratio, eff.AttackMs, eff.ReleaseMs, eff.KneeDb, eff.MakeupDb)),
            new MicLimiter(p.Limiter.Enabled, p.Limiter.CeilingDb, p.Limiter.ReleaseMs));
    }

    private static double Db(float v) => float.IsFinite(v) ? MeterScale.Round(Math.Max(0, v), 1) : 0;

    public static MicMeters Meters(MicProcessingMeters m) => new(m.Active, MeterScale.ToLevel(m.Input), MeterScale.ToLevel(m.Output), m.GateOpen,
        Db(m.GateReductionDb), Db(m.CompressorReductionDb), Db(m.LimiterReductionDb),
        m.VoiceProbability is { } v && float.IsFinite(v) ? MeterScale.Round(Math.Clamp(v, 0, 1), 3) : null);

    private static MicParamRange Rg(ParamRange r) => new(r.Min, r.Max);

    public static MicProcessingLimits Limits() => new(
        Rg(MicProcessingRanges.InputGainDb), Rg(MicProcessingRanges.HighPassHz), Rg(MicProcessingRanges.Strength),
        Rg(MicProcessingRanges.GateThresholdDb), Rg(MicProcessingRanges.GateHysteresisDb), Rg(MicProcessingRanges.GateAttackMs),
        Rg(MicProcessingRanges.GateHoldMs), Rg(MicProcessingRanges.GateReleaseMs), Rg(MicProcessingRanges.GateRangeDb),
        Rg(MicProcessingRanges.CompAmount), Rg(MicProcessingRanges.CompThresholdDb), Rg(MicProcessingRanges.CompRatio),
        Rg(MicProcessingRanges.CompAttackMs), Rg(MicProcessingRanges.CompReleaseMs), Rg(MicProcessingRanges.CompKneeDb),
        Rg(MicProcessingRanges.CompMakeupDb), Rg(MicProcessingRanges.LimiterCeilingDb), Rg(MicProcessingRanges.LimiterReleaseMs));
}

/// <summary>/api/v1/channels/mic/processing routes.</summary>
public static class MicProcessingEndpoints
{
    public const string Path = "/channels/mic/processing";

    public static void MapMicProcessing(this RouteGroupBuilder api)
    {
        api.MapGet(Path, (StateTracker t) => TypedResults.Ok(t.Current.MicProcessing))
            .WithName("getMicProcessing").WithTags("Mic processing").WithSummary("Mic processing chain (all stages)");
        api.MapPatch(Path, (MicProcessingUpdate body, MixerService svc, StateTracker t) =>
            {
                Validate(body);
                svc.UpdateMicProcessing(p => Apply(p, body));
                return TypedResults.Ok(t.Publish().MicProcessing);
            })
            .WithName("updateMicProcessing").WithTags("Mic processing")
            .WithSummary("Partially update the mic processing chain (global switch and/or any stage)")
            .ProducesProblem(400);
        api.MapPost(Path + "/reset", (MixerService svc, StateTracker t) =>
            {
                svc.ApplyPreset(Engine.Model.ChannelId.Mic, EqPreset.MicFlatId); // the eq stage too
                svc.UpdateMicProcessing(p =>
                {
                    var d = new MicProcessingSettings { Enabled = p.Enabled };
                    p.InputGain = d.InputGain;
                    p.HighPass = d.HighPass;
                    p.NoiseSuppression = d.NoiseSuppression;
                    p.Gate = d.Gate;
                    p.Compressor = d.Compressor;
                    p.Limiter = d.Limiter;
                });
                return TypedResults.Ok(t.Publish().MicProcessing);
            })
            .WithName("resetMicProcessing").WithTags("Mic processing")
            .WithSummary("Reset every stage to its defaults, including the mic EQ (mic Flat preset, on). The global on/off switch is kept");
    }

    private static void Validate(MicProcessingUpdate b)
    {
        var v = new Validator();
        void R(string field, double? value, ParamRange r) => v.Range(field, value, r.Min, r.Max);
        R("inputGain.gainDb", b.InputGain?.GainDb, MicProcessingRanges.InputGainDb);
        R("highPass.frequencyHz", b.HighPass?.FrequencyHz, MicProcessingRanges.HighPassHz);
        R("noiseSuppression.strength", b.NoiseSuppression?.Strength, MicProcessingRanges.Strength);
        R("gate.thresholdDb", b.Gate?.ThresholdDb, MicProcessingRanges.GateThresholdDb);
        R("gate.hysteresisDb", b.Gate?.HysteresisDb, MicProcessingRanges.GateHysteresisDb);
        R("gate.attackMs", b.Gate?.AttackMs, MicProcessingRanges.GateAttackMs);
        R("gate.holdMs", b.Gate?.HoldMs, MicProcessingRanges.GateHoldMs);
        R("gate.releaseMs", b.Gate?.ReleaseMs, MicProcessingRanges.GateReleaseMs);
        R("gate.rangeDb", b.Gate?.RangeDb, MicProcessingRanges.GateRangeDb);
        R("compressor.amount", b.Compressor?.Amount, MicProcessingRanges.CompAmount);
        R("compressor.thresholdDb", b.Compressor?.ThresholdDb, MicProcessingRanges.CompThresholdDb);
        R("compressor.ratio", b.Compressor?.Ratio, MicProcessingRanges.CompRatio);
        R("compressor.attackMs", b.Compressor?.AttackMs, MicProcessingRanges.CompAttackMs);
        R("compressor.releaseMs", b.Compressor?.ReleaseMs, MicProcessingRanges.CompReleaseMs);
        R("compressor.kneeDb", b.Compressor?.KneeDb, MicProcessingRanges.CompKneeDb);
        R("compressor.makeupDb", b.Compressor?.MakeupDb, MicProcessingRanges.CompMakeupDb);
        R("limiter.ceilingDb", b.Limiter?.CeilingDb, MicProcessingRanges.LimiterCeilingDb);
        R("limiter.releaseMs", b.Limiter?.ReleaseMs, MicProcessingRanges.LimiterReleaseMs);
        if (b is { Enabled: null, InputGain: null, HighPass: null, NoiseSuppression: null, Gate: null, Compressor: null, Limiter: null })
            v.Add("enabled", "Send enabled or at least one stage.");
        v.ThrowIfAny();
    }

    private static void Apply(MicProcessingSettings p, MicProcessingUpdate b)
    {
        if (b.Enabled is { } on) p.Enabled = on;
        if (b.InputGain is { } g)
        {
            if (g.Enabled is { } e) p.InputGain.Enabled = e;
            if (g.GainDb is { } x) p.InputGain.GainDb = x;
        }
        if (b.HighPass is { } h)
        {
            if (h.Enabled is { } e) p.HighPass.Enabled = e;
            if (h.FrequencyHz is { } x) p.HighPass.FrequencyHz = x;
        }
        if (b.NoiseSuppression is { } n)
        {
            if (n.Enabled is { } e) p.NoiseSuppression.Enabled = e;
            if (n.Strength is { } x) p.NoiseSuppression.Strength = x;
        }
        if (b.Gate is { } gt)
        {
            if (gt.Enabled is { } e) p.Gate.Enabled = e;
            if (gt.ThresholdDb is { } a) p.Gate.ThresholdDb = a;
            if (gt.HysteresisDb is { } hy) p.Gate.HysteresisDb = hy;
            if (gt.AttackMs is { } at) p.Gate.AttackMs = at;
            if (gt.HoldMs is { } ho) p.Gate.HoldMs = ho;
            if (gt.ReleaseMs is { } re) p.Gate.ReleaseMs = re;
            if (gt.RangeDb is { } ra) p.Gate.RangeDb = ra;
        }
        if (b.Compressor is { } c)
        {
            if (c.Enabled is { } e) p.Compressor.Enabled = e;
            if (c.Mode is { } m) p.Compressor.Mode = m == MicCompressorMode.Manual ? CompressorMode.Manual : CompressorMode.Simple;
            if (c.Amount is { } am) p.Compressor.Amount = am;
            if (c.ThresholdDb is { } th) p.Compressor.ThresholdDb = th;
            if (c.Ratio is { } r) p.Compressor.Ratio = r;
            if (c.AttackMs is { } at) p.Compressor.AttackMs = at;
            if (c.ReleaseMs is { } re) p.Compressor.ReleaseMs = re;
            if (c.KneeDb is { } k) p.Compressor.KneeDb = k;
            if (c.MakeupDb is { } mk) p.Compressor.MakeupDb = mk;
        }
        if (b.Limiter is { } l)
        {
            if (l.Enabled is { } e) p.Limiter.Enabled = e;
            if (l.CeilingDb is { } ce) p.Limiter.CeilingDb = ce;
            if (l.ReleaseMs is { } re) p.Limiter.ReleaseMs = re;
        }
    }
}
