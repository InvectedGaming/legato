using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Dsp.Mic;

namespace AudioMixer.Tests;

/// <summary>The windowed-sinc resampler and the resampled noise-suppression path (44.1 kHz and 96 kHz synthetic input).</summary>
public class ResamplerTests
{
    private static float[] Tone(double freq, double amplitude, int rate, int samples)
    {
        var a = new float[samples];
        for (var i = 0; i < samples; i++) a[i] = (float)(amplitude * Math.Sin(2 * Math.PI * freq * i / rate));
        return a;
    }

    /// <summary>Feeds input in chunks of the given (odd) sizes and collects every output sample.</summary>
    private static float[] Run(SincResampler r, float[] input, int[] sizes)
    {
        var outBuf = new float[r.MaxOutput(r.MaxInput)];
        var result = new List<float>();
        var pos = 0;
        for (var k = 0; pos < input.Length; k++)
        {
            var n = Math.Min(Math.Min(sizes[k % sizes.Length], r.MaxInput), input.Length - pos);
            var m = r.Process(input.AsSpan(pos, n), outBuf);
            for (var i = 0; i < m; i++) result.Add(outBuf[i]);
            pos += n;
        }
        return result.ToArray();
    }

    /// <summary>Frequency of the strongest component, refined by parabolic interpolation over a Goertzel scan.</summary>
    private static double DominantFrequency(ReadOnlySpan<float> x, int rate, double lo, double hi, double step)
    {
        double best = 0, bestF = lo;
        for (var f = lo; f <= hi; f += step)
        {
            var p = Power(x, rate, f);
            if (p > best) { best = p; bestF = f; }
        }
        var a = Power(x, rate, bestF - step);
        var c = Power(x, rate, bestF + step);
        var denom = a - 2 * best + c;
        return denom == 0 ? bestF : bestF + step * 0.5 * (a - c) / denom;
    }

    private static double Power(ReadOnlySpan<float> x, int rate, double f)
    {
        var w = 2 * Math.PI * f / rate;
        var coeff = 2 * Math.Cos(w);
        double s1 = 0, s2 = 0;
        foreach (var v in x)
        {
            var s0 = v + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        return s1 * s1 + s2 * s2 - coeff * s1 * s2;
    }

    [Theory]
    [InlineData(44100, 48000)]
    [InlineData(48000, 44100)]
    [InlineData(96000, 48000)]
    [InlineData(48000, 96000)]
    [InlineData(16000, 48000)]
    [InlineData(48000, 8000)]
    public void Tone_frequency_and_level_survive_resampling_with_odd_buffer_sizes(int inRate, int outRate)
    {
        var r = new SincResampler(1024);
        r.Configure(inRate, outRate);
        const double freq = 997;
        var input = Tone(freq, 0.5, inRate, inRate); // 1 s
        var output = Run(r, input, new[] { 1, 7, 441, 1023, 3, 480, 129 });

        Assert.All(output, s => Assert.True(float.IsFinite(s)));
        // Output count: 1 s at the output rate minus the processing lag (half-width in input samples), within rounding.
        var expected = (input.Length - r.HalfWidth) * (double)outRate / inRate;
        Assert.InRange(output.Length, expected - 3, expected + 3);

        var steady = output.AsSpan(output.Length / 4, output.Length / 2);
        var f = DominantFrequency(steady, outRate, 900, 1100, 1);
        Assert.InRange(f, freq - 0.5, freq + 0.5);
        double e = 0;
        foreach (var v in steady) e += v * (double)v;
        var rms = Math.Sqrt(e / steady.Length);
        Assert.InRange(rms, 0.5 / Math.Sqrt(2) * 0.995, 0.5 / Math.Sqrt(2) * 1.005);
    }

    [Theory]
    [InlineData(44100, 48000)]
    [InlineData(96000, 48000)]
    public void Output_sample_j_is_the_input_signal_at_time_j_over_out_rate(int inRate, int outRate)
    {
        // No time shift: compare against the analytic tone at the output times (steady state, away from the start).
        var r = new SincResampler(1024);
        r.Configure(inRate, outRate);
        const double freq = 1000;
        var input = Tone(freq, 0.5, inRate, inRate / 2);
        var output = Run(r, input, new[] { 333, 1, 1000 });
        for (var j = 2000; j < output.Length - 10; j++)
        {
            var ideal = 0.5 * Math.Sin(2 * Math.PI * freq * j / outRate);
            Assert.True(Math.Abs(output[j] - ideal) < 2e-4, $"sample {j}: {output[j]} vs {ideal}");
        }
    }

    [Fact]
    public void Downsampling_suppresses_content_above_the_new_nyquist()
    {
        // 30 kHz at 96 kHz cannot exist at 48 kHz: it must be removed, not folded down to 18 kHz.
        var r = new SincResampler(1024);
        r.Configure(96000, 48000);
        var output = Run(r, Tone(30000, 0.5, 96000, 96000), new[] { 1024 });
        var steady = output.AsSpan(1000, output.Length - 2000);
        double e = 0;
        foreach (var v in steady) e += v * (double)v;
        var db = 20 * Math.Log10(Math.Sqrt(e / steady.Length) / (0.5 / Math.Sqrt(2)) + 1e-12);
        Assert.True(db < -60, $"alias at {db:0.0} dB");
    }

    [Fact]
    public void Silence_and_extreme_input_never_produce_nan()
    {
        var r = new SincResampler(1024);
        r.Configure(44100, 48000);
        var input = new float[5000];
        input[100] = 1e30f;
        input[200] = -1e30f;
        var output = Run(r, input, new[] { 17 });
        Assert.All(output, s => Assert.False(float.IsNaN(s)));
        Assert.Throws<ArgumentOutOfRangeException>(() => r.Configure(4000, 48000));
        Assert.Throws<ArgumentOutOfRangeException>(() => r.Configure(48000, 400000));
    }

    [Fact]
    public void Resampler_does_not_allocate_while_processing_or_reconfiguring()
    {
        var r = new SincResampler(1024);
        var input = Tone(440, 0.3, 44100, 1024);
        var output = new float[r.MaxOutput(1024) * 4];
        r.Configure(44100, 48000);
        r.Process(input, output);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
        {
            if (i == 100) r.Configure(96000, 48000);
            r.Process(input.AsSpan(0, 1 + i % 1000), output);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // ---------- noise suppression around the resampler ----------

    private static float[] Stereo(float[] mono)
    {
        var s = new float[mono.Length * 2];
        for (var i = 0; i < mono.Length; i++) s[2 * i] = s[2 * i + 1] = mono[i];
        return s;
    }

    private static void ProcessInChunks(NoiseSuppressor ns, float[] stereo, int[] sizes)
    {
        var frames = stereo.Length / 2;
        var pos = 0;
        for (var k = 0; pos < frames; k++)
        {
            var n = Math.Min(sizes[k % sizes.Length], frames - pos);
            ns.Process(stereo.AsSpan(pos * 2, n * 2));
            pos += n;
        }
    }

    [RnNoiseTheory]
    [InlineData(44100)]
    [InlineData(96000)]
    public void Denoiser_dry_path_at_other_rates_is_the_input_delayed_by_the_reported_latency(int rate)
    {
        // Strength 0 = the time-aligned dry path only (resampled to 48 kHz and back): the output must be the input tone delayed by
        // exactly LatencyMsAt(rate), whatever the buffer sizes (including odd ones and ones larger than the internal chunk).
        using var ns = new NoiseSuppressor { Strength = 0 };
        ns.Prepare(rate, 2);
        Assert.True(ns.CanRun);
        Assert.True(ns.Resampling);
        const double freq = 1000;
        var seconds = 1;
        var mono = Tone(freq, 0.5, rate, rate * seconds);
        var buf = Stereo(mono);
        ProcessInChunks(ns, buf, new[] { 1, 7, 441, 1023, 3000, 480, 129, 5000 });
        Assert.True(ns.Active);
        Assert.Equal(0, ns.Underruns);

        var delaySamples = NoiseSuppressor.LatencyMsAt(rate) * rate / 1000.0;
        Assert.Equal(NoiseSuppressor.LatencySamples * (double)rate / NoiseSuppressor.SampleRate + NoiseSuppressor.ResamplePrimeSamples(rate),
            delaySamples, 6);
        for (var i = rate / 10; i < mono.Length; i++)
        {
            var ideal = 0.5 * Math.Sin(2 * Math.PI * freq * (i - delaySamples) / rate);
            Assert.True(Math.Abs(buf[2 * i] - ideal) < 5e-4, $"frame {i}: {buf[2 * i]} vs {ideal}");
            Assert.Equal(buf[2 * i], buf[2 * i + 1]);
        }
    }

    [RnNoiseTheory]
    [InlineData(44100)]
    [InlineData(96000)]
    public void Denoiser_at_other_rates_keeps_a_voice_band_tone_and_never_outputs_nan(int rate)
    {
        using var ns = new NoiseSuppressor { Strength = 100 };
        ns.Prepare(rate, 2);
        var rnd = new Random(5);
        var mono = Tone(440, 0.3, rate, rate * 2);
        for (var i = 0; i < mono.Length; i++) mono[i] += (float)((rnd.NextDouble() - 0.5) * 0.002);
        var buf = Stereo(mono);
        ProcessInChunks(ns, buf, new[] { 333, 1, 4097, 480 });
        Assert.Equal(0, ns.Underruns);
        Assert.All(buf, s => Assert.True(float.IsFinite(s)));
        var left = new float[mono.Length / 2];
        for (var i = 0; i < left.Length; i++) left[i] = buf[2 * (mono.Length / 2 + i)];
        var f = DominantFrequency(left, rate, 400, 480, 1);
        Assert.InRange(f, 439, 441);
    }

    [RnNoiseFact]
    public void Denoiser_resampled_path_does_not_allocate()
    {
        using var ns = new NoiseSuppressor();
        var buf = Stereo(Tone(440, 0.3, 44100, 441));
        // GetAllocatedBytesForCurrentThread also counts one-time runtime work done on this thread: interning the string literals
        // of a method the first time it is compiled with them (e.g. SincResampler.Configure's exception message), class
        // initialisation, and tiered-compilation transitions (OSR). Whether that work fell inside the measured window used to
        // depend on timing and on which other tests had already run in the process, so the test failed now and then. So the
        // warm-up now runs exactly the measured sequence once (both rates, the rate change included), and the test project
        // runs with tiered compilation off (AudioMixer.Tests.csproj), so no method is recompiled while it is being measured.
        void Run()
        {
            ns.Prepare(44100, 2);
            for (var i = 0; i < 300; i++)
            {
                if (i == 150) ns.Prepare(96000, 2); // a rate change reconfigures without allocating too
                ns.Process(buf);
            }
        }
        Run();
        ns.Prepare(44100, 2);
        for (var i = 0; i < 20; i++) ns.Process(buf);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Latency_report()
    {
        Assert.Equal(20.0, NoiseSuppressor.LatencyMsAt(48000));
        // 44.1 kHz: 20 ms + 74 samples of resampling FIFO (about 1.7 ms); 96 kHz: 20 ms + 145 samples (about 1.5 ms).
        Assert.Equal(74, NoiseSuppressor.ResamplePrimeSamples(44100));
        Assert.Equal(145, NoiseSuppressor.ResamplePrimeSamples(96000));
        Assert.InRange(NoiseSuppressor.LatencyMsAt(44100), 21.6, 21.8);
        Assert.InRange(NoiseSuppressor.LatencyMsAt(96000), 21.4, 21.6);
        Assert.False(NoiseSuppressor.SupportsRate(4000));
        Assert.True(NoiseSuppressor.SupportsRate(8000));
        Assert.True(NoiseSuppressor.SupportsRate(192000));
    }
}

/// <summary>A theory that is skipped (with the reason) when the RNNoise native library cannot be loaded in the test host.</summary>
public sealed class RnNoiseTheoryAttribute : TheoryAttribute
{
    public RnNoiseTheoryAttribute()
    {
        if (RnNoiseNative.Error is { } e) Skip = "RNNoise not available: " + e;
    }
}
