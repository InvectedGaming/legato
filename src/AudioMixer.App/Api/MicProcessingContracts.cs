using System.ComponentModel.DataAnnotations;

namespace AudioMixer.App.Api;

// v1 wire contract for mic processing (capability "micProcessing"). Same rules as Contracts.cs.

/// <summary>Mic processing stages, in processing order.</summary>
public enum MicStageId
{
    InputGain,
    HighPass,
    NoiseSuppression,
    Gate,
    /// <summary>The mic EQ. Its settings are the mic entry of the EQ API (GET/PATCH /api/v1/channels/mic/eq; eq.enabled is the stage switch).</summary>
    Eq,
    Compressor,
    Limiter,
}

/// <summary>Simple = one "amount" knob sets every compressor parameter; manual = each parameter by hand.</summary>
public enum MicCompressorMode
{
    Simple,
    Manual,
}

/// <summary>
/// The mic processing chain. It runs on the captured mic, in the fixed order given by <c>order</c>, before the mic feeds the
/// Mic cable (main fader) and the monitoring (sidetone) and streaming mixes.
/// </summary>
/// <param name="Enabled">Global switch. False = the whole chain is bypassed (the mic is untouched); stage settings are kept.</param>
/// <param name="Order">Stage ids in processing order (fixed): inputGain, highPass, noiseSuppression, gate, eq, compressor, limiter.
/// The eq stage is configured through /api/v1/channels/mic/eq (state.eq, channel mic), not here.</param>
/// <param name="LatencyMs">Total delay the chain adds right now, in ms (only noise suppression adds any; the EQ adds none).</param>
/// <param name="InputGain">Input gain (trim).</param>
/// <param name="HighPass">High-pass (rumble) filter.</param>
/// <param name="NoiseSuppression">AI noise suppression (RNNoise).</param>
/// <param name="Gate">Noise gate.</param>
/// <param name="Compressor">Compressor.</param>
/// <param name="Limiter">Output limiter.</param>
public sealed record MicProcessing(bool Enabled, IReadOnlyList<MicStageId> Order, double LatencyMs, MicInputGain InputGain, MicHighPass HighPass,
    MicNoiseSuppression NoiseSuppression, MicGate Gate, MicCompressor Compressor, MicLimiter Limiter);

/// <summary>Input gain stage.</summary>
/// <param name="Enabled">Stage switch.</param>
/// <param name="GainDb">Gain in dB (limits.micProcessing.inputGainDb).</param>
public sealed record MicInputGain(bool Enabled, double GainDb);

/// <summary>High-pass filter stage (12 dB/octave Butterworth).</summary>
/// <param name="Enabled">Stage switch.</param>
/// <param name="FrequencyHz">Cutoff frequency in Hz (limits.micProcessing.highPassHz). About 80 Hz removes rumble and handling noise.</param>
public sealed record MicHighPass(bool Enabled, double FrequencyHz);

/// <summary>AI noise suppression stage.</summary>
/// <param name="Enabled">Stage switch.</param>
/// <param name="Strength">0..100 %: blend of denoised (100) and original (0) audio.</param>
/// <param name="Engine">Denoiser engine id. Always "rnnoise" in this version.</param>
/// <param name="Available">True if the denoiser library loaded.</param>
/// <param name="Active">True if it is denoising now (chain and stage on, library available, mic running at a supported rate).</param>
/// <param name="Status">Why it is not active, for display; null when active.</param>
/// <param name="LatencyMs">Delay the stage adds while active, in ms: 20 ms at 48 kHz (10 ms framing + 10 ms model delay), plus the
/// resampler delay at other rates (about 1.7 ms at 44.1 kHz, 1.5 ms at 96 kHz).</param>
/// <param name="Resampled">True if the mic runs at another rate than 48 kHz, so the stage resamples to 48 kHz for the denoiser and
/// back (supported mic rates: 8000..192000 Hz).</param>
public sealed record MicNoiseSuppression(bool Enabled, double Strength, string Engine, bool Available, bool Active, string? Status, double LatencyMs,
    bool Resampled);

/// <summary>Noise gate stage. Opens above thresholdDb; closes below thresholdDb - hysteresisDb once holdMs has passed.</summary>
/// <param name="Enabled">Stage switch.</param>
/// <param name="ThresholdDb">Open threshold in dBFS (peak).</param>
/// <param name="HysteresisDb">How far below the threshold the level must fall before the gate closes, in dB. Prevents chatter.</param>
/// <param name="AttackMs">Opening time in ms.</param>
/// <param name="HoldMs">Time the gate stays open after the level falls below the close threshold, in ms.</param>
/// <param name="ReleaseMs">Closing (fade-down) time in ms.</param>
/// <param name="RangeDb">Attenuation when closed, in dB (≤ 0). The minimum (-90) mutes completely.</param>
public sealed record MicGate(bool Enabled, double ThresholdDb, double HysteresisDb, double AttackMs, double HoldMs, double ReleaseMs, double RangeDb);

/// <summary>Compressor parameters.</summary>
/// <param name="ThresholdDb">Threshold in dBFS.</param>
/// <param name="Ratio">Ratio (n:1).</param>
/// <param name="AttackMs">Attack in ms.</param>
/// <param name="ReleaseMs">Release in ms.</param>
/// <param name="KneeDb">Soft-knee width in dB (0 = hard knee).</param>
/// <param name="MakeupDb">Makeup gain in dB.</param>
public sealed record MicCompressorParams(double ThresholdDb, double Ratio, double AttackMs, double ReleaseMs, double KneeDb, double MakeupDb);

/// <summary>Compressor stage.</summary>
/// <param name="Enabled">Stage switch.</param>
/// <param name="Mode">simple: amount sets everything; manual: the parameters below are used.</param>
/// <param name="Amount">Simple mode, 0..100 (light to heavy).</param>
/// <param name="ThresholdDb">Manual threshold in dBFS.</param>
/// <param name="Ratio">Manual ratio (n:1).</param>
/// <param name="AttackMs">Manual attack in ms.</param>
/// <param name="ReleaseMs">Manual release in ms.</param>
/// <param name="KneeDb">Manual soft-knee width in dB.</param>
/// <param name="MakeupDb">Manual makeup gain in dB.</param>
/// <param name="Effective">The parameters in use now (manual values, or the ones derived from amount). Display only.</param>
public sealed record MicCompressor(bool Enabled, MicCompressorMode Mode, double Amount, double ThresholdDb, double Ratio, double AttackMs,
    double ReleaseMs, double KneeDb, double MakeupDb, MicCompressorParams Effective);

/// <summary>Output limiter stage (no look-ahead, so no latency). The output never exceeds the ceiling.</summary>
/// <param name="Enabled">Stage switch.</param>
/// <param name="CeilingDb">Maximum output peak in dBFS.</param>
/// <param name="ReleaseMs">Release in ms.</param>
public sealed record MicLimiter(bool Enabled, double CeilingDb, double ReleaseMs);

/// <summary>Live mic processing meters (part of the meters event).</summary>
/// <param name="Active">True if the chain processed audio in this period (processing on and the mic running).</param>
/// <param name="Input">Level after the input gain, 0..1 (meter scale).</param>
/// <param name="Output">Level at the end of the chain, before the mic main fader, 0..1 (meter scale).</param>
/// <param name="GateOpen">True if the gate is open (also true when the gate or the chain is off).</param>
/// <param name="GateReductionDb">Largest gate attenuation in the period, in dB (0 = none).</param>
/// <param name="CompressorReductionDb">Largest compressor gain reduction in the period, in dB (0 = none).</param>
/// <param name="LimiterReductionDb">Largest limiter gain reduction in the period, in dB (0 = none).</param>
/// <param name="VoiceProbability">Denoiser voice-activity probability 0..1, or null when the denoiser did not run.</param>
public sealed record MicMeters(bool Active, double Input, double Output, bool GateOpen, double GateReductionDb, double CompressorReductionDb,
    double LimiterReductionDb, double? VoiceProbability);

/// <summary>An inclusive numeric range.</summary>
/// <param name="Min">Lowest allowed value.</param>
/// <param name="Max">Highest allowed value.</param>
public sealed record MicParamRange(double Min, double Max);

/// <summary>Ranges of the mic processing parameters (requests outside them get 400 validation_failed).</summary>
public sealed record MicProcessingLimits(
    MicParamRange InputGainDb, MicParamRange HighPassHz, MicParamRange NoiseSuppressionStrength,
    MicParamRange GateThresholdDb, MicParamRange GateHysteresisDb, MicParamRange GateAttackMs, MicParamRange GateHoldMs, MicParamRange GateReleaseMs,
    MicParamRange GateRangeDb,
    MicParamRange CompressorAmount, MicParamRange CompressorThresholdDb, MicParamRange CompressorRatio, MicParamRange CompressorAttackMs,
    MicParamRange CompressorReleaseMs, MicParamRange CompressorKneeDb, MicParamRange CompressorMakeupDb,
    MicParamRange LimiterCeilingDb, MicParamRange LimiterReleaseMs);

// ---------- requests ----------

/// <summary>Partial input gain update.</summary>
public sealed record MicInputGainUpdate(bool? Enabled, [property: Range(-20, 20)] double? GainDb) : IApiRequest;

/// <summary>Partial high-pass update.</summary>
public sealed record MicHighPassUpdate(bool? Enabled, [property: Range(20, 300)] double? FrequencyHz) : IApiRequest;

/// <summary>Partial noise suppression update.</summary>
public sealed record MicNoiseSuppressionUpdate(bool? Enabled, [property: Range(0, 100)] double? Strength) : IApiRequest;

/// <summary>Partial gate update.</summary>
public sealed record MicGateUpdate(bool? Enabled, [property: Range(-90, 0)] double? ThresholdDb, [property: Range(0, 20)] double? HysteresisDb,
    [property: Range(0.1, 100)] double? AttackMs, [property: Range(0, 2000)] double? HoldMs, [property: Range(1, 2000)] double? ReleaseMs,
    [property: Range(-90, 0)] double? RangeDb) : IApiRequest;

/// <summary>Partial compressor update. Manual parameters may be sent in simple mode too; they are stored for when you switch to manual.</summary>
public sealed record MicCompressorUpdate(bool? Enabled, MicCompressorMode? Mode, [property: Range(0, 100)] double? Amount,
    [property: Range(-60, 0)] double? ThresholdDb, [property: Range(1, 20)] double? Ratio, [property: Range(0.1, 200)] double? AttackMs,
    [property: Range(10, 2000)] double? ReleaseMs, [property: Range(0, 24)] double? KneeDb, [property: Range(0, 24)] double? MakeupDb) : IApiRequest;

/// <summary>Partial limiter update.</summary>
public sealed record MicLimiterUpdate(bool? Enabled, [property: Range(-20, 0)] double? CeilingDb, [property: Range(1, 1000)] double? ReleaseMs) : IApiRequest;

/// <summary>Partial mic processing update (PATCH). Omitted or null properties are unchanged; all changes apply atomically and without clicks.</summary>
/// <param name="Enabled">Global processing switch (false = bypass the whole chain).</param>
/// <param name="InputGain">Input gain changes.</param>
/// <param name="HighPass">High-pass changes.</param>
/// <param name="NoiseSuppression">Noise suppression changes.</param>
/// <param name="Gate">Gate changes.</param>
/// <param name="Compressor">Compressor changes.</param>
/// <param name="Limiter">Limiter changes.</param>
public sealed record MicProcessingUpdate(bool? Enabled, MicInputGainUpdate? InputGain, MicHighPassUpdate? HighPass,
    MicNoiseSuppressionUpdate? NoiseSuppression, MicGateUpdate? Gate, MicCompressorUpdate? Compressor, MicLimiterUpdate? Limiter) : IApiRequest;
