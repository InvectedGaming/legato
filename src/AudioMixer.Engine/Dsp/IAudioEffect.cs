namespace AudioMixer.Engine.Dsp;

/// <summary>A real-time audio effect processing interleaved float32 frames in place.</summary>
public interface IAudioEffect
{
    /// <summary>Prepare for a stream format. Called before Process and whenever the format changes.</summary>
    void Prepare(int sampleRate, int channels);

    /// <summary>Process interleaved samples in place. Must not allocate or block.</summary>
    void Process(Span<float> interleaved);

    /// <summary>Clear internal state (filter history, envelopes).</summary>
    void Reset();

    /// <summary>When false, Process must leave the buffer untouched.</summary>
    bool Enabled { get; set; }
}
