namespace AudioMixer.Engine.Dsp;

public enum SampleKind
{
    Float32,
    Pcm16,
    Pcm24,
    Pcm32,
}

/// <summary>Converts between device buffers (any channel count, float/int PCM) and the mixer's interleaved stereo float.</summary>
public static class SampleConverter
{
    public static int BytesPerSample(SampleKind k) => k switch
    {
        SampleKind.Float32 => 4,
        SampleKind.Pcm16 => 2,
        SampleKind.Pcm24 => 3,
        SampleKind.Pcm32 => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(k)),
    };

    /// <summary>Device bytes to stereo float. Mono is duplicated; more than 2 channels keep front L/R.</summary>
    public static void ToStereo(ReadOnlySpan<byte> src, SampleKind kind, int channels, int frames, Span<float> dst)
    {
        var bps = BytesPerSample(kind);
        var stride = bps * channels;
        for (var f = 0; f < frames; f++)
        {
            var off = f * stride;
            var l = ReadSample(src, off, kind);
            var r = channels > 1 ? ReadSample(src, off + bps, kind) : l;
            dst[f * 2] = l;
            dst[f * 2 + 1] = r;
        }
    }

    /// <summary>Stereo float to device bytes. Mono gets (L+R)/2; more than 2 channels get L/R in front, silence elsewhere.</summary>
    public static void FromStereo(ReadOnlySpan<float> src, Span<byte> dst, SampleKind kind, int channels, int frames)
    {
        var bps = BytesPerSample(kind);
        var stride = bps * channels;
        dst.Slice(0, frames * stride).Clear();
        for (var f = 0; f < frames; f++)
        {
            var off = f * stride;
            var l = src[f * 2];
            var r = src[f * 2 + 1];
            if (channels == 1)
            {
                WriteSample(dst, off, kind, (l + r) * 0.5f);
            }
            else
            {
                WriteSample(dst, off, kind, l);
                WriteSample(dst, off + bps, kind, r);
            }
        }
    }

    private static float ReadSample(ReadOnlySpan<byte> b, int off, SampleKind kind) => kind switch
    {
        SampleKind.Float32 => BitConverter.ToSingle(b.Slice(off, 4)),
        SampleKind.Pcm16 => BitConverter.ToInt16(b.Slice(off, 2)) / 32768f,
        SampleKind.Pcm24 => ((b[off] << 8 | b[off + 1] << 16 | b[off + 2] << 24) >> 8) / 8388608f,
        SampleKind.Pcm32 => BitConverter.ToInt32(b.Slice(off, 4)) / 2147483648f,
        _ => 0f,
    };

    private static void WriteSample(Span<byte> b, int off, SampleKind kind, float v)
    {
        v = Math.Clamp(v, -1f, 1f);
        switch (kind)
        {
            case SampleKind.Float32:
                BitConverter.TryWriteBytes(b.Slice(off, 4), v);
                break;
            case SampleKind.Pcm16:
                BitConverter.TryWriteBytes(b.Slice(off, 2), (short)Math.Clamp(MathF.Round(v * 32767f), -32768, 32767));
                break;
            case SampleKind.Pcm24:
                var i24 = (int)Math.Clamp(MathF.Round(v * 8388607f), -8388608, 8388607);
                b[off] = (byte)i24;
                b[off + 1] = (byte)(i24 >> 8);
                b[off + 2] = (byte)(i24 >> 16);
                break;
            case SampleKind.Pcm32:
                BitConverter.TryWriteBytes(b.Slice(off, 4), (int)Math.Clamp(v * 2147483647.0, int.MinValue, int.MaxValue));
                break;
        }
    }

    /// <summary>Adds src into acc with a linear gain ramp g0 to g1 across the buffer (no zipper noise on fader moves).</summary>
    public static void MixRamp(ReadOnlySpan<float> src, Span<float> acc, float g0, float g1)
    {
        var frames = src.Length / 2;
        if (g0 == g1)
        {
            if (g0 == 0f) return;
            for (var i = 0; i < src.Length; i++) acc[i] += src[i] * g0;
            return;
        }
        var step = (g1 - g0) / Math.Max(1, frames);
        var g = g0;
        for (var f = 0; f < frames; f++)
        {
            g += step;
            acc[f * 2] += src[f * 2] * g;
            acc[f * 2 + 1] += src[f * 2 + 1] * g;
        }
    }

    /// <summary>In-place linear gain ramp, then hard clip to [-1, 1].</summary>
    public static void ApplyRampAndClip(Span<float> buf, float g0, float g1)
    {
        var frames = buf.Length / 2;
        var step = (g1 - g0) / Math.Max(1, frames);
        var g = g0;
        for (var f = 0; f < frames; f++)
        {
            g += step;
            buf[f * 2] = Math.Clamp(buf[f * 2] * g, -1f, 1f);
            buf[f * 2 + 1] = Math.Clamp(buf[f * 2 + 1] * g, -1f, 1f);
        }
    }
}
