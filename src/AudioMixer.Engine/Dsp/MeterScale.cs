namespace AudioMixer.Engine.Dsp;

/// <summary>
/// Display scaling for level meters, gains and drift figures, so every UI (and every implementation) shows the same numbers.
/// docs/BEHAVIOUR.md "Numbers on the wire": all reported values are computed in IEEE-754 binary64 and rounded with
/// <see cref="Round"/> (half away from zero), never with .NET's default banker's rounding.
/// </summary>
public static class MeterScale
{
    /// <summary>Bottom of the meter scale. Peaks at or below this read as 0.</summary>
    public const double FloorDb = -60;

    /// <summary>
    /// The one rounding rule for every reported number: round half away from zero to <paramref name="digits"/> decimals, computed as
    /// <c>round_half_away(v * 10^digits) / 10^digits</c> in binary64 (what .NET's Math.Round with AwayFromZero and Rust's
    /// <c>(v * p).round() / p</c> both do).
    /// </summary>
    public static double Round(double v, int digits) => Math.Round(v, digits, MidpointRounding.AwayFromZero);

    /// <summary>Linear peak (0..1+) to a meter position 0..1 on a dB scale from <see cref="FloorDb"/> to 0 dBFS. Rounded to 3 decimals.</summary>
    public static double ToLevel(float peak)
    {
        if (!float.IsFinite(peak) || peak <= 0) return 0;
        var db = 20 * Math.Log10(peak);
        var level = Math.Clamp((db - FloorDb) / -FloorDb, 0, 1);
        return Round(level, 3);
    }

    /// <summary>Linear gain to dB, rounded to 0.1 dB. Null means silence (-infinity).</summary>
    public static double? GainToDb(double gain) => gain <= 0 || !double.IsFinite(gain) ? null : Round(20 * Math.Log10(gain), 1);

    /// <summary>Resampler rate correction (1.0 = none) to whole parts per million.</summary>
    public static int CorrectionToPpm(double correction) => double.IsFinite(correction) ? (int)Round((correction - 1) * 1e6, 0) : 0;
}
