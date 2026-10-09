namespace AudioMixer.Engine.Dsp;

/// <summary>Peak-hold meter: the audio thread pushes, the UI thread takes (and resets) the max since the last take.</summary>
public sealed class PeakMeter
{
    private int _bits; // float bits of the current max

    public void Push(ReadOnlySpan<float> samples, float gain = 1f)
    {
        var max = 0f;
        foreach (var s in samples)
        {
            var a = Math.Abs(s);
            if (a > max) max = a;
        }
        max *= gain;
        int cur;
        do
        {
            cur = Volatile.Read(ref _bits);
            if (BitConverter.Int32BitsToSingle(cur) >= max) return;
        } while (Interlocked.CompareExchange(ref _bits, BitConverter.SingleToInt32Bits(max), cur) != cur);
    }

    public float Take() => BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref _bits, 0));
}
