using AudioMixer.Engine.Dsp.Mic;

namespace AudioMixer.Engine;

/// <summary>
/// Optional engine capability: runs the mic processing chain on the captured mic, before it feeds the Mic cable (Line 5) and
/// the mic's monitoring/streaming faders. <see cref="MixerService"/> pushes every settings change here. Engines that do not
/// implement it (e.g. --no-audio) simply have no processing; the API still stores and reports the settings.
/// </summary>
public interface IMicProcessingEngine
{
    /// <summary>Apply a new parameter snapshot (any thread; picked up at the next audio buffer).</summary>
    void SetMicProcessing(MicChainConfig config);

    /// <summary>Mic-processing meters since the last call.</summary>
    MicProcessingMeters TakeMicProcessingMeters();

    /// <summary>Why the noise suppressor cannot run at all (e.g. native library missing), else null.</summary>
    string? NoiseSuppressorError { get; }
}
