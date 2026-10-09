using AudioMixer.Engine.Dsp;

namespace AudioMixer.Engine;

/// <summary>
/// The audio I/O engine as seen by <see cref="MixerService"/>. <see cref="AudioEngine"/> is the real WASAPI implementation;
/// tests and API contract checks plug in a fake so no real device is ever opened.
/// </summary>
public interface IAudioEngine : IDisposable
{
    /// <summary>Gain snapshot used by the audio threads. Swapped atomically.</summary>
    GainTable Gains { get; set; }

    void Start();

    /// <summary>Ask the engine to re-read its targets now.</summary>
    void Poke(bool devicesChanged = false);

    /// <summary>Peak levels (linear, 0..1) since the last call. Sources are pre-fader (Game..Mic); outputs are post-fader.</summary>
    (float[] sources, float monitor, float stream, float micOut) TakeMeters();

    IReadOnlyList<SlotStatus> GetStatus();

    /// <summary>EQ values for an app channel (Game..Aux), applied before the monitoring/streaming split. The instance is never mutated afterwards.</summary>
    void SetChannelEq(Model.ChannelId channel, Settings.EqValues values) { }
}
