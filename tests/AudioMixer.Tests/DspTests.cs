using AudioMixer.Engine.Dsp;

namespace AudioMixer.Tests;

public class DspTests
{
    private static float[] Ramp(int frames, int start = 0)
    {
        var a = new float[frames * 2];
        for (var i = 0; i < frames; i++) { a[i * 2] = start + i; a[i * 2 + 1] = -(start + i); }
        return a;
    }

    [Fact]
    public void Ring_preserves_order_across_wrap()
    {
        var ring = new AudioRing(10);
        ring.Write(Ramp(7));
        var tmp = new float[10];
        Assert.Equal(5, ring.Read(tmp));
        ring.Write(Ramp(6, 7)); // wraps
        var outp = new float[16];
        Assert.Equal(8, ring.Read(outp));
        Assert.Equal(new[] { 5f, 6, 7, 8, 9, 10, 11, 12 }, Enumerable.Range(0, 8).Select(i => outp[i * 2]));
    }

    [Fact]
    public void Ring_overflow_drops_oldest()
    {
        var ring = new AudioRing(4);
        ring.Write(Ramp(6));
        Assert.Equal(4, ring.AvailableFrames);
        Assert.Equal(2, ring.OverflowFrames);
        var outp = new float[8];
        ring.Read(outp);
        Assert.Equal(2f, outp[0]);
    }

    [Fact]
    public void DriftReader_is_transparent_at_equal_rates_and_target_fill()
    {
        var ring = new AudioRing(48000) { SampleRate = 48000 };
        var reader = new DriftReader(ring, targetMs: 10, maxMs: 1000);
        ring.Write(Ramp(480)); // exactly the target cushion
        var outp = new float[480 * 2];
        // Feed one period, read one period: fill stays on target, so the correction is ~0.
        var produced = 480;
        var consumed = new List<float>();
        for (var k = 0; k < 20; k++)
        {
            ring.Write(Ramp(480, produced));
            produced += 480;
            reader.Read(outp, 48000);
            consumed.AddRange(Enumerable.Range(0, 480).Select(i => outp[i * 2]));
        }
        Assert.Equal(0, reader.UnderrunEvents);
        Assert.InRange(reader.Correction, 0.999, 1.001);
        // Output is the input sequence (interpolated, nearly integral) without jumps.
        for (var i = 1; i < consumed.Count; i++)
            Assert.InRange(consumed[i] - consumed[i - 1], 0.99f, 1.01f);
    }

    [Fact]
    public void DriftReader_speeds_up_when_producer_is_faster()
    {
        // Producer runs 0.1% fast relative to the consumer (VAC timer vs headphone crystal).
        var ring = new AudioRing(48000) { SampleRate = 48000 };
        var reader = new DriftReader(ring, targetMs: 20, maxMs: 200);
        var outp = new float[480 * 2];
        double acc = 0;
        var produced = 0;
        for (var k = 0; k < 3000; k++) // 30 s of audio
        {
            acc += 480 * 1.001;
            var n = (int)acc - produced;
            ring.Write(Ramp(n, produced));
            produced += n;
            reader.Read(outp, 48000);
        }
        Assert.True(reader.Correction > 1.0005, $"correction {reader.Correction}");
        // Fill stays near target (960) instead of growing by ~1400 frames.
        Assert.InRange(ring.AvailableFrames, 700, 1900);
        Assert.Equal(0, reader.DroppedFrames);
    }

    [Fact]
    public void DriftReader_converts_44k1_to_48k()
    {
        var ring = new AudioRing(48000) { SampleRate = 44100 };
        var reader = new DriftReader(ring, targetMs: 20, maxMs: 500);
        var outp = new float[480 * 2];
        var produced = 0;
        double acc = 0;
        for (var k = 0; k < 500; k++)
        {
            acc += 441;
            var n = (int)acc - produced;
            ring.Write(Ramp(n, produced));
            produced += n;
            reader.Read(outp, 48000);
        }
        Assert.Equal(0, reader.UnderrunEvents);
        Assert.InRange(reader.Correction, 0.997, 1.003);
        // Step between output samples ~ 44100/48000.
        var step = outp[100 * 2] - outp[99 * 2];
        Assert.InRange(step, 0.9f, 0.94f);
    }

    [Fact]
    public void DriftReader_outputs_silence_when_starved_and_counts_one_underrun()
    {
        var ring = new AudioRing(48000);
        var reader = new DriftReader(ring, targetMs: 10);
        var outp = Enumerable.Repeat(9f, 960).ToArray();
        reader.Read(outp, 48000);
        Assert.All(outp, v => Assert.Equal(0f, v));
        Assert.Equal(0, reader.UnderrunEvents); // idle source is not an underrun

        ring.Write(Ramp(1000));   // start needs target (480) + one read (480)
        reader.Read(outp, 48000); // consumes ~480
        reader.Read(outp, 48000); // consumes ~480
        reader.Read(outp, 48000); // ~40 left -> underrun, partial + silence
        Assert.Equal(1, reader.UnderrunEvents);
        Assert.Equal(0f, outp[^1]);
    }

    [Fact]
    public void DriftReader_drops_when_way_over_max()
    {
        var ring = new AudioRing(48000);
        var reader = new DriftReader(ring, targetMs: 10, maxMs: 50);
        ring.Write(Ramp(20000)); // stale audio queued while idle: trimmed at start, not counted
        reader.Read(new float[960], 48000);
        Assert.Equal(0, reader.DroppedFrames);
        Assert.InRange(ring.AvailableFrames, 470, 490); // ~target left after the read

        ring.Write(Ramp(10000)); // consumer stalled while playing: counted
        reader.Read(new float[960], 48000);
        Assert.True(reader.DroppedFrames > 9000);
    }

    [Fact]
    public void Converter_pcm16_mono_to_stereo_and_back()
    {
        var src = new byte[4];
        BitConverter.TryWriteBytes(src.AsSpan(0, 2), (short)16384);
        BitConverter.TryWriteBytes(src.AsSpan(2, 2), (short)-32768);
        var stereo = new float[4];
        SampleConverter.ToStereo(src, SampleKind.Pcm16, 1, 2, stereo);
        Assert.Equal(new[] { 0.5f, 0.5f, -1f, -1f }, stereo);

        var back = new byte[4];
        SampleConverter.FromStereo(stereo, back, SampleKind.Pcm16, 1, 2);
        Assert.InRange(BitConverter.ToInt16(back, 0), 16383, 16385);
    }

    [Fact]
    public void Converter_float_multichannel_keeps_front_pair()
    {
        // 6-channel float frame: L=0.1 R=0.2 then C, LFE, SL, SR
        var frame = new[] { 0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f };
        var bytes = new byte[frame.Length * 4];
        Buffer.BlockCopy(frame, 0, bytes, 0, bytes.Length);
        var stereo = new float[2];
        SampleConverter.ToStereo(bytes, SampleKind.Float32, 6, 1, stereo);
        Assert.Equal(new[] { 0.1f, 0.2f }, stereo);

        var outBytes = new byte[24];
        SampleConverter.FromStereo(stereo, outBytes, SampleKind.Float32, 6, 1);
        var outF = new float[6];
        Buffer.BlockCopy(outBytes, 0, outF, 0, 24);
        Assert.Equal(new[] { 0.1f, 0.2f, 0, 0, 0, 0 }, outF);
    }

    [Fact]
    public void Converter_pcm24_round_trip()
    {
        var stereo = new[] { 0.25f, -0.75f };
        var bytes = new byte[6];
        SampleConverter.FromStereo(stereo, bytes, SampleKind.Pcm24, 2, 1);
        var back = new float[2];
        SampleConverter.ToStereo(bytes, SampleKind.Pcm24, 2, 1, back);
        Assert.Equal(0.25f, back[0], 4);
        Assert.Equal(-0.75f, back[1], 4);
    }

    [Fact]
    public void PeakMeter_holds_max_until_taken()
    {
        var m = new PeakMeter();
        m.Push(new[] { 0.1f, -0.6f });
        m.Push(new[] { 0.3f });
        Assert.Equal(0.6f, m.Take());
        Assert.Equal(0f, m.Take());
    }
}
