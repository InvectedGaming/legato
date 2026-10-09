using AudioMixer.Engine.Settings;

namespace AudioMixer.Engine.Dsp;

/// <summary>
/// Per-channel effect chain: preamp, 10 parametric bands, bass/treble boost, voice clarity, then a safety limiter.
/// Control threads call <see cref="SetValues"/> with an immutable snapshot (a reference swap). The audio thread notices the new
/// reference, designs the new coefficients into a spare filter bank (no allocation) and crossfades old to new across one buffer,
/// so parameter changes, presets and enable/disable are click-free.
/// </summary>
public sealed class EqProcessor : IAudioEffect
{
    /// <summary>Preamp counts as a gain, not a section: 10 bands + bass + treble + voice clarity.</summary>
    public const int SectionCount = EqLimits.BandCount + 3;
    private const double DenormalFloor = 1e-25;
    private const double ReleaseSeconds = 0.08;

    private EqValues? _values;
    private EqValues? _applied;
    private int _rate = 48000;
    private int _channels = 2;
    private bool _needsDesign = true;
    private Bank _cur = new(2);
    private Bank _next = new(2);
    private bool _limiterOn;
    private double _env = 1;
    private double _release = ReleaseCoefficient(48000);

    public bool Enabled { get; set; } = true;

    /// <summary>The values in use (or about to be). Thread-safe.</summary>
    public EqValues? Values => Volatile.Read(ref _values);

    /// <summary>Publishes new values to the audio thread. The instance must not be mutated afterwards.</summary>
    public void SetValues(EqValues? values) => Volatile.Write(ref _values, values);

    public void Prepare(int sampleRate, int channels)
    {
        if (sampleRate <= 0 || channels <= 0) return;
        if (sampleRate == _rate && channels == _channels && !_needsDesign) return;
        _rate = sampleRate;
        if (channels != _channels)
        {
            _channels = channels;
            _cur = new Bank(channels);
            _next = new Bank(channels);
        }
        _release = ReleaseCoefficient(sampleRate);
        _needsDesign = true;
    }

    public void Reset()
    {
        _cur.ClearState();
        _next.ClearState();
        _env = 1;
    }

    public void Process(Span<float> buf)
    {
        if (!Enabled || buf.Length < _channels) return;
        var v = Volatile.Read(ref _values);
        var ch = _channels;
        var frames = buf.Length / ch;
        if (_needsDesign)
        {
            _cur.Design(v, _rate);
            _cur.ClearState();
            _applied = v;
            _limiterOn = LimiterOn(v);
            _needsDesign = false;
        }
        else if (!ReferenceEquals(v, _applied))
        {
            _next.Design(v, _rate);
            _next.CopyStateFrom(_cur);
            var inv = 1.0 / frames;
            for (int f = 0, i = 0; f < frames; f++)
            {
                var t = (f + 1) * inv;
                for (var c = 0; c < ch; c++, i++)
                {
                    double x = buf[i];
                    var yo = _cur.Tick(c, x);
                    var yn = _next.Tick(c, x);
                    buf[i] = (float)(yo + (yn - yo) * t);
                }
            }
            (_cur, _next) = (_next, _cur);
            _applied = v;
            _limiterOn = LimiterOn(v);
            _cur.Sanitize();
            Limit(buf, frames);
            return;
        }

        if (!_cur.IsIdentity)
        {
            for (int f = 0, i = 0; f < frames; f++)
                for (var c = 0; c < ch; c++, i++)
                    buf[i] = (float)_cur.Tick(c, buf[i]);
            _cur.Sanitize();
        }
        Limit(buf, frames);
    }

    private static bool LimiterOn(EqValues? v) => v is { Enabled: true, Limiter: true };

    /// <summary>Peak limiter with instant attack and exponential release: |out| never exceeds the ceiling.</summary>
    private void Limit(Span<float> buf, int frames)
    {
        if (!_limiterOn && _env >= 1) return;
        var ch = _channels;
        const double ceiling = EqLimits.LimiterCeiling;
        for (int f = 0, i = 0; f < frames; f++, i += ch)
        {
            double target = 1;
            if (_limiterOn)
            {
                double peak = 0;
                for (var c = 0; c < ch; c++)
                {
                    var a = Math.Abs((double)buf[i + c]);
                    if (a > peak) peak = a;
                }
                if (peak > ceiling) target = ceiling / peak;
            }
            if (target < _env) _env = target;
            else
            {
                _env += (target - _env) * _release;
                if (_env > 0.999999) _env = 1;
            }
            if (_env >= 1 && !_limiterOn) continue;
            for (var c = 0; c < ch; c++)
            {
                var y = buf[i + c] * _env;
                if (_limiterOn)
                {
                    if (y > ceiling) y = ceiling;
                    else if (y < -ceiling) y = -ceiling;
                    else if (double.IsNaN(y)) y = 0;
                }
                buf[i + c] = (float)y;
            }
        }
    }

    private static double ReleaseCoefficient(int rate) => 1 - Math.Exp(-1.0 / (ReleaseSeconds * rate));

    /// <summary>
    /// Describes section <paramref name="index"/> (0..SectionCount-1) of <paramref name="v"/>. Returns false if the section is
    /// inactive (band disabled). Shared by the audio path and the response-curve calculation.
    /// </summary>
    public static bool Section(EqValues v, int index, out EqFilterType type, out double frequency, out double gainDb, out double q)
    {
        if (index < EqLimits.BandCount)
        {
            if (index < v.Bands.Count && v.Bands[index] is { Enabled: true } b)
            {
                (type, frequency, gainDb, q) = (b.Type, b.Frequency, b.Gain, b.Q);
                return true;
            }
            (type, frequency, gainDb, q) = (EqFilterType.Peaking, 1000, 0, 1);
            return false;
        }
        (type, frequency, gainDb, q) = (index - EqLimits.BandCount) switch
        {
            0 => (EqFilterType.LowShelf, EqLimits.BassFrequency, v.BassBoost, EqLimits.ShelfQ),
            1 => (EqFilterType.HighShelf, EqLimits.TrebleFrequency, v.TrebleBoost, EqLimits.ShelfQ),
            _ => (EqFilterType.Peaking, EqLimits.VoiceClarityFrequency, v.VoiceClarity, EqLimits.VoiceClarityQ),
        };
        return true;
    }

    /// <summary>
    /// Magnitude response (dB) of the configured chain at each frequency: preamp plus every active section. Ignores the global
    /// enable and the limiter (which only acts on peaks). For UIs and tests; not for the audio thread.
    /// </summary>
    public static void Response(EqValues v, ReadOnlySpan<double> frequencies, Span<double> gainDb, double sampleRate = 48000)
    {
        var sections = new BiquadCoefficients[SectionCount];
        var count = 0;
        for (var s = 0; s < SectionCount; s++)
        {
            if (!Section(v, s, out var t, out var f, out var g, out var q)) continue;
            var c = Biquad.Design(t, sampleRate, f, g, q);
            if (!c.IsIdentity) sections[count++] = c;
        }
        for (var i = 0; i < frequencies.Length; i++)
        {
            var db = v.Preamp;
            for (var s = 0; s < count; s++) db += Biquad.MagnitudeDb(sections[s], frequencies[i], sampleRate);
            gainDb[i] = db;
        }
    }

    /// <summary>One set of filter sections with per-channel TDF-II state.</summary>
    private sealed class Bank
    {
        private readonly int _channels;
        private readonly double[] _b0 = new double[SectionCount];
        private readonly double[] _b1 = new double[SectionCount];
        private readonly double[] _b2 = new double[SectionCount];
        private readonly double[] _a1 = new double[SectionCount];
        private readonly double[] _a2 = new double[SectionCount];
        // State per (active-slot, channel): index slot * channels + channel. Slots map to source sections via _slotOf.
        private readonly int[] _slotOf = new int[SectionCount];
        private readonly double[] _z1;
        private readonly double[] _z2;
        private int _count;
        private double _gain = 1;

        public Bank(int channels)
        {
            _channels = channels;
            _z1 = new double[SectionCount * channels];
            _z2 = new double[SectionCount * channels];
        }

        public bool IsIdentity => _count == 0 && _gain == 1;

        /// <summary>Designs from values (null or disabled = identity). Keeps state arrays; the caller decides about state.</summary>
        public void Design(EqValues? v, int rate)
        {
            _count = 0;
            _gain = 1;
            if (v is null || !v.Enabled) return;
            _gain = v.Preamp == 0 ? 1 : Math.Pow(10, v.Preamp / 20);
            for (var s = 0; s < SectionCount; s++)
            {
                if (!Section(v, s, out var t, out var f, out var g, out var q)) continue;
                var c = Biquad.Design(t, rate, f, g, q);
                if (c.IsIdentity) continue;
                _b0[_count] = c.B0; _b1[_count] = c.B1; _b2[_count] = c.B2; _a1[_count] = c.A1; _a2[_count] = c.A2;
                _slotOf[_count] = s;
                _count++;
            }
        }

        /// <summary>Warm start: take the state of the same source section from the other bank (zero where it had none).</summary>
        public void CopyStateFrom(Bank other)
        {
            Array.Clear(_z1);
            Array.Clear(_z2);
            for (var k = 0; k < _count; k++)
            {
                for (var j = 0; j < other._count; j++)
                {
                    if (other._slotOf[j] != _slotOf[k]) continue;
                    Array.Copy(other._z1, j * _channels, _z1, k * _channels, _channels);
                    Array.Copy(other._z2, j * _channels, _z2, k * _channels, _channels);
                    break;
                }
            }
        }

        public void ClearState()
        {
            Array.Clear(_z1);
            Array.Clear(_z2);
        }

        public double Tick(int ch, double x)
        {
            var y = x * _gain;
            for (int s = 0, k = ch; s < _count; s++, k += _channels)
            {
                var o = _b0[s] * y + _z1[k];
                _z1[k] = _b1[s] * y - _a1[s] * o + _z2[k];
                _z2[k] = _b2[s] * y - _a2[s] * o;
                y = o;
            }
            return y;
        }

        /// <summary>Flush denormals and recover from non-finite state (never expected, but a NaN must not stick).</summary>
        public void Sanitize()
        {
            var n = _count * _channels;
            for (var k = 0; k < n; k++)
            {
                var z1 = _z1[k];
                var z2 = _z2[k];
                if (!double.IsFinite(z1) || !double.IsFinite(z2))
                {
                    ClearState();
                    return;
                }
                if (Math.Abs(z1) < DenormalFloor) _z1[k] = 0;
                if (Math.Abs(z2) < DenormalFloor) _z2[k] = 0;
            }
        }
    }
}
