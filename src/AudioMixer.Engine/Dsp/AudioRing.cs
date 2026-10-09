namespace AudioMixer.Engine.Dsp;

/// <summary>
/// Interleaved stereo float FIFO between one producer (capture thread) and one consumer (render thread).
/// On overflow the oldest audio is dropped so latency stays bounded. Small lock: a few hundred ns per 10 ms buffer.
/// </summary>
public sealed class AudioRing
{
    public const int Channels = 2;
    private readonly float[] _buf;
    private readonly int _capFrames;
    private readonly object _lock = new();
    private int _read;   // frame index
    private int _count;  // frames
    private long _overflowFrames;

    public AudioRing(int capacityFrames)
    {
        if (capacityFrames <= 0) throw new ArgumentOutOfRangeException(nameof(capacityFrames));
        _capFrames = capacityFrames;
        _buf = new float[capacityFrames * Channels];
    }

    public int CapacityFrames => _capFrames;

    /// <summary>Sample rate of the data currently in the ring (set by the producer).</summary>
    public int SampleRate { get; set; } = 48000;

    public int AvailableFrames { get { lock (_lock) return _count; } }

    public long OverflowFrames => Interlocked.Read(ref _overflowFrames);

    public void Write(ReadOnlySpan<float> interleaved)
    {
        var frames = interleaved.Length / Channels;
        if (frames == 0) return;
        lock (_lock)
        {
            if (frames > _capFrames)
            {
                var skip = frames - _capFrames;
                interleaved = interleaved.Slice(skip * Channels);
                Interlocked.Add(ref _overflowFrames, skip);
                frames = _capFrames;
            }
            var free = _capFrames - _count;
            if (frames > free)
            {
                var drop = frames - free;
                _read = (_read + drop) % _capFrames;
                _count -= drop;
                Interlocked.Add(ref _overflowFrames, drop);
            }
            var write = (_read + _count) % _capFrames;
            var first = Math.Min(frames, _capFrames - write);
            interleaved.Slice(0, first * Channels).CopyTo(_buf.AsSpan(write * Channels));
            if (first < frames)
                interleaved.Slice(first * Channels).CopyTo(_buf.AsSpan(0));
            _count += frames;
        }
    }

    /// <summary>Reads up to dest.Length/2 frames. Returns frames read.</summary>
    public int Read(Span<float> dest)
    {
        lock (_lock)
        {
            var frames = Math.Min(dest.Length / Channels, _count);
            var first = Math.Min(frames, _capFrames - _read);
            _buf.AsSpan(_read * Channels, first * Channels).CopyTo(dest);
            if (first < frames)
                _buf.AsSpan(0, (frames - first) * Channels).CopyTo(dest.Slice(first * Channels));
            _read = (_read + frames) % _capFrames;
            _count -= frames;
            return frames;
        }
    }

    /// <summary>Drops the oldest frames until at most <paramref name="keepFrames"/> remain. Returns frames dropped.</summary>
    public int TrimTo(int keepFrames)
    {
        lock (_lock)
        {
            var drop = Math.Max(0, _count - keepFrames);
            _read = (_read + drop) % _capFrames;
            _count -= drop;
            return drop;
        }
    }

    public void Clear()
    {
        lock (_lock) { _read = 0; _count = 0; }
    }
}
