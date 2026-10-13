namespace AudioMixer.Engine.Dsp.Mic;

// The non-AI stages of the mic chain. All of them:
//  - process interleaved float32 in place, any channel count up to MaxChannels, any buffer length;
//  - link their detectors across channels (a stereo mic is gated/compressed as one signal, no image shift);
//  - take new parameters through plain property setters that only change targets, so changes are glitch-free
//    (gains ramp, envelopes keep their state); setters are called on the audio thread by MicChain;
//  - never allocate in Process, and flush recursive state below MicDsp.DenormalLimit to 0.

/// <summary>Input gain (trim) with a per-buffer linear ramp.</summary>
public sealed class InputGain : IAudioEffect
{
    private int _channels = 2;
    private float _current = 1f;

    public bool Enabled { get; set; } = true;

    /// <summary>Gain in dB.</summary>
    public float GainDb { get; set; }

    public void Prepare(int sampleRate, int channels) => _channels = Math.Max(1, channels);

    public void Reset() => _current = MicDsp.DbToLin(GainDb);

    public void Process(Span<float> buf)
    {
        if (!Enabled) return;
        var target = MicDsp.DbToLin(GainDb);
        var frames = buf.Length / _channels;
        if (frames == 0) return;
        var g = _current;
        var step = (target - g) / frames;
        for (var f = 0; f < frames; f++)
        {
            g += step;
            var o = f * _channels;
            for (var c = 0; c < _channels; c++) buf[o + c] *= g;
        }
        _current = target;
    }
}

/// <summary>2nd-order Butterworth high-pass (12 dB/octave, RBJ cookbook, transposed direct form II) to remove rumble.</summary>
public sealed class HighPassFilter : IAudioEffect
{
    public const int MaxChannels = 8;

    private readonly double[] _z1 = new double[MaxChannels];
    private readonly double[] _z2 = new double[MaxChannels];
    private int _rate = 48000;
    private int _channels = 2;
    private float _designedHz = -1;
    private int _designedRate = -1;
    private double _b0, _b1, _b2, _a1, _a2;

    public bool Enabled { get; set; } = true;

    /// <summary>Cutoff (-3 dB) frequency in Hz.</summary>
    public float FrequencyHz { get; set; } = 80;

    public void Prepare(int sampleRate, int channels)
    {
        _rate = sampleRate > 0 ? sampleRate : 48000;
        _channels = Math.Clamp(channels, 1, MaxChannels);
        Design();
    }

    public void Reset()
    {
        Array.Clear(_z1);
        Array.Clear(_z2);
    }

    private void Design()
    {
        var fc = Math.Clamp(FrequencyHz, 1f, _rate * 0.45f);
        var w0 = 2 * Math.PI * fc / _rate;
        var cos = Math.Cos(w0);
        var alpha = Math.Sin(w0) / (2 * Math.Sqrt(0.5)); // Q = 1/sqrt(2): Butterworth
        var a0 = 1 + alpha;
        _b0 = (1 + cos) / 2 / a0;
        _b1 = -(1 + cos) / a0;
        _b2 = (1 + cos) / 2 / a0;
        _a1 = -2 * cos / a0;
        _a2 = (1 - alpha) / a0;
        _designedHz = FrequencyHz;
        _designedRate = _rate;
    }

    public void Process(Span<float> buf)
    {
        if (!Enabled) return;
        // A cutoff change only swaps coefficients at a buffer boundary; TDF-II keeps its state, so it does not click.
        if (_designedHz != FrequencyHz || _designedRate != _rate) Design();
        var frames = buf.Length / _channels;
        for (var c = 0; c < _channels; c++)
        {
            double z1 = _z1[c], z2 = _z2[c];
            for (var f = 0; f < frames; f++)
            {
                var i = f * _channels + c;
                double x = buf[i];
                var y = _b0 * x + z1;
                z1 = _b1 * x - _a1 * y + z2;
                z2 = _b2 * x - _a2 * y;
                buf[i] = (float)y;
            }
            _z1[c] = MicDsp.Flush(z1);
            _z2[c] = MicDsp.Flush(z2);
        }
    }
}

/// <summary>
/// Noise gate with hysteresis and hold. Opens when the (linked peak) envelope rises above <see cref="ThresholdDb"/>; closes
/// only when it falls below ThresholdDb - <see cref="HysteresisDb"/> and the hold time has passed, so a level hovering
/// around the threshold does not chatter. When closed the signal is attenuated by <see cref="RangeDb"/> (not muted, unless
/// the range is at its floor). Attack = how fast it opens, release = how fast it fades down once closing.
/// </summary>
public sealed class NoiseGate : IAudioEffect
{
    /// <summary>Envelope decay of the level detector. Short enough to follow speech, long enough to bridge a 50 Hz cycle.</summary>
    public const float DetectorReleaseMs = 20;

    private int _rate = 48000;
    private int _channels = 2;
    private float _env;
    private float _gain = 1f;
    private int _holdLeft;
    private bool _open;

    public bool Enabled { get; set; } = true;
    public float ThresholdDb { get; set; } = -50;
    public float HysteresisDb { get; set; } = 6;
    public float AttackMs { get; set; } = 1;
    public float HoldMs { get; set; } = 100;
    public float ReleaseMs { get; set; } = 150;
    /// <summary>Attenuation when closed, in dB (≤ 0). -90 or lower means fully muted.</summary>
    public float RangeDb { get; set; } = -60;

    /// <summary>Gate state after the last processed sample.</summary>
    public bool IsOpen => _open;

    /// <summary>Current gate gain (1 = open).</summary>
    public float CurrentGain => _gain;

    /// <summary>Lowest gate gain during the last Process call (for gain-reduction meters).</summary>
    public float MinGainLastBlock { get; private set; } = 1f;

    public void Prepare(int sampleRate, int channels)
    {
        _rate = sampleRate > 0 ? sampleRate : 48000;
        _channels = Math.Max(1, channels);
    }

    public void Reset()
    {
        _env = 0;
        _gain = 1f;
        _holdLeft = 0;
        _open = false;
        MinGainLastBlock = 1f;
    }

    public void Process(Span<float> buf)
    {
        if (!Enabled) { MinGainLastBlock = 1f; return; }
        var openLin = MicDsp.DbToLin(ThresholdDb);
        var closeLin = MicDsp.DbToLin(ThresholdDb - Math.Max(0, HysteresisDb));
        var floor = RangeDb <= -90 ? 0f : MicDsp.DbToLin(Math.Min(0, RangeDb));
        var detRel = MicDsp.Coef(DetectorReleaseMs, _rate);
        var att = MicDsp.Coef(AttackMs, _rate);
        var rel = MicDsp.Coef(ReleaseMs, _rate);
        var hold = (int)(Math.Max(0, HoldMs) * 0.001f * _rate);
        var frames = buf.Length / _channels;
        var minGain = 1f;
        float env = _env, g = _gain;
        var open = _open;
        var holdLeft = _holdLeft;
        for (var f = 0; f < frames; f++)
        {
            var o = f * _channels;
            var peak = MicDsp.FramePeak(buf, o, _channels);
            env = peak > env ? peak : peak + (env - peak) * detRel;

            if (env >= openLin)
            {
                open = true;
                holdLeft = hold;
            }
            else if (open && env < closeLin)
            {
                if (holdLeft > 0) holdLeft--;
                else open = false;
            }
            else if (open)
            {
                holdLeft = hold; // between the two thresholds: stay open, keep the hold armed
            }

            var target = open ? 1f : floor;
            g = target + (g - target) * (target > g ? att : rel);
            if (g < minGain) minGain = g;
            for (var c = 0; c < _channels; c++) buf[o + c] *= g;
        }
        _env = MicDsp.Flush(env);
        _gain = MicDsp.Flush(g);
        _open = open;
        _holdLeft = holdLeft;
        MinGainLastBlock = minGain;
    }
}

/// <summary>Compressor parameters in effect (manual values, or the ones derived from the one-knob amount).</summary>
public readonly record struct CompressorParams(float ThresholdDb, float Ratio, float AttackMs, float ReleaseMs, float KneeDb, float MakeupDb)
{
    /// <summary>
    /// The one-knob "simple" mode (spec/compressor-amount.json, docs/BEHAVIOUR.md "Compressor amount"). amount 0..100:
    /// threshold -10 to -35 dBFS, ratio 1.5:1 to 6:1 (both linear in amount), 6 dB knee, 5 ms attack, 150 ms release,
    /// makeup = half the gain reduction a 0 dBFS peak would get at the rounded threshold and ratio (so louder settings stay about as loud).
    /// </summary>
    public static CompressorParams FromAmount(float amount) => FromAmount((double)amount);

    public static CompressorParams FromAmount(double amount)
    {
        var e = SimpleCompressor.Effective(amount);
        return new CompressorParams((float)e.ThresholdDb, (float)e.Ratio, (float)e.AttackMs, (float)e.ReleaseMs, (float)e.KneeDb, (float)e.MakeupDb);
    }

    /// <summary>The static curve: output level in dB for a steady input level in dB (soft knee, before makeup).</summary>
    public float StaticCurve(float inDb)
    {
        var t = ThresholdDb;
        var r = Math.Max(1, Ratio);
        var w = Math.Max(0, KneeDb);
        var d = inDb - t;
        if (2 * d < -w) return inDb;
        if (w > 0 && 2 * MathF.Abs(d) <= w)
        {
            var k = d + w / 2;
            return inDb + (1 / r - 1) * k * k / (2 * w);
        }
        return t + d / r;
    }
}

/// <summary>Compressor parameters in binary64, exactly as reported in micProcessing.compressor.effective.</summary>
public readonly record struct CompressorEffective(double ThresholdDb, double Ratio, double AttackMs, double ReleaseMs, double KneeDb, double MakeupDb);

/// <summary>The simple-mode mapping in binary64. The single source of the numbers is spec/compressor-amount.json; tests check this
/// code against its table.</summary>
public static class SimpleCompressor
{
    public const double ThresholdAt0 = -10, ThresholdAt100 = -35;
    public const double RatioAt0 = 1.5, RatioAt100 = 6;
    public const double AttackMs = 5, ReleaseMs = 150, KneeDb = 6;

    /// <summary>
    /// a = clamp(amount, 0, 100) / 100 (a non-finite amount counts as 50); T = round2(-10 - 25a); R = round2(1.5 + 4.5a);
    /// makeup = round2(-T * (1 - 1/R) * 0.5); round2 = half away from zero to 2 decimals.
    /// </summary>
    public static CompressorEffective Effective(double amount)
    {
        var a = (double.IsFinite(amount) ? Math.Clamp(amount, 0, 100) : 50) / 100;
        var t = MeterScale.Round(ThresholdAt0 + (ThresholdAt100 - ThresholdAt0) * a, 2);
        var r = MeterScale.Round(RatioAt0 + (RatioAt100 - RatioAt0) * a, 2);
        var makeup = MeterScale.Round(-t * (1 - 1 / r) * 0.5, 2);
        return new CompressorEffective(t, r, AttackMs, ReleaseMs, KneeDb, makeup);
    }

    /// <summary>Manual mode: the stored values, each rounded to 2 decimals.</summary>
    public static CompressorEffective Manual(double thresholdDb, double ratio, double attackMs, double releaseMs, double kneeDb, double makeupDb) =>
        new(MeterScale.Round(thresholdDb, 2), MeterScale.Round(ratio, 2), MeterScale.Round(attackMs, 2), MeterScale.Round(releaseMs, 2),
            MeterScale.Round(kneeDb, 2), MeterScale.Round(makeupDb, 2));
}

/// <summary>
/// Feed-forward compressor: linked peak detection, soft-knee gain computer in dB, attack/release smoothing of the gain
/// (decoupled, in the log domain), then makeup gain. For a steady signal the output level follows
/// <see cref="CompressorParams.StaticCurve"/> + makeup.
/// </summary>
public sealed class Compressor : IAudioEffect
{
    private int _rate = 48000;
    private int _channels = 2;
    private float _grDb; // smoothed gain change in dB (≤ 0)
    private float _makeup = 1f;

    public bool Enabled { get; set; } = true;
    public CompressorParams Params { get; set; } = CompressorParams.FromAmount(50);

    /// <summary>Largest gain reduction (positive dB) during the last Process call.</summary>
    public float MaxReductionDbLastBlock { get; private set; }

    public void Prepare(int sampleRate, int channels)
    {
        _rate = sampleRate > 0 ? sampleRate : 48000;
        _channels = Math.Max(1, channels);
    }

    public void Reset()
    {
        _grDb = 0;
        _makeup = MicDsp.DbToLin(Params.MakeupDb);
        MaxReductionDbLastBlock = 0;
    }

    public void Process(Span<float> buf)
    {
        if (!Enabled) { MaxReductionDbLastBlock = 0; return; }
        var p = Params;
        var att = MicDsp.Coef(p.AttackMs, _rate);
        var rel = MicDsp.Coef(p.ReleaseMs, _rate);
        var frames = buf.Length / _channels;
        if (frames == 0) return;
        var makeupTarget = MicDsp.DbToLin(p.MakeupDb);
        var mk = _makeup;
        var mkStep = (makeupTarget - mk) / frames;
        var gr = _grDb;
        var maxRed = 0f;
        for (var f = 0; f < frames; f++)
        {
            var o = f * _channels;
            var inDb = MicDsp.LinToDb(MicDsp.FramePeak(buf, o, _channels));
            var gc = p.StaticCurve(inDb) - inDb; // ≤ 0
            gr = gc < gr ? gc + (gr - gc) * att : gc + (gr - gc) * rel;
            if (-gr > maxRed) maxRed = -gr;
            mk += mkStep;
            var g = MicDsp.DbToLin(gr) * mk;
            for (var c = 0; c < _channels; c++) buf[o + c] *= g;
        }
        _grDb = MicDsp.Flush(gr);
        _makeup = makeupTarget;
        MaxReductionDbLastBlock = maxRed;
    }
}

/// <summary>
/// Output limiter with instant attack (no look-ahead, so no added latency) and a smooth release. The gain drops to
/// exactly what the loudest sample needs, then a final clamp guarantees no sample ever exceeds the ceiling,
/// so the mic never clips into the virtual cable.
/// </summary>
public sealed class Limiter : IAudioEffect
{
    private int _rate = 48000;
    private int _channels = 2;
    private float _gain = 1f;

    public bool Enabled { get; set; } = true;
    public float CeilingDb { get; set; } = -1;
    public float ReleaseMs { get; set; } = 50;

    /// <summary>Largest gain reduction (positive dB) during the last Process call.</summary>
    public float MaxReductionDbLastBlock { get; private set; }

    public void Prepare(int sampleRate, int channels)
    {
        _rate = sampleRate > 0 ? sampleRate : 48000;
        _channels = Math.Max(1, channels);
    }

    public void Reset()
    {
        _gain = 1f;
        MaxReductionDbLastBlock = 0;
    }

    public void Process(Span<float> buf)
    {
        if (!Enabled) { MaxReductionDbLastBlock = 0; return; }
        var ceiling = MicDsp.DbToLin(Math.Min(0, CeilingDb));
        var rel = MicDsp.Coef(ReleaseMs, _rate);
        var frames = buf.Length / _channels;
        var g = _gain;
        var minG = 1f;
        for (var f = 0; f < frames; f++)
        {
            var o = f * _channels;
            var peak = MicDsp.FramePeak(buf, o, _channels);
            var need = peak > ceiling ? ceiling / peak : 1f;
            g = 1f + (g - 1f) * rel; // release toward unity
            if (need < g) g = need;   // instant attack
            if (g < minG) minG = g;
            for (var c = 0; c < _channels; c++)
                buf[o + c] = Math.Clamp(buf[o + c] * g, -ceiling, ceiling);
        }
        _gain = MicDsp.Flush(g - 1f) + 1f;
        MaxReductionDbLastBlock = minG < 1f ? -MicDsp.LinToDb(minG) : 0;
    }
}
