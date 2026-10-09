namespace AudioMixer.Engine.Dsp;

/// <summary>Biquad filter shapes (RBJ Audio EQ Cookbook).</summary>
public enum EqFilterType
{
    Peaking,
    LowShelf,
    HighShelf,
    LowPass,
    HighPass,
    Notch,
}

/// <summary>Normalized biquad coefficients (a0 = 1): y = b0 x + b1 x1 + b2 x2 - a1 y1 - a2 y2.</summary>
public readonly record struct BiquadCoefficients(double B0, double B1, double B2, double A1, double A2)
{
    public static readonly BiquadCoefficients Identity = new(1, 0, 0, 0, 0);

    public bool IsIdentity => B0 == 1 && B1 == 0 && B2 == 0 && A1 == 0 && A2 == 0;
}

/// <summary>RBJ cookbook biquad design and analysis. Pure functions, no allocation.</summary>
public static class Biquad
{
    /// <summary>Highest design frequency as a fraction of the sample rate (keeps the filters well-conditioned below Nyquist).</summary>
    public const double MaxFrequencyRatio = 0.49;

    /// <summary>
    /// Designs one section. Frequency is clamped to [1 Hz, 0.49 fs], Q to [0.01, 100] and gain to ±48 dB, so any input yields a stable filter.
    /// Gain is used by peaking and shelf types only. Shelves use Q as the RBJ "Q" (slope) parameter.
    /// A peaking or shelf filter with 0 dB gain returns <see cref="BiquadCoefficients.Identity"/> exactly.
    /// </summary>
    public static BiquadCoefficients Design(EqFilterType type, double sampleRate, double frequency, double gainDb, double q)
    {
        if (!(sampleRate > 0)) sampleRate = 48000;
        if (!double.IsFinite(frequency)) frequency = 1000;
        if (!double.IsFinite(gainDb)) gainDb = 0;
        if (!double.IsFinite(q)) q = 0.7071;
        frequency = Math.Clamp(frequency, 1, sampleRate * MaxFrequencyRatio);
        q = Math.Clamp(q, 0.01, 100);
        gainDb = Math.Clamp(gainDb, -48, 48);
        if (gainDb == 0 && type is EqFilterType.Peaking or EqFilterType.LowShelf or EqFilterType.HighShelf)
            return BiquadCoefficients.Identity;

        var w0 = 2 * Math.PI * frequency / sampleRate;
        var cos = Math.Cos(w0);
        var sin = Math.Sin(w0);
        var alpha = sin / (2 * q);
        var a = Math.Pow(10, gainDb / 40);
        double b0, b1, b2, a0, a1, a2;
        switch (type)
        {
            case EqFilterType.Peaking:
                b0 = 1 + alpha * a; b1 = -2 * cos; b2 = 1 - alpha * a;
                a0 = 1 + alpha / a; a1 = -2 * cos; a2 = 1 - alpha / a;
                break;
            case EqFilterType.LowShelf:
            {
                var s = 2 * Math.Sqrt(a) * alpha;
                b0 = a * ((a + 1) - (a - 1) * cos + s);
                b1 = 2 * a * ((a - 1) - (a + 1) * cos);
                b2 = a * ((a + 1) - (a - 1) * cos - s);
                a0 = (a + 1) + (a - 1) * cos + s;
                a1 = -2 * ((a - 1) + (a + 1) * cos);
                a2 = (a + 1) + (a - 1) * cos - s;
                break;
            }
            case EqFilterType.HighShelf:
            {
                var s = 2 * Math.Sqrt(a) * alpha;
                b0 = a * ((a + 1) + (a - 1) * cos + s);
                b1 = -2 * a * ((a - 1) + (a + 1) * cos);
                b2 = a * ((a + 1) + (a - 1) * cos - s);
                a0 = (a + 1) - (a - 1) * cos + s;
                a1 = 2 * ((a - 1) - (a + 1) * cos);
                a2 = (a + 1) - (a - 1) * cos - s;
                break;
            }
            case EqFilterType.LowPass:
                b0 = (1 - cos) / 2; b1 = 1 - cos; b2 = (1 - cos) / 2;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            case EqFilterType.HighPass:
                b0 = (1 + cos) / 2; b1 = -(1 + cos); b2 = (1 + cos) / 2;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            case EqFilterType.Notch:
                b0 = 1; b1 = -2 * cos; b2 = 1;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            default:
                return BiquadCoefficients.Identity;
        }
        return new BiquadCoefficients(b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0);
    }

    /// <summary>|H(e^jw)| in dB at <paramref name="frequency"/>. Returns -200 dB for an exact zero (notch centre).</summary>
    public static double MagnitudeDb(in BiquadCoefficients c, double frequency, double sampleRate)
    {
        var w = 2 * Math.PI * frequency / sampleRate;
        double c1 = Math.Cos(w), s1 = Math.Sin(w), c2 = Math.Cos(2 * w), s2 = Math.Sin(2 * w);
        // H = (b0 + b1 e^-jw + b2 e^-2jw) / (1 + a1 e^-jw + a2 e^-2jw)
        var nr = c.B0 + c.B1 * c1 + c.B2 * c2;
        var ni = -(c.B1 * s1 + c.B2 * s2);
        var dr = 1 + c.A1 * c1 + c.A2 * c2;
        var di = -(c.A1 * s1 + c.A2 * s2);
        var num = nr * nr + ni * ni;
        var den = dr * dr + di * di;
        if (num <= 1e-20 || den <= 0) return -200;
        return 10 * Math.Log10(num / den);
    }

    /// <summary>True if both poles lie strictly inside the unit circle (Jury criterion for a 2nd-order denominator).</summary>
    public static bool IsStable(in BiquadCoefficients c) =>
        Math.Abs(c.A2) < 1 && Math.Abs(c.A1) < 1 + c.A2;
}
