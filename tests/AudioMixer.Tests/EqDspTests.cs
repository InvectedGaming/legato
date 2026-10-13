using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Settings;

namespace AudioMixer.Tests;

/// <summary>Biquad design, the per-channel EQ processor and its safety limiter.</summary>
[Collection(AllocationCollection.Name)]
public class EqDspTests
{
    private const int Rate = 48000;

    private static float[] Noise(int frames, float amplitude, int seed = 1)
    {
        var r = new Random(seed);
        var buf = new float[frames * 2];
        for (var i = 0; i < buf.Length; i++) buf[i] = (float)((r.NextDouble() * 2 - 1) * amplitude);
        return buf;
    }

    private static float[] Sine(int frames, double freq, float amplitude, int startFrame = 0)
    {
        var buf = new float[frames * 2];
        for (var f = 0; f < frames; f++)
        {
            var s = (float)(amplitude * Math.Sin(2 * Math.PI * freq * (f + startFrame) / Rate));
            buf[2 * f] = s;
            buf[2 * f + 1] = s;
        }
        return buf;
    }

    private static EqProcessor Processor(EqValues v)
    {
        var p = new EqProcessor();
        p.Prepare(Rate, 2);
        p.SetValues(v);
        return p;
    }

    // ---------- biquad design ----------

    [Theory]
    [InlineData(1000, 12, 1.41)]
    [InlineData(100, -12, 0.5)]
    [InlineData(31, 6, 10)]
    [InlineData(16000, -6, 0.1)]
    [InlineData(5000, 3.5, 2)]
    public void Peaking_magnitude_at_centre_equals_gain(double f, double gain, double q)
    {
        var c = Biquad.Design(EqFilterType.Peaking, Rate, f, gain, q);
        Assert.InRange(Biquad.MagnitudeDb(c, f, Rate), gain - 0.1, gain + 0.1);
    }

    [Theory]
    [InlineData(EqFilterType.LowShelf, 200, 12)]
    [InlineData(EqFilterType.LowShelf, 1000, -9)]
    [InlineData(EqFilterType.HighShelf, 2000, 12)]
    [InlineData(EqFilterType.HighShelf, 1000, -6)]
    public void Shelf_is_half_gain_at_corner_and_full_gain_on_the_shelf(EqFilterType type, double f, double gain)
    {
        var c = Biquad.Design(type, Rate, f, gain, 0.7071);
        Assert.InRange(Biquad.MagnitudeDb(c, f, Rate), gain / 2 - 0.1, gain / 2 + 0.1);
        var plateau = type == EqFilterType.LowShelf ? 2.0 : 23500.0;
        Assert.InRange(Biquad.MagnitudeDb(c, plateau, Rate), gain - 0.1, gain + 0.1);
    }

    [Theory]
    [InlineData(EqFilterType.LowPass, 1000, 0.7071)]
    [InlineData(EqFilterType.LowPass, 5000, 2)]
    [InlineData(EqFilterType.HighPass, 80, 0.7071)]
    [InlineData(EqFilterType.HighPass, 2000, 0.5)]
    public void Pass_filters_have_magnitude_q_at_cutoff(EqFilterType type, double f, double q)
    {
        var c = Biquad.Design(type, Rate, f, 0, q);
        var expected = 20 * Math.Log10(q); // RBJ: |H(w0)| = Q, i.e. -3.01 dB at Q = 0.7071
        Assert.InRange(Biquad.MagnitudeDb(c, f, Rate), expected - 0.1, expected + 0.1);
        var pass = type == EqFilterType.LowPass ? 10.0 : 20000.0;
        Assert.InRange(Biquad.MagnitudeDb(c, pass, Rate), -0.1, 0.1);
    }

    [Fact]
    public void Notch_removes_its_centre_and_passes_elsewhere()
    {
        var c = Biquad.Design(EqFilterType.Notch, Rate, 1000, 0, 5);
        Assert.True(Biquad.MagnitudeDb(c, 1000, Rate) < -100);
        Assert.InRange(Biquad.MagnitudeDb(c, 100, Rate), -0.1, 0.1);
        Assert.InRange(Biquad.MagnitudeDb(c, 10000, Rate), -0.1, 0.1);
    }

    [Fact]
    public void Zero_gain_peaking_and_shelves_are_exact_identity()
    {
        foreach (var t in new[] { EqFilterType.Peaking, EqFilterType.LowShelf, EqFilterType.HighShelf })
            Assert.True(Biquad.Design(t, Rate, 1000, 0, 1).IsIdentity);
    }

    [Fact]
    public void Every_type_is_stable_at_extreme_parameters()
    {
        foreach (var rate in new[] { 16000, 44100, 48000, 96000 })
        foreach (var t in Enum.GetValues<EqFilterType>())
        foreach (var f in new[] { 20.0, 20000.0, 1e9, -5, double.NaN })
        foreach (var q in new[] { 0.1, 10.0, 0, double.PositiveInfinity })
        foreach (var g in new[] { -12.0, 12.0, 1e6 })
        {
            var c = Biquad.Design(t, rate, f, g, q);
            Assert.True(double.IsFinite(c.B0 + c.B1 + c.B2 + c.A1 + c.A2), $"{t} {rate} {f} {q} {g}");
            Assert.True(Biquad.IsStable(c), $"unstable {t} rate={rate} f={f} q={q} g={g}: {c}");
        }
    }

    // ---------- processor ----------

    [Fact]
    public void Flat_eq_is_bit_transparent()
    {
        var p = Processor(EqValues.Flat());
        for (var block = 0; block < 20; block++)
        {
            var input = Noise(480, 0.99f, block);
            var buf = (float[])input.Clone();
            p.Process(buf);
            Assert.Equal(input, buf);
        }
    }

    [Fact]
    public void Disabled_bands_and_disabled_eq_are_bit_transparent()
    {
        var v = EqValues.Flat();
        foreach (var b in v.Bands) { b.Gain = 9; b.Enabled = false; }
        var p = Processor(v);
        var input = Noise(1024, 0.9f);
        var buf = (float[])input.Clone();
        p.Process(buf);
        Assert.Equal(input, buf);

        var loud = EqValues.Flat();
        loud.Enabled = false;
        loud.BassBoost = 12;
        loud.Bands[0].Type = EqFilterType.HighPass;
        p = Processor(loud);
        buf = (float[])input.Clone();
        p.Process(buf);
        Assert.Equal(input, buf);
    }

    [Fact]
    public void Effect_enabled_false_leaves_buffer_untouched()
    {
        var v = EqValues.Flat();
        v.Preamp = 12;
        var p = Processor(v);
        p.Enabled = false;
        var input = Noise(256, 0.5f);
        var buf = (float[])input.Clone();
        p.Process(buf);
        Assert.Equal(input, buf);
    }

    [Fact]
    public void Peaking_band_changes_a_sine_by_its_gain()
    {
        var v = EqValues.Flat();
        v.Limiter = false;
        v.Bands[5].Gain = 6; // 1 kHz
        var p = Processor(v);
        float peak = 0;
        for (var block = 0; block < 100; block++)
        {
            var buf = Sine(480, 1000, 0.25f, block * 480);
            p.Process(buf);
            if (block > 50) peak = Math.Max(peak, buf.Max(Math.Abs));
        }
        var db = 20 * Math.Log10(peak / 0.25);
        Assert.InRange(db, 5.9, 6.1);
    }

    [Fact]
    public void Limiter_keeps_output_at_or_below_0_dbfs()
    {
        var v = EqValues.Flat();
        v.Preamp = 12;
        v.BassBoost = 12;
        v.TrebleBoost = 12;
        foreach (var b in v.Bands) b.Gain = 12;
        var p = Processor(v);
        for (var block = 0; block < 200; block++)
        {
            var buf = block % 2 == 0 ? Sine(480, 100, 1f, block * 480) : Noise(480, 1f, block);
            p.Process(buf);
            Assert.All(buf, s => Assert.True(Math.Abs(s) <= 1f && float.IsFinite(s), $"sample {s}"));
        }
    }

    [Fact]
    public void Without_limiter_boosts_exceed_full_scale()
    {
        var v = EqValues.Flat();
        v.Preamp = 12;
        v.Limiter = false;
        var p = Processor(v);
        var buf = Sine(480, 1000, 0.5f);
        p.Process(buf);
        Assert.True(buf.Max(Math.Abs) > 1.5f);
    }

    [Fact]
    public void Decaying_state_is_flushed_to_exact_zero_without_denormals()
    {
        var v = EqValues.Flat();
        v.Limiter = false;
        for (var i = 0; i < v.Bands.Count; i++) v.Bands[i].Gain = i % 2 == 0 ? 12 : -12;
        v.Bands[0].Type = EqFilterType.HighPass;
        v.Bands[9].Type = EqFilterType.LowPass;
        v.Bands[4].Type = EqFilterType.Notch;
        v.Bands[4].Q = 10;
        var p = Processor(v);
        var impulse = new float[960];
        impulse[0] = impulse[1] = 1;
        p.Process(impulse);
        float[] buf = Array.Empty<float>();
        for (var block = 0; block < 4000; block++) // ~40 s of silence
        {
            buf = new float[960];
            p.Process(buf);
            Assert.All(buf, s => Assert.False(float.IsSubnormal(s) || float.IsNaN(s), $"bad sample {s} in block {block}"));
        }
        Assert.All(buf, s => Assert.Equal(0f, s));
    }

    [Fact]
    public void Nan_input_does_not_poison_the_filter_state()
    {
        var v = EqValues.Flat();
        v.Bands[2].Gain = 6;
        var p = Processor(v);
        var bad = Sine(480, 440, 0.5f);
        bad[100] = float.NaN;
        p.Process(bad);
        var good = Sine(480, 440, 0.5f, 480);
        p.Process(good);
        Assert.All(good, s => Assert.True(float.IsFinite(s)));
    }

    [Fact]
    public void Coefficient_swap_is_click_free()
    {
        // A 1 kHz sine through a 1 kHz peaking band switched from +6 dB to -6 dB. The largest sample-to-sample step during the
        // change must not exceed the steady-state step of the louder setting (no discontinuity).
        var up = EqValues.Flat();
        up.Bands[5].Gain = 6;
        var down = up.Clone();
        down.Bands[5].Gain = -6;
        var p = Processor(up);
        float MaxStep(float[] b, float prev)
        {
            var m = Math.Abs(b[0] - prev);
            for (var i = 2; i < b.Length; i += 2) m = Math.Max(m, Math.Abs(b[i] - b[i - 2]));
            return m;
        }
        float last = 0, steady = 0, transition = 0;
        var frame = 0;
        for (var block = 0; block < 60; block++, frame += 480)
        {
            if (block == 40) p.SetValues(down);
            var buf = Sine(480, 1000, 0.25f, frame);
            p.Process(buf);
            var step = MaxStep(buf, last);
            last = buf[^2];
            if (block is > 20 and < 40) steady = Math.Max(steady, step);
            if (block >= 40) transition = Math.Max(transition, step);
        }
        Assert.True(transition <= steady * 1.02f, $"transition step {transition} > steady {steady}");
    }

    [Fact]
    public void Process_and_parameter_swaps_do_not_allocate()
    {
        var a = EqValues.Flat();
        a.Bands[1].Gain = 5;
        var b = a.Clone();
        b.Bands[1].Gain = -5;
        b.BassBoost = 6;
        var p = Processor(a);
        var buf = Noise(480, 0.5f);
        p.Process(buf); // first design
        void Sequence()
        {
            for (var i = 0; i < 100; i++)
            {
                p.SetValues(i % 2 == 0 ? a : b);
                p.Process(buf);
            }
        }
        // Warm-up run (the swap path compiled and run once), then the measured run, on one dedicated thread.
        Assert.Equal(0, Allocation.Measure(Sequence));
    }

    [Fact]
    public void Response_curve_matches_configuration()
    {
        var v = EqValues.Flat();
        double[] f = { 20, 100, 1000, 10000, 20000 };
        var db = new double[f.Length];
        EqProcessor.Response(v, f, db);
        Assert.All(db, d => Assert.Equal(0, d, 6));

        v.Preamp = -3;
        v.Bands[5].Gain = 6; // 1 kHz
        EqProcessor.Response(v, f, db);
        Assert.InRange(db[2], 2.9, 3.1);
        Assert.InRange(db[0], -3.1, -2.9);
    }

    [Fact]
    public void Values_normalize_clamps_and_fills_bands()
    {
        var v = new EqValues
        {
            Preamp = 99, BassBoost = double.NaN,
            Bands = new() { new EqBandSettings { Frequency = 5, Gain = -40, Q = 50 } },
        };
        v.Normalize();
        Assert.Equal(12, v.Preamp);
        Assert.Equal(0, v.BassBoost);
        Assert.Equal(EqLimits.BandCount, v.Bands.Count);
        Assert.Equal((20, -12, 10), (v.Bands[0].Frequency, v.Bands[0].Gain, v.Bands[0].Q));
        Assert.Equal(EqLimits.DefaultFrequencies[9], v.Bands[9].Frequency);
    }
}
