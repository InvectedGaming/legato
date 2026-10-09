namespace AudioMixer.Engine.Settings;

/// <summary>Compressor control mode: one "amount" knob, or every parameter by hand.</summary>
public enum CompressorMode
{
    Simple,
    Manual,
}

/// <summary>A closed parameter range. The API validates against it; settings files are clamped to it.</summary>
public readonly record struct ParamRange(double Min, double Max)
{
    public double Clamp(double v, double fallback) => double.IsFinite(v) ? Math.Clamp(v, Min, Max) : fallback;

    public bool Contains(double v) => double.IsFinite(v) && v >= Min && v <= Max;
}

/// <summary>Every mic-processing parameter range, in one place (settings normalization, API validation, /version limits).</summary>
public static class MicProcessingRanges
{
    public static readonly ParamRange InputGainDb = new(-20, 20);
    public static readonly ParamRange HighPassHz = new(20, 300);
    public static readonly ParamRange Strength = new(0, 100);
    public static readonly ParamRange GateThresholdDb = new(-90, 0);
    public static readonly ParamRange GateHysteresisDb = new(0, 20);
    public static readonly ParamRange GateAttackMs = new(0.1, 100);
    public static readonly ParamRange GateHoldMs = new(0, 2000);
    public static readonly ParamRange GateReleaseMs = new(1, 2000);
    public static readonly ParamRange GateRangeDb = new(-90, 0);
    public static readonly ParamRange CompAmount = new(0, 100);
    public static readonly ParamRange CompThresholdDb = new(-60, 0);
    public static readonly ParamRange CompRatio = new(1, 20);
    public static readonly ParamRange CompAttackMs = new(0.1, 200);
    public static readonly ParamRange CompReleaseMs = new(10, 2000);
    public static readonly ParamRange CompKneeDb = new(0, 24);
    public static readonly ParamRange CompMakeupDb = new(0, 24);
    public static readonly ParamRange LimiterCeilingDb = new(-20, 0);
    public static readonly ParamRange LimiterReleaseMs = new(1, 1000);
}

/// <summary>
/// Mic processing chain, in this fixed order: input gain → high-pass → noise suppression → noise gate → compressor → limiter.
/// The result feeds the Mic cable (Line 5) and the mic's monitoring (sidetone) and streaming faders.
/// <see cref="Enabled"/> is the global on/off (bypass); each stage also has its own switch.
/// Old settings files have no "processing" section: they get these defaults, with processing OFF, so the mic sounds
/// exactly as before until the user turns it on.
/// </summary>
public sealed class MicProcessingSettings
{
    public bool Enabled { get; set; }
    public InputGainSettings InputGain { get; set; } = new();
    public HighPassSettings HighPass { get; set; } = new();
    public NoiseSuppressionSettings NoiseSuppression { get; set; } = new();
    public GateSettings Gate { get; set; } = new();
    public CompressorSettings Compressor { get; set; } = new();
    public LimiterSettings Limiter { get; set; } = new();

    public void Normalize()
    {
        InputGain ??= new();
        HighPass ??= new();
        NoiseSuppression ??= new();
        Gate ??= new();
        Compressor ??= new();
        Limiter ??= new();
        InputGain.GainDb = MicProcessingRanges.InputGainDb.Clamp(InputGain.GainDb, 0);
        HighPass.FrequencyHz = MicProcessingRanges.HighPassHz.Clamp(HighPass.FrequencyHz, 80);
        NoiseSuppression.Strength = MicProcessingRanges.Strength.Clamp(NoiseSuppression.Strength, 100);
        Gate.ThresholdDb = MicProcessingRanges.GateThresholdDb.Clamp(Gate.ThresholdDb, -50);
        Gate.HysteresisDb = MicProcessingRanges.GateHysteresisDb.Clamp(Gate.HysteresisDb, 6);
        Gate.AttackMs = MicProcessingRanges.GateAttackMs.Clamp(Gate.AttackMs, 1);
        Gate.HoldMs = MicProcessingRanges.GateHoldMs.Clamp(Gate.HoldMs, 100);
        Gate.ReleaseMs = MicProcessingRanges.GateReleaseMs.Clamp(Gate.ReleaseMs, 150);
        Gate.RangeDb = MicProcessingRanges.GateRangeDb.Clamp(Gate.RangeDb, -60);
        if (!Enum.IsDefined(Compressor.Mode)) Compressor.Mode = CompressorMode.Simple;
        Compressor.Amount = MicProcessingRanges.CompAmount.Clamp(Compressor.Amount, 50);
        Compressor.ThresholdDb = MicProcessingRanges.CompThresholdDb.Clamp(Compressor.ThresholdDb, -18);
        Compressor.Ratio = MicProcessingRanges.CompRatio.Clamp(Compressor.Ratio, 3);
        Compressor.AttackMs = MicProcessingRanges.CompAttackMs.Clamp(Compressor.AttackMs, 5);
        Compressor.ReleaseMs = MicProcessingRanges.CompReleaseMs.Clamp(Compressor.ReleaseMs, 120);
        Compressor.KneeDb = MicProcessingRanges.CompKneeDb.Clamp(Compressor.KneeDb, 6);
        Compressor.MakeupDb = MicProcessingRanges.CompMakeupDb.Clamp(Compressor.MakeupDb, 0);
        Limiter.CeilingDb = MicProcessingRanges.LimiterCeilingDb.Clamp(Limiter.CeilingDb, -1);
        Limiter.ReleaseMs = MicProcessingRanges.LimiterReleaseMs.Clamp(Limiter.ReleaseMs, 50);
    }
}

public sealed class InputGainSettings
{
    public bool Enabled { get; set; } = true;
    public double GainDb { get; set; }
}

public sealed class HighPassSettings
{
    public bool Enabled { get; set; } = true;
    public double FrequencyHz { get; set; } = 80;
}

public sealed class NoiseSuppressionSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>0..100 % denoised signal (rest is the time-aligned dry signal).</summary>
    public double Strength { get; set; } = 100;
}

public sealed class GateSettings
{
    public bool Enabled { get; set; } = true;
    public double ThresholdDb { get; set; } = -50;
    public double HysteresisDb { get; set; } = 6;
    public double AttackMs { get; set; } = 1;
    public double HoldMs { get; set; } = 100;
    public double ReleaseMs { get; set; } = 150;
    public double RangeDb { get; set; } = -60;
}

public sealed class CompressorSettings
{
    public bool Enabled { get; set; } = true;
    public CompressorMode Mode { get; set; } = CompressorMode.Simple;
    /// <summary>Simple mode: 0..100.</summary>
    public double Amount { get; set; } = 50;
    // Manual mode:
    public double ThresholdDb { get; set; } = -18;
    public double Ratio { get; set; } = 3;
    public double AttackMs { get; set; } = 5;
    public double ReleaseMs { get; set; } = 120;
    public double KneeDb { get; set; } = 6;
    public double MakeupDb { get; set; }
}

public sealed class LimiterSettings
{
    public bool Enabled { get; set; } = true;
    public double CeilingDb { get; set; } = -1;
    public double ReleaseMs { get; set; } = 50;
}
