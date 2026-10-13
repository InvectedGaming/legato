using AudioMixer.Engine.Dsp.Mic;
using AudioMixer.Engine.Settings;

namespace AudioMixer.Tests;

/// <summary>A fact that is skipped (with the reason) when the RNNoise native library cannot be loaded in the test host.</summary>
public sealed class RnNoiseFactAttribute : FactAttribute
{
    public RnNoiseFactAttribute()
    {
        if (RnNoiseNative.Error is { } e) Skip = "RNNoise not available: " + e;
    }
}

/// <summary>Mic processing DSP: gate, compressor, limiter, high-pass, RNNoise framing, the chain (bypass, glitches, NaN, allocations).</summary>
[Collection(AllocationCollection.Name)]
public class MicProcessingDspTests
{
    private const int Rate = 48000;

    /// <summary>Interleaved stereo sine (same on both channels).</summary>
    private static float[] Sine(double freq, double amplitude, int frames, int startFrame = 0)
    {
        var a = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var v = (float)(amplitude * Math.Sin(2 * Math.PI * freq * (i + startFrame) / Rate));
            a[i * 2] = v;
            a[i * 2 + 1] = v;
        }
        return a;
    }

    private static double Db(double lin) => 20 * Math.Log10(lin);

    private static double Lin(double db) => Math.Pow(10, db / 20);

    private static float Peak(ReadOnlySpan<float> s)
    {
        var m = 0f;
        foreach (var x in s) m = Math.Max(m, Math.Abs(x));
        return m;
    }

    private static double Rms(ReadOnlySpan<float> s)
    {
        double e = 0;
        foreach (var x in s) e += x * (double)x;
        return Math.Sqrt(e / Math.Max(1, s.Length));
    }

    private static T Prepared<T>(T fx) where T : Engine.Dsp.IAudioEffect
    {
        fx.Prepare(Rate, 2);
        fx.Reset();
        return fx;
    }

    // ---------- gate ----------

    [Fact]
    public void Gate_opens_above_threshold_and_closes_below_threshold_minus_hysteresis()
    {
        var gate = Prepared(new NoiseGate { ThresholdDb = -40, HysteresisDb = 6, AttackMs = 1, HoldMs = 50, ReleaseMs = 20, RangeDb = -60 });

        // Well below the close threshold (-46): stays closed, attenuated by the range.
        var quiet = Sine(1000, Lin(-50), Rate / 2);
        gate.Process(quiet);
        Assert.False(gate.IsOpen);
        Assert.InRange(Db(Peak(quiet.AsSpan(quiet.Length / 2))), -111, -109); // -50 dB signal - 60 dB range

        // Between close (-46) and open (-40) thresholds while closed: still closed (hysteresis).
        var mid = Sine(1000, Lin(-43), Rate / 2);
        gate.Process(mid);
        Assert.False(gate.IsOpen);

        // 1 dB above the threshold: opens, passes at unity.
        var loud = Sine(1000, Lin(-39), Rate / 2);
        gate.Process(loud);
        Assert.True(gate.IsOpen);
        Assert.InRange(Db(Peak(loud.AsSpan(loud.Length / 2))), -39.1, -38.9);

        // Back between the thresholds while open: stays open (no chatter).
        mid = Sine(1000, Lin(-43), Rate / 2);
        gate.Process(mid);
        Assert.True(gate.IsOpen);
        Assert.InRange(Db(Peak(mid.AsSpan(mid.Length / 2))), -43.1, -42.9);

        // 1 dB below the close threshold: closes once the hold has passed.
        var below = Sine(1000, Lin(-47), Rate / 2);
        gate.Process(below);
        Assert.False(gate.IsOpen);
        Assert.True(gate.CurrentGain < Lin(-55));
    }

    [Fact]
    public void Gate_holds_open_for_the_hold_time()
    {
        var gate = Prepared(new NoiseGate { ThresholdDb = -30, HysteresisDb = 3, HoldMs = 200, ReleaseMs = 5, RangeDb = -90 });
        gate.Process(Sine(1000, Lin(-20), 4800));
        Assert.True(gate.IsOpen);
        gate.Process(new float[2 * 4800]); // 100 ms of silence: inside the hold
        Assert.True(gate.IsOpen);
        gate.Process(new float[2 * 9600]); // another 200 ms: hold expired
        Assert.False(gate.IsOpen);
        Assert.True(gate.CurrentGain < 1e-5f); // range at the floor: fading to full mute
    }

    // ---------- compressor ----------

    [Theory]
    [InlineData(-20f, 4f, 0f, 0f)]
    [InlineData(-30f, 2f, 0f, 6f)]
    [InlineData(-18f, 3f, 6f, 0f)]
    [InlineData(-24f, 10f, 12f, 3f)]
    public void Compressor_static_curve_matches_threshold_ratio_knee_and_makeup(float threshold, float ratio, float knee, float makeup)
    {
        var p = new CompressorParams(threshold, ratio, 1, 50, knee, makeup);
        foreach (var inDb in new[] { -50f, -35f, -25f, -20f, -18f, -15f, -10f, -6f, -3f })
        {
            var comp = Prepared(new Compressor { Params = p });
            // Constant-magnitude signal (square wave): the detector sees a steady level, so the static curve is exact.
            var a = (float)Lin(inDb);
            var buf = new float[2 * Rate / 2];
            for (var i = 0; i < buf.Length / 2; i++) buf[2 * i] = buf[2 * i + 1] = (i / 24) % 2 == 0 ? a : -a;
            comp.Process(buf);
            var outDb = Db(Peak(buf.AsSpan(buf.Length - 2000)));
            double expected;
            var d = inDb - threshold;
            if (2 * d < -knee) expected = inDb;
            else if (knee > 0 && 2 * Math.Abs(d) <= knee) expected = inDb + (1 / ratio - 1) * Math.Pow(d + knee / 2, 2) / (2 * knee);
            else expected = threshold + d / ratio;
            expected += makeup;
            Assert.True(Math.Abs(outDb - expected) <= 0.5, $"in {inDb} dB: out {outDb:0.00} dB, expected {expected:0.00} dB");
        }
    }

    [Fact]
    public void Compressor_simple_mode_scales_with_amount()
    {
        var light = CompressorParams.FromAmount(0);
        var heavy = CompressorParams.FromAmount(100);
        Assert.True(heavy.ThresholdDb < light.ThresholdDb);
        Assert.True(heavy.Ratio > light.Ratio);
        // A loud steady input is reduced more at a higher amount (before makeup).
        Assert.True(heavy.StaticCurve(-6) - -6 < light.StaticCurve(-6) - -6);
    }

    // ---------- limiter ----------

    [Fact]
    public void Limiter_output_never_exceeds_the_ceiling()
    {
        var lim = Prepared(new Limiter { CeilingDb = -3, ReleaseMs = 50 });
        var ceiling = (float)Lin(-3);
        var rnd = new Random(7);
        var buf = new float[2 * Rate];
        for (var i = 0; i < buf.Length; i++) buf[i] = (float)((rnd.NextDouble() * 2 - 1) * 4); // up to +12 dBFS
        var hot = Sine(100, 3.0, Rate); // +9.5 dBFS sine
        lim.Process(buf);
        lim.Process(hot);
        Assert.True(Peak(buf) <= ceiling + 1e-6f, $"peak {Peak(buf)} > {ceiling}");
        Assert.True(Peak(hot) <= ceiling + 1e-6f);
        Assert.True(lim.MaxReductionDbLastBlock > 10);

        // Below the ceiling it is transparent once released.
        var soft = Sine(1000, 0.1, Rate);
        var copy = (float[])soft.Clone();
        lim.Process(soft);
        Assert.InRange(Rms(soft.AsSpan(soft.Length / 2)) / Rms(copy.AsSpan(copy.Length / 2)), 0.999, 1.001);
    }

    // ---------- high-pass ----------

    [Fact]
    public void HighPass_removes_rumble_and_passes_voice()
    {
        double Gain(double freq)
        {
            var hpf = Prepared(new HighPassFilter { FrequencyHz = 80 });
            var buf = Sine(freq, 0.5, Rate);
            hpf.Process(buf);
            return Db(Rms(buf.AsSpan(buf.Length / 2)) / (0.5 / Math.Sqrt(2)));
        }
        Assert.True(Gain(20) < -20, $"20 Hz: {Gain(20):0.0} dB");
        Assert.InRange(Gain(80), -3.5, -2.5); // -3 dB at the cutoff
        Assert.InRange(Gain(1000), -0.1, 0.1);
    }

    // ---------- noise suppression ----------

    [RnNoiseFact]
    public void NoiseSuppression_reduces_broadband_noise_energy()
    {
        using var ns = new NoiseSuppressor();
        ns.Prepare(Rate, 2);
        var rnd = new Random(42);
        var frames = Rate * 4;
        var buf = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var noise = (float)((rnd.NextDouble() * 2 - 1) * 0.05);
            var t = i / (double)Rate;
            // Seconds 2..4 add a voiced, harmonic tone (150 Hz fundamental) on top of the noise.
            var tone = 0.0;
            if (t >= 2) for (var h = 1; h < 15; h++) tone += Math.Sin(2 * Math.PI * 150 * h * t + h) / h * 0.08;
            buf[2 * i] = buf[2 * i + 1] = noise + (float)tone;
        }
        var input = (float[])buf.Clone();
        for (var o = 0; o < buf.Length; o += 2 * 512) ns.Process(buf.AsSpan(o, Math.Min(2 * 512, buf.Length - o)));

        // Noise-only part (skip the first second while the model adapts): output energy at least 10 dB lower.
        var inNoise = Rms(input.AsSpan(2 * Rate, 2 * Rate / 2));
        var outNoise = Rms(buf.AsSpan(2 * Rate + 2 * NoiseSuppressor.LatencySamples, 2 * Rate / 2));
        Assert.True(Db(outNoise / inNoise) < -10, $"noise reduced by only {Db(outNoise / inNoise):0.0} dB");
        Assert.All(buf, s => Assert.True(float.IsFinite(s)));
    }

    [RnNoiseFact]
    public void NoiseSuppression_framing_handles_odd_buffer_sizes_with_a_fixed_latency()
    {
        // Strength 0 = the time-aligned dry path only, so the output must be the input delayed by exactly LatencySamples,
        // whatever the buffer sizes are.
        using var ns = new NoiseSuppressor { Strength = 0 };
        ns.Prepare(Rate, 2);
        var frames = 20000;
        var input = new float[frames * 2];
        var rnd = new Random(3);
        for (var i = 0; i < frames; i++) input[2 * i] = input[2 * i + 1] = (float)(rnd.NextDouble() - 0.5);
        var buf = (float[])input.Clone();
        var sizes = new[] { 1, 7, 479, 480, 481, 1000, 3, 960, 129 };
        var pos = 0;
        for (var k = 0; pos < frames; k++)
        {
            var n = Math.Min(sizes[k % sizes.Length], frames - pos);
            ns.Process(buf.AsSpan(pos * 2, n * 2));
            pos += n;
        }
        for (var i = 0; i < frames; i++)
        {
            var expected = i >= NoiseSuppressor.LatencySamples ? input[2 * (i - NoiseSuppressor.LatencySamples)] : 0f;
            Assert.True(Math.Abs(buf[2 * i] - expected) < 1e-6f, $"frame {i}: {buf[2 * i]} != {expected}");
            Assert.Equal(buf[2 * i], buf[2 * i + 1]);
        }
        Assert.Equal(20.0, NoiseSuppressor.LatencyMs);
    }

    [RnNoiseFact]
    public void NoiseSuppression_passes_through_at_unsupported_sample_rates()
    {
        // 44.1/96 kHz etc. are resampled (ResamplerTests); below 8 kHz there is nothing to resample to, so audio passes through.
        using var ns = new NoiseSuppressor();
        ns.Prepare(4000, 2);
        var buf = Sine(440, 0.3, 4410);
        var copy = (float[])buf.Clone();
        ns.Process(buf);
        Assert.False(ns.Active);
        Assert.Equal(copy, buf);
    }

    // ---------- chain ----------

    private static MicProcessingSettings AllOn() => new()
    {
        Enabled = true,
        InputGain = { GainDb = 6 },
        Gate = { ThresholdDb = -45 },
        Compressor = { Mode = CompressorMode.Simple, Amount = 70 },
    };

    private static float[] TestSignal(int frames, int seed = 1)
    {
        var rnd = new Random(seed);
        var a = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var t = i / (double)Rate;
            var env = 0.5 + 0.5 * Math.Sin(2 * Math.PI * 2 * t);
            var v = (float)(env * 0.4 * Math.Sin(2 * Math.PI * 220 * t) + (rnd.NextDouble() - 0.5) * 0.01);
            a[2 * i] = v;
            a[2 * i + 1] = v * 0.9f;
        }
        return a;
    }

    [Fact]
    public void Chain_bypass_is_bit_transparent()
    {
        using var chain = new MicChain();
        chain.Configure(MicChainConfig.From(new MicProcessingSettings { Enabled = false }));
        var buf = TestSignal(Rate);
        var copy = (float[])buf.Clone();
        for (var o = 0; o < buf.Length; o += 960) chain.Process(buf.AsSpan(o, Math.Min(960, buf.Length - o)), Rate);
        Assert.Equal(copy, buf);

        // Processing on but every stage off: also untouched.
        var allOff = new MicProcessingSettings { Enabled = true };
        allOff.InputGain.Enabled = allOff.HighPass.Enabled = allOff.NoiseSuppression.Enabled = false;
        allOff.Gate.Enabled = allOff.Compressor.Enabled = allOff.Limiter.Enabled = false;
        using var chain2 = new MicChain();
        chain2.Configure(MicChainConfig.From(allOff));
        buf = (float[])copy.Clone();
        chain2.Process(buf, Rate);
        Assert.Equal(copy, buf);
    }

    [Fact]
    public void Chain_output_does_not_depend_on_buffer_sizes()
    {
        var cfg = MicChainConfig.From(AllOn());
        float[] Run(int[] sizes)
        {
            using var chain = new MicChain();
            chain.Configure(cfg);
            var buf = TestSignal(30000);
            var pos = 0;
            for (var k = 0; pos < buf.Length / 2; k++)
            {
                var n = Math.Min(sizes[k % sizes.Length], buf.Length / 2 - pos);
                chain.Process(buf.AsSpan(pos * 2, n * 2), Rate);
                pos += n;
            }
            return buf;
        }
        var a = Run(new[] { 30000 });
        var b = Run(new[] { 1, 13, 480, 441, 1023, 7 });
        for (var i = 0; i < a.Length; i++) Assert.True(Math.Abs(a[i] - b[i]) < 1e-5f, $"sample {i}: {a[i]} vs {b[i]}");
    }

    [Fact]
    public void Chain_output_stays_below_the_limiter_ceiling_and_is_never_nan()
    {
        var s = AllOn();
        s.InputGain.GainDb = 20;
        s.Limiter.CeilingDb = -2;
        using var chain = new MicChain();
        chain.Configure(MicChainConfig.From(s));
        var buf = TestSignal(Rate);
        buf[100] = float.NaN;
        buf[2001] = float.PositiveInfinity;
        buf[3000] = 1e30f;
        for (var o = 0; o < buf.Length; o += 960) chain.Process(buf.AsSpan(o, Math.Min(960, buf.Length - o)), Rate);
        Assert.All(buf, x => Assert.True(float.IsFinite(x)));
        Assert.True(Peak(buf) <= Lin(-2) + 1e-6);

        // Tiny (denormal-range) input stays finite and is not amplified into garbage.
        var tiny = new float[2 * 4800];
        for (var i = 0; i < tiny.Length; i++) tiny[i] = 1e-39f;
        chain.Process(tiny, Rate);
        Assert.All(tiny, x => Assert.True(float.IsFinite(x) && Math.Abs(x) < 1e-3));
    }

    [Fact]
    public void Chain_switches_stages_and_bypass_without_clicks()
    {
        // A steady 200 Hz sine; the largest sample-to-sample step of a clean sine is 2*pi*f/fs*A.
        const double amp = 0.5;
        var maxStep = 2 * Math.PI * 200 / Rate * amp;
        var s = new MicProcessingSettings { Enabled = false };
        s.NoiseSuppression.Enabled = false; // keep the test independent of the native library
        s.HighPass.Enabled = false;
        s.Gate.Enabled = true;
        s.Gate.ThresholdDb = -10; // a -6 dB sine would be gated hard if the gate opened/closed instantly
        s.Gate.RangeDb = -90;
        using var chain = new MicChain();
        chain.Configure(MicChainConfig.From(s));
        var all = new List<float>();
        var frame = 0;
        void Run(int frames)
        {
            var buf = Sine(200, amp, frames, frame);
            frame += frames;
            for (var o = 0; o < buf.Length; o += 2 * 480) chain.Process(buf.AsSpan(o, Math.Min(2 * 480, buf.Length - o)), Rate);
            all.AddRange(buf);
        }
        Run(4800);
        s.Gate.ThresholdDb = -60; // open
        s.Enabled = true; // global on: fade in
        chain.Configure(MicChainConfig.From(s));
        Run(4800);
        s.InputGain.GainDb = -12; // a big gain jump: ramped
        chain.Configure(MicChainConfig.From(s));
        Run(4800);
        s.Gate.ThresholdDb = 0; s.Gate.ReleaseMs = 1; // gate slams shut: limited by the release
        s.Limiter.Enabled = false; // stage off: crossfaded
        chain.Configure(MicChainConfig.From(s));
        Run(4800);
        s.Enabled = false; // global off: fade out
        chain.Configure(MicChainConfig.From(s));
        Run(4800);
        var worst = 0.0;
        for (var i = 2; i < all.Count; i += 2) worst = Math.Max(worst, Math.Abs(all[i] - all[i - 2]));
        // Allow 3x the clean-sine step: a ramp or fade adds a little, a click (instant jump) would be far bigger.
        Assert.True(worst < maxStep * 3, $"largest step {worst:0.0000} vs clean {maxStep:0.0000}");
    }

    [Fact]
    public void Chain_meters_report_levels_gate_and_gain_reduction()
    {
        var s = AllOn();
        s.NoiseSuppression.Enabled = false;
        s.Gate.ThresholdDb = -30;
        using var chain = new MicChain();
        chain.Configure(MicChainConfig.From(s));
        var loud = Sine(1000, 0.9, Rate / 2);
        chain.Process(loud, Rate);
        var m = chain.TakeMeters();
        Assert.True(m.Active);
        Assert.True(m.GateOpen);
        Assert.True(m.Input > 0.9f); // +6 dB input gain
        Assert.True(m.CompressorReductionDb > 3);
        Assert.Null(m.VoiceProbability);

        chain.Process(Sine(1000, 0.001, Rate), Rate); // -60 dB: gate closes (hold 100 ms, release 150 ms)
        m = chain.TakeMeters();
        Assert.False(m.GateOpen);
        Assert.True(m.GateReductionDb > 40);
    }

    [Fact]
    public void Chain_does_not_allocate_while_processing()
    {
        var s = AllOn();
        using var chain = new MicChain();
        chain.Configure(MicChainConfig.From(s));
        var buf = TestSignal(480);
        var cfg1 = MicChainConfig.From(s);
        var cfg2 = MicChainConfig.From(new MicProcessingSettings { Enabled = true, Compressor = { Amount = 10 } });
        void Sequence()
        {
            chain.Configure(cfg1);
            for (var i = 0; i < 500; i++)
            {
                if (i == 250) chain.Configure(cfg2); // a live parameter change is allocation-free on the audio thread too
                chain.Process(buf, Rate);
            }
        }
        // Both configs were created before measuring; Configure and Process must not allocate. Warm-up run (JIT, first-time
        // setup), then the measured run, on one dedicated thread.
        Assert.Equal(0, Allocation.Measure(Sequence));
    }
}
