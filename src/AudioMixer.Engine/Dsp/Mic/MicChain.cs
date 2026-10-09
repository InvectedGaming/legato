using AudioMixer.Engine.Settings;

namespace AudioMixer.Engine.Dsp.Mic;

/// <summary>Immutable snapshot of the chain parameters, handed from the control thread to the audio thread.</summary>
/// <param name="Eq">Mic EQ values (the EQ stage; its Enabled is the stage switch). Never mutated after it is handed over. Its
/// limiter flag is ignored: the chain ends in its own limiter. Null = EQ stage off.</param>
public sealed record MicChainConfig(
    bool Enabled,
    bool InputGainEnabled, float InputGainDb,
    bool HighPassEnabled, float HighPassHz,
    bool NoiseSuppressionEnabled, float NoiseSuppressionStrength,
    bool GateEnabled, float GateThresholdDb, float GateHysteresisDb, float GateAttackMs, float GateHoldMs, float GateReleaseMs, float GateRangeDb,
    bool CompressorEnabled, CompressorParams Compressor,
    bool LimiterEnabled, float LimiterCeilingDb, float LimiterReleaseMs,
    EqValues? Eq = null)
{
    /// <param name="s">Processing settings.</param>
    /// <param name="eq">Mic EQ snapshot (not copied: the caller hands over an instance it never mutates again), or null for no EQ.</param>
    public static MicChainConfig From(MicProcessingSettings s, EqValues? eq = null)
    {
        var c = s.Compressor;
        var comp = c.Mode == CompressorMode.Simple
            ? CompressorParams.FromAmount((float)c.Amount)
            : new CompressorParams((float)c.ThresholdDb, (float)c.Ratio, (float)c.AttackMs, (float)c.ReleaseMs, (float)c.KneeDb, (float)c.MakeupDb);
        return new MicChainConfig(s.Enabled,
            s.InputGain.Enabled, (float)s.InputGain.GainDb,
            s.HighPass.Enabled, (float)s.HighPass.FrequencyHz,
            s.NoiseSuppression.Enabled, (float)s.NoiseSuppression.Strength,
            s.Gate.Enabled, (float)s.Gate.ThresholdDb, (float)s.Gate.HysteresisDb, (float)s.Gate.AttackMs, (float)s.Gate.HoldMs,
            (float)s.Gate.ReleaseMs, (float)s.Gate.RangeDb,
            c.Enabled, comp,
            s.Limiter.Enabled, (float)s.Limiter.CeilingDb, (float)s.Limiter.ReleaseMs,
            eq);
    }

    public bool EqEnabled => Eq is { Enabled: true };

    public static readonly MicChainConfig Off = From(new MicProcessingSettings());
}

/// <summary>Mic-processing meters since the last take. Levels are linear peaks; reductions are positive dB.</summary>
/// <param name="Active">The chain processed audio (processing on and the mic stream running).</param>
/// <param name="Input">Peak after the input gain.</param>
/// <param name="Output">Peak at the end of the chain (what goes to Line 5 before the mic fader).</param>
/// <param name="GateOpen">Gate state at the end of the period (true when the gate is off or processing is bypassed).</param>
/// <param name="GateReductionDb">Largest gate attenuation in the period.</param>
/// <param name="CompressorReductionDb">Largest compressor gain reduction in the period.</param>
/// <param name="LimiterReductionDb">Largest limiter gain reduction in the period.</param>
/// <param name="VoiceProbability">RNNoise voice-activity probability (max in the period), or null when the denoiser did not run.</param>
public sealed record MicProcessingMeters(bool Active, float Input, float Output, bool GateOpen, float GateReductionDb,
    float CompressorReductionDb, float LimiterReductionDb, float? VoiceProbability)
{
    public static readonly MicProcessingMeters Idle = new(false, 0, 0, true, 0, 0, 0, null);
}

/// <summary>
/// The mic processing chain: input gain → high-pass → noise suppression (RNNoise) → noise gate → EQ → compressor → limiter.
/// <para>The EQ is the channel EQ (<see cref="EqProcessor"/>: preamp, 10 bands, bass/treble, voice clarity) without its safety
/// limiter, because the chain's own limiter comes last. It sits after the denoiser and the gate, so boosts do not raise the noise
/// floor those stages work on, and before the compressor, so the compressor reacts to the tone the listener hears.</para>
/// <para>Threading: <see cref="Configure"/> and <see cref="TakeMeters"/> may be called from any thread; <see cref="Process"/>
/// runs on the mic capture thread only. A new config is a reference swap picked up at the next buffer.</para>
/// <para>Glitch-free changes: parameter changes ramp or move envelopes/targets only; switching a stage (or the whole chain)
/// on or off crossfades processed and unprocessed audio over <see cref="FadeMs"/>. Process never allocates once the
/// scratch buffers have grown to the device buffer size (preallocated for 8192 stereo frames), and replaces any
/// non-finite output with silence (and resets the stages) so a NaN can never reach the cable.</para>
/// </summary>
public sealed class MicChain : IDisposable
{
    public const float FadeMs = 10;
    private const int Channels = 2;

    private readonly InputGain _inputGain = new();
    private readonly HighPassFilter _highPass = new();
    private readonly NoiseSuppressor _denoise;
    private readonly NoiseGate _gate = new();
    private readonly EqProcessor _eq = new();
    private readonly Compressor _comp = new();
    private readonly Limiter _limiter = new();
    private readonly Slot[] _slots;
    private readonly Slot _gainSlot, _hpfSlot, _nsSlot, _gateSlot, _eqSlot, _compSlot, _limSlot;

    private volatile MicChainConfig _pending = MicChainConfig.Off;
    private MicChainConfig? _applied;
    private EqValues? _eqSource;
    private float[] _bypass = new float[8192 * Channels];
    private float[] _scratch = new float[8192 * Channels];
    private float _globalMix; // 0 = bypassed, 1 = processed
    private int _rate;

    private readonly PeakMeter _inMeter = new();
    private readonly PeakMeter _outMeter = new();
    private readonly MaxHold _gateGr = new();
    private readonly MaxHold _compGr = new();
    private readonly MaxHold _limGr = new();
    private readonly MaxHold _vad = new();
    private volatile bool _gateOpen = true;
    private int _activeFlag;
    private int _vadSeen;

    public MicChain()
    {
        _denoise = new NoiseSuppressor();
        _gainSlot = new Slot(_inputGain);
        _hpfSlot = new Slot(_highPass);
        _nsSlot = new Slot(_denoise);
        _gateSlot = new Slot(_gate);
        _eqSlot = new Slot(_eq);
        _compSlot = new Slot(_comp);
        _limSlot = new Slot(_limiter);
        _slots = new[] { _gainSlot, _hpfSlot, _nsSlot, _gateSlot, _eqSlot, _compSlot, _limSlot };
    }

    /// <summary>Stage ids in processing order (the wire names).</summary>
    public static readonly IReadOnlyList<string> Order = new[] { "inputGain", "highPass", "noiseSuppression", "gate", "eq", "compressor", "limiter" };

    /// <summary>Why the denoiser cannot run at all (native library missing), else null.</summary>
    public string? NoiseSuppressorError => _denoise.Error;

    /// <summary>Sample rate of the last processed buffer (0 = none yet).</summary>
    public int SampleRate => Volatile.Read(ref _rate);

    public MicChainConfig Config => _pending;

    public void Configure(MicChainConfig config) => _pending = config ?? MicChainConfig.Off;

    /// <summary>Processes one interleaved stereo buffer in place.</summary>
    public void Process(Span<float> buf, int sampleRate)
    {
        if (buf.Length == 0) return;
        var cfg = _pending;
        if (!ReferenceEquals(cfg, _applied)) Apply(cfg);
        if (sampleRate != _rate) Prepare(sampleRate); // after Apply, so Reset starts ramps at the configured values

        var globalTarget = cfg.Enabled ? 1f : 0f;
        if (_globalMix == 0 && globalTarget == 0)
        {
            // Fully bypassed: untouched audio, no CPU spent on the stages.
            _inMeter.Push(buf);
            _outMeter.Push(buf);
            _gateOpen = true;
            return;
        }
        if (_globalMix == 0) ResetStages(); // coming back from bypass: start from fresh state

        Interlocked.Exchange(ref _activeFlag, 1);
        var fading = _globalMix != globalTarget;
        if (fading) Copy(buf, ref _bypass);

        var gr = 0f;
        RunSlot(_gainSlot, buf);
        _inMeter.Push(buf);
        RunSlot(_hpfSlot, buf);
        RunSlot(_nsSlot, buf);
        if (_nsSlot.Mix > 0 && _denoise.Active)
        {
            _vad.Push(MathF.Max(_denoise.VoiceProbability, 1e-6f));
            Interlocked.Exchange(ref _vadSeen, 1);
        }
        RunSlot(_gateSlot, buf);
        if (_gateSlot.Mix > 0)
        {
            gr = -MicDsp.LinToDb(_gate.MinGainLastBlock) * _gateSlot.Mix;
            _gateGr.Push(gr);
            _gateOpen = _gate.IsOpen;
        }
        else _gateOpen = true;
        RunSlot(_eqSlot, buf);
        RunSlot(_compSlot, buf);
        if (_compSlot.Mix > 0) _compGr.Push(_comp.MaxReductionDbLastBlock * _compSlot.Mix);
        RunSlot(_limSlot, buf);
        if (_limSlot.Mix > 0) _limGr.Push(_limiter.MaxReductionDbLastBlock * _limSlot.Mix);

        if (fading) _globalMix = Crossfade(_bypass.AsSpan(0, buf.Length), buf, _globalMix, globalTarget);

        // Last line of defence: never let NaN/Inf out (a bad device buffer or a filter blow-up).
        foreach (var s in buf)
        {
            if (float.IsFinite(s)) continue;
            buf.Clear();
            ResetStages();
            break;
        }
        _outMeter.Push(buf);
    }

    public MicProcessingMeters TakeMeters()
    {
        var active = Interlocked.Exchange(ref _activeFlag, 0) == 1;
        var vadSeen = Interlocked.Exchange(ref _vadSeen, 0) == 1;
        var vad = _vad.Take();
        return new MicProcessingMeters(active, _inMeter.Take(), _outMeter.Take(), _gateOpen, _gateGr.Take(), _compGr.Take(), _limGr.Take(),
            vadSeen ? vad : null);
    }

    private void Prepare(int sampleRate)
    {
        Volatile.Write(ref _rate, sampleRate);
        foreach (var s in _slots) s.Effect.Prepare(sampleRate, Channels);
        ResetStages();
    }

    private void ResetStages()
    {
        foreach (var s in _slots) s.Effect.Reset();
    }

    private void Apply(MicChainConfig c)
    {
        _inputGain.GainDb = c.InputGainDb;
        _highPass.FrequencyHz = c.HighPassHz;
        _denoise.Strength = c.NoiseSuppressionStrength;
        _gate.ThresholdDb = c.GateThresholdDb;
        _gate.HysteresisDb = c.GateHysteresisDb;
        _gate.AttackMs = c.GateAttackMs;
        _gate.HoldMs = c.GateHoldMs;
        _gate.ReleaseMs = c.GateReleaseMs;
        _gate.RangeDb = c.GateRangeDb;
        _comp.Params = c.Compressor;
        _limiter.CeilingDb = c.LimiterCeilingDb;
        _limiter.ReleaseMs = c.LimiterReleaseMs;
        // A new values reference makes the EQ crossfade to the new curve over one buffer (same reference = no change).
        if (!ReferenceEquals(_eqSource, c.Eq))
        {
            _eqSource = c.Eq;
            _eq.SetValues(c.Eq is { Limiter: true } ? WithoutLimiter(c.Eq) : c.Eq);
        }
        _gainSlot.Want = c.InputGainEnabled;
        _hpfSlot.Want = c.HighPassEnabled;
        _nsSlot.Want = c.NoiseSuppressionEnabled;
        _gateSlot.Want = c.GateEnabled;
        _eqSlot.Want = c.EqEnabled;
        _compSlot.Want = c.CompressorEnabled;
        _limSlot.Want = c.LimiterEnabled;
        if (_applied is null)
        {
            // First config: start each stage in its wanted state, no fade-in from nothing.
            foreach (var s in _slots) s.Mix = s.Want ? 1 : 0;
            _globalMix = c.Enabled ? 1 : 0;
        }
        _applied = c;
    }

    /// <summary>Defensive copy for a config built with the EQ limiter on (MixerService never does that). Allocates, but only on a
    /// misconfigured config change, never per buffer.</summary>
    private static EqValues WithoutLimiter(EqValues v)
    {
        var c = v.Clone();
        c.Limiter = false;
        return c;
    }

    private void RunSlot(Slot slot, Span<float> buf)
    {
        var target = slot.Want ? 1f : 0f;
        if (slot.Mix == target)
        {
            if (target == 1) slot.Effect.Process(buf);
            return;
        }
        if (slot.Mix == 0) slot.Effect.Reset(); // switching on: fresh state
        Copy(buf, ref _scratch);
        var wet = _scratch.AsSpan(0, buf.Length);
        slot.Effect.Process(wet);
        // buf holds the dry signal; blend toward the processed one (or back).
        slot.Mix = CrossfadeInto(buf, wet, slot.Mix, target);
    }

    private static void Copy(Span<float> src, ref float[] dst)
    {
        if (dst.Length < src.Length) dst = new float[src.Length * 2]; // only if the device buffer is larger than preallocated
        src.CopyTo(dst);
    }

    private int FadeFrames => Math.Max(1, (int)(FadeMs * 0.001f * (_rate > 0 ? _rate : 48000)));

    /// <summary>buf = dry→wet blend with the mix moving from <paramref name="mix"/> toward <paramref name="target"/>. Returns the new mix.</summary>
    private float CrossfadeInto(Span<float> dryInOut, Span<float> wet, float mix, float target)
    {
        var step = 1f / FadeFrames * (target > mix ? 1 : -1);
        var frames = dryInOut.Length / Channels;
        for (var f = 0; f < frames; f++)
        {
            mix = target > mix ? MathF.Min(target, mix + step) : MathF.Max(target, mix + step);
            var o = f * Channels;
            for (var c = 0; c < Channels; c++) dryInOut[o + c] += (wet[o + c] - dryInOut[o + c]) * mix;
        }
        return mix;
    }

    /// <summary>buf (processed) = blend of bypass (unprocessed) and processed with the global mix ramping toward target.</summary>
    private float Crossfade(Span<float> bypass, Span<float> processedInOut, float mix, float target)
    {
        var step = 1f / FadeFrames * (target > mix ? 1 : -1);
        var frames = processedInOut.Length / Channels;
        for (var f = 0; f < frames; f++)
        {
            mix = target > mix ? MathF.Min(target, mix + step) : MathF.Max(target, mix + step);
            var o = f * Channels;
            for (var c = 0; c < Channels; c++) processedInOut[o + c] = bypass[o + c] + (processedInOut[o + c] - bypass[o + c]) * mix;
        }
        return mix;
    }

    public void Dispose() => _denoise.Dispose();

    private sealed class Slot
    {
        public Slot(IAudioEffect effect) => Effect = effect;
        public IAudioEffect Effect { get; }
        public bool Want;
        public float Mix;
    }
}
