namespace AudioMixer.Engine.Dsp;

/// <summary>Display scaling for level meters and drift figures, so every UI shows the same numbers.</summary>
public static class MeterScale
{
    /// <summary>Bottom of the meter scale. Peaks at or below this read as 0.</summary>
    public const double FloorDb = -60;

    /// <summary>Linear peak (0..1+) to a meter position 0..1 on a dB scale from <see cref="FloorDb"/> to 0 dBFS. Rounded to 3 decimals.</summary>
    public static double ToLevel(float peak)
    {
        if (!float.IsFinite(peak) || peak <= 0) return 0;
        var db = 20 * Math.Log10(peak);
        var level = Math.Clamp((db - FloorDb) / -FloorDb, 0, 1);
        return Math.Round(level, 3);
    }

    /// <summary>Linear gain to dB, rounded to 0.1 dB. Null means silence (-infinity).</summary>
    public static double? GainToDb(float gain) => gain <= 0 || !float.IsFinite(gain) ? null : Math.Round(20 * Math.Log10(gain), 1);

    /// <summary>Resampler rate correction (1.0 = none) to whole parts per million.</summary>
    public static int CorrectionToPpm(double correction) => double.IsFinite(correction) ? (int)Math.Round((correction - 1) * 1e6) : 0;
}
