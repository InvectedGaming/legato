using System.Runtime.CompilerServices;

namespace AudioMixer.Engine.Dsp.Mic;

/// <summary>Small real-time helpers shared by the mic effects.</summary>
internal static class MicDsp
{
    /// <summary>Lowest level the detectors work with (-120 dBFS). Keeps log10 finite.</summary>
    public const float MinLevel = 1e-6f;

    /// <summary>Values smaller than this in filter/envelope state are flushed to 0, so the CPU never runs on denormals.
    /// .NET has no portable flush-to-zero switch, so every recursive state variable is flushed explicitly.</summary>
    public const float DenormalLimit = 1e-15f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float DbToLin(float db) => MathF.Pow(10f, db * 0.05f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float LinToDb(float lin) => 20f * MathF.Log10(MathF.Max(lin, MinLevel));

    /// <summary>One-pole smoothing coefficient for a time constant in ms (0 = instant).</summary>
    public static float Coef(float ms, int sampleRate) =>
        ms <= 0 || sampleRate <= 0 ? 0f : MathF.Exp(-1f / (ms * 0.001f * sampleRate));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Flush(float v) => MathF.Abs(v) < DenormalLimit ? 0f : v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Flush(double v) => Math.Abs(v) < DenormalLimit ? 0d : v;

    /// <summary>Largest absolute sample of one interleaved frame.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FramePeak(Span<float> buf, int offset, int channels)
    {
        var p = 0f;
        for (var c = 0; c < channels; c++)
        {
            var a = MathF.Abs(buf[offset + c]);
            if (a > p) p = a;
        }
        return p;
    }
}

/// <summary>
/// Lock-free "largest value since the last take" cell, for meters the audio thread pushes and the UI thread reads.
/// Like <see cref="PeakMeter"/> but for single values (gain reduction in dB, probabilities).
/// </summary>
public sealed class MaxHold
{
    private int _bits;

    public void Push(float value)
    {
        if (!(value > 0)) return; // also drops NaN
        int cur;
        do
        {
            cur = Volatile.Read(ref _bits);
            if (BitConverter.Int32BitsToSingle(cur) >= value) return;
        } while (Interlocked.CompareExchange(ref _bits, BitConverter.SingleToInt32Bits(value), cur) != cur);
    }

    public float Take() => BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref _bits, 0));
}
