using AudioMixer.Engine;
using AudioMixer.Engine.Backends;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Dsp.Mic;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;
using AudioMixer.Tests.Api;
using Microsoft.Extensions.Logging.Abstractions;

namespace AudioMixer.Tests;

/// <summary>The mic EQ stage (placement in the chain), mic/channel preset categories and the Sonar mic import.</summary>
public class MicEqTests : IDisposable
{
    private const int Rate = 48000;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "audiomixer-tests", "miceq-" + Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private MixerService Service(IAudioEngine? engine = null) =>
        new(new SettingsStore(Path.Combine(_dir, "settings.json")), new FakeEndpoints(), new VacBackend(), new FakeSessions(), new FakePolicy(),
            NullLogger.Instance, (_, _) => engine ?? new FakeEngine()) { SonarSource = new FixtureSonarSource() };

    private static EqValues MicEq(Action<EqValues> edit)
    {
        var v = EqValues.Flat(EqPresetCategory.Mic);
        edit(v);
        v.Normalize(EqPresetCategory.Mic);
        return v;
    }

    /// <summary>Processing on, every stage off: only what the test turns on runs.</summary>
    private static MicProcessingSettings AllStagesOff()
    {
        var s = new MicProcessingSettings { Enabled = true };
        s.InputGain.Enabled = s.HighPass.Enabled = s.NoiseSuppression.Enabled = false;
        s.Gate.Enabled = s.Compressor.Enabled = s.Limiter.Enabled = false;
        return s;
    }

    private static float[] Sine(double freq, double amplitude, int frames)
    {
        var a = new float[frames * 2];
        for (var i = 0; i < frames; i++) a[2 * i] = a[2 * i + 1] = (float)(amplitude * Math.Sin(2 * Math.PI * freq * i / Rate));
        return a;
    }

    private static double Rms(ReadOnlySpan<float> s)
    {
        double e = 0;
        foreach (var x in s) e += x * (double)x;
        return Math.Sqrt(e / Math.Max(1, s.Length));
    }

    // ---------- placement in the chain ----------

    [Fact]
    public void Chain_order_puts_the_eq_after_the_gate_and_before_the_compressor()
    {
        Assert.Equal(new[] { "inputGain", "highPass", "noiseSuppression", "gate", "eq", "compressor", "limiter" }, MicChain.Order);
    }

    [Fact]
    public void Impulse_through_the_chain_with_only_the_eq_matches_the_eq_processor_alone()
    {
        var eq = MicEq(v =>
        {
            v.Preamp = -3;
            v.BassBoost = 4;
            v.VoiceClarity = 5;
            v.Bands[0].Type = EqFilterType.HighPass;
            v.Bands[0].Frequency = 90;
            v.Bands[0].Q = 0.7071;
            v.Bands[4].Gain = -6;
            v.Bands[7].Gain = 8;
        });
        const int frames = 4096;
        var impulse = new float[frames * 2];
        impulse[0] = impulse[1] = 1f;

        using var chain = new MicChain();
        chain.Configure(MicChainConfig.From(AllStagesOff(), eq));
        var viaChain = (float[])impulse.Clone();
        for (var o = 0; o < viaChain.Length; o += 2 * 480) chain.Process(viaChain.AsSpan(o, Math.Min(2 * 480, viaChain.Length - o)), Rate);

        var alone = new EqProcessor();
        alone.Prepare(Rate, 2);
        alone.SetValues(eq);
        var direct = (float[])impulse.Clone();
        for (var o = 0; o < direct.Length; o += 2 * 480) alone.Process(direct.AsSpan(o, Math.Min(2 * 480, direct.Length - o)));

        for (var i = 0; i < direct.Length; i++) Assert.True(Math.Abs(direct[i] - viaChain[i]) < 1e-7f, $"sample {i}: {viaChain[i]} vs {direct[i]}");
        Assert.True(Math.Abs(direct[0]) > 0.01); // the EQ really did something
        Assert.NotEqual(impulse[200], direct[200]);
    }

    [Fact]
    public void Flat_mic_eq_is_bit_transparent_in_the_chain()
    {
        using var chain = new MicChain();
        chain.Configure(MicChainConfig.From(AllStagesOff(), EqValues.Flat(EqPresetCategory.Mic)));
        var buf = Sine(440, 0.5, Rate / 4);
        var copy = (float[])buf.Clone();
        chain.Process(buf, Rate);
        Assert.Equal(copy, buf);
    }

    [Fact]
    public void Eq_runs_after_the_gate()
    {
        // -60 dBFS tone, gate at -50 dBFS (closed, -90 dB range), EQ +12 dB preamp. EQ before the gate would lift the tone to
        // -48 dBFS and open the gate; after the gate, the gate stays closed and the output stays near silence.
        var s = AllStagesOff();
        s.Gate.Enabled = true;
        s.Gate.ThresholdDb = -50;
        s.Gate.RangeDb = -90;
        s.Gate.HoldMs = 0;
        s.Gate.ReleaseMs = 5; // the gate starts open (gain 1) and closes fast
        using var chain = new MicChain();
        chain.Configure(MicChainConfig.From(s, MicEq(v => v.Preamp = 12)));
        var buf = Sine(1000, Math.Pow(10, -60 / 20.0), Rate);
        chain.Process(buf, Rate);
        var tail = buf.AsSpan(buf.Length / 2);
        var db = 20 * Math.Log10(Rms(tail) + 1e-12);
        Assert.True(db < -100, $"tail at {db:0.0} dBFS: the gate opened, so the EQ ran before it");
    }

    [Fact]
    public void Eq_runs_before_the_compressor()
    {
        // -6 dBFS tone, EQ -12 dB preamp, hard compressor at -12 dBFS. With the EQ first the compressor sees -18 dBFS (no
        // reduction); with the EQ after it, the compressor would reduce by several dB.
        var s = AllStagesOff();
        s.Compressor.Enabled = true;
        s.Compressor.Mode = CompressorMode.Manual;
        s.Compressor.ThresholdDb = -12;
        s.Compressor.Ratio = 20;
        s.Compressor.KneeDb = 0;
        s.Compressor.AttackMs = 1;
        using var chain = new MicChain();
        chain.Configure(MicChainConfig.From(s, MicEq(v => v.Preamp = -12)));
        var buf = Sine(1000, Math.Pow(10, -6 / 20.0), Rate / 2);
        chain.Process(buf, Rate);
        var m = chain.TakeMeters();
        Assert.True(m.CompressorReductionDb < 0.5, $"compressor reduced {m.CompressorReductionDb} dB: the EQ ran after it");
    }

    [Fact]
    public void Eq_limiter_flag_is_ignored_in_the_chain()
    {
        // A config built with the EQ limiter on still does not limit (the chain's limiter is the only one).
        var hot = EqValues.Flat();
        hot.Preamp = 12; // Limiter = true (channel default)
        using var chain = new MicChain();
        chain.Configure(MicChainConfig.From(AllStagesOff(), hot));
        var buf = Sine(1000, 0.5, Rate / 4);
        chain.Process(buf, Rate);
        var peak = buf.Max(Math.Abs);
        Assert.True(peak > 1.5f, $"peak {peak}: the EQ limiter ran");
    }

    [Fact]
    public void Eq_switch_and_value_changes_do_not_click_or_allocate()
    {
        using var chain = new MicChain();
        var s = AllStagesOff();
        var a = MicEq(v => v.Bands[5].Gain = 9);
        var b = MicEq(v => v.Bands[5].Gain = -9);
        var off = MicEq(v => { v.Bands[5].Gain = -9; v.Enabled = false; });
        var cfgA = MicChainConfig.From(s, a);
        var cfgB = MicChainConfig.From(s, b);
        var cfgOff = MicChainConfig.From(s, off);
        var buf = Sine(1000, 0.25, 480);
        var work = new float[buf.Length];
        float maxStep = 0, last = 0;
        void Sequence()
        {
            for (var i = 0; i < 300; i++)
            {
                if (i == 0) chain.Configure(cfgA);
                if (i == 100) chain.Configure(cfgB);
                if (i == 200) chain.Configure(cfgOff);
                buf.CopyTo(work, 0);
                chain.Process(work, Rate);
                for (var k = 0; k < work.Length; k += 2)
                {
                    maxStep = Math.Max(maxStep, Math.Abs(work[k] - last));
                    last = work[k];
                }
            }
        }
        Sequence(); // warm up: JIT and first-time paths (crossfades) run once
        var before = GC.GetAllocatedBytesForCurrentThread();
        Sequence(); // off -> on again, then two more changes
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        // A 1 kHz sine at <= 0.71 peak moves at most ~0.093 per sample at 48 kHz; a click would be a much larger jump.
        Assert.True(maxStep < 0.12f, $"max step {maxStep}");
    }

    // ---------- service: categories, push to the chain ----------

    [Fact]
    public void Mic_eq_defaults_to_mic_flat_and_reaches_the_mic_chain()
    {
        var engine = new FakeEngine();
        using var svc = Service(engine);
        var mic = svc.GetEq(ChannelId.Mic);
        Assert.Equal(EqPreset.MicFlatId, mic.PresetId);
        Assert.Equal("Flat", mic.PresetName);
        Assert.True(mic.Values.Enabled);
        Assert.False(mic.Values.Limiter);
        Assert.NotNull(engine.MicConfig!.Eq);
        Assert.True(engine.MicConfig.EqEnabled);

        svc.ApplyPreset(ChannelId.Mic, "mic-broadcast");
        var pushed = engine.MicConfig!.Eq!;
        Assert.True(pushed.ValueEquals(BuiltInPresets.Find("mic-broadcast")!.Values));
        Assert.False(pushed.Limiter);

        // A processing change keeps the same EQ snapshot, so the chain does not re-crossfade its EQ.
        svc.UpdateMicProcessing(p => p.Enabled = true);
        Assert.Same(pushed, engine.MicConfig!.Eq);
        svc.UpdateEq(ChannelId.Mic, v => v.Enabled = false);
        Assert.False(engine.MicConfig!.EqEnabled);
    }

    [Fact]
    public void Mic_and_channel_presets_are_separate_categories()
    {
        using var svc = Service();
        // Built-ins: mic presets are channel mic, category mic, without the EQ limiter.
        var mics = svc.GetPresets().Where(p => p.Category == EqPresetCategory.Mic).ToList();
        Assert.Equal(new[] { "mic-flat", "mic-broadcast", "mic-warm", "mic-clarity" }, mics.Select(p => p.Id));
        Assert.All(mics, p => Assert.Equal(ChannelId.Mic, p.Channel));
        Assert.All(mics, p => Assert.False(p.Values.Limiter));
        Assert.Contains(mics, p => p.Name == "Broadcast");

        Assert.Throws<InvalidOperationException>(() => svc.ApplyPreset(ChannelId.Mic, "footsteps"));
        Assert.Throws<InvalidOperationException>(() => svc.ApplyPreset(ChannelId.Mic, EqPreset.FlatId));
        Assert.Throws<InvalidOperationException>(() => svc.ApplyPreset(ChannelId.Game, "mic-broadcast"));
        Assert.Equal("mic-warm", svc.ApplyPreset(ChannelId.Mic, "mic-warm").PresetId);
        Assert.Equal("bright", svc.ApplyPreset(ChannelId.Chat, "bright").PresetId);

        // Saving the mic EQ makes a mic preset; a game hint with fromChannel mic is rejected.
        var saved = svc.CreatePreset("My voice", null, null, ChannelId.Mic);
        Assert.Equal(EqPresetCategory.Mic, saved.Category);
        Assert.Equal(ChannelId.Mic, saved.Channel);
        Assert.Equal(saved.Id, svc.GetEq(ChannelId.Mic).PresetId);
        Assert.Throws<ArgumentException>(() => svc.CreatePreset("x", ChannelId.Game, null, ChannelId.Mic));
        Assert.Throws<ArgumentException>(() => svc.CreatePreset("x", ChannelId.Mic, null, ChannelId.Chat));

        // Values given for a mic preset lose the EQ limiter.
        var withValues = svc.CreatePreset("Hot", ChannelId.Mic, EqValues.Flat(), null);
        Assert.False(withValues.Values.Limiter);

        // The category never changes.
        Assert.Throws<ArgumentException>(() => svc.UpdatePreset(saved.Id, null, true, null, null));
        Assert.Throws<ArgumentException>(() => svc.UpdatePreset(saved.Id, null, true, ChannelId.Aux, null));
        var chanPreset = svc.CreatePreset("Chan", ChannelId.Game, EqValues.Flat(), null);
        Assert.Throws<ArgumentException>(() => svc.UpdatePreset(chanPreset.Id, null, true, ChannelId.Mic, null));
        Assert.Equal(ChannelId.Media, svc.UpdatePreset(chanPreset.Id, null, true, ChannelId.Media, null).Channel);
        Assert.Throws<InvalidOperationException>(() => svc.ApplyPreset(ChannelId.Mic, chanPreset.Id));
        Assert.Throws<InvalidOperationException>(() => svc.ApplyPreset(ChannelId.Game, saved.Id));
    }

    [Fact]
    public void Mic_presets_persist_with_their_category()
    {
        string id;
        using (var svc = Service())
            id = svc.CreatePreset("Persisted mic", ChannelId.Mic, MicEq(v => v.TrebleBoost = 3), null).Id;
        using var again = Service();
        var p = again.GetPreset(id);
        Assert.Equal(EqPresetCategory.Mic, p.Category);
        Assert.Equal(3, p.Values.TrebleBoost);
        Assert.False(p.Values.Limiter);
    }

    // ---------- Sonar mic import (fixture JSON, never the real database) ----------

    [Fact]
    public void Sonar_mic_config_maps_the_eq_and_reports_mic_only_fields_as_ignored()
    {
        var mic = FixtureSonarSource.Rows().Single(r => r.Role == 3);
        var m = SonarImport.Map(mic.Data, EqPresetCategory.Mic);
        var v = m.Values;
        Assert.True(v.Enabled);
        Assert.False(v.Limiter); // the mic chain has its own limiter
        Assert.Equal(0, v.Preamp);
        Assert.Equal((EqFilterType.HighPass, 90.0), (v.Bands[0].Type, v.Bands[0].Frequency));
        Assert.Equal((EqFilterType.LowShelf, 200.0, 2.5), (v.Bands[1].Type, v.Bands[1].Frequency, v.Bands[1].Gain));
        Assert.Equal((EqFilterType.Peaking, 350.0, -3.0, 1.2), (v.Bands[3].Type, v.Bands[3].Frequency, v.Bands[3].Gain, v.Bands[3].Q));
        Assert.Equal((4000.0, 3.0), (v.Bands[7].Frequency, v.Bands[7].Gain));
        Assert.False(v.Bands[9].Enabled);
        Assert.Equal(12, v.Bands[9].Gain); // 14 dB clamped
        Assert.Contains(m.Warnings, w => w.Contains("filter10.gain"));
        foreach (var f in new[] { "noiseReductionState", "volumeStabilizerState", "noiseGateState", "automaticNoiseGateState",
                     "impactNoiseReductionState", "noiseCancelingState", "acousticEchoCancelingState" })
            Assert.Contains(f, m.IgnoredFields);
        Assert.DoesNotContain("parametricEQ", m.IgnoredFields);
        Assert.DoesNotContain("globalEnableState", m.IgnoredFields);
    }

    [Fact]
    public void Sonar_import_turns_mic_configs_into_mic_presets()
    {
        using var svc = Service();
        var r = svc.ImportSonar(includeBuiltIn: false);
        var item = Assert.Single(r.Imported, i => i.Preset.Category == EqPresetCategory.Mic);
        Assert.Equal("Sonar Mic: Custom", item.Preset.Name);
        Assert.Equal(ChannelId.Mic, item.Preset.Channel);
        Assert.Contains("noiseCancelingState", item.IgnoredFields);
        Assert.Equal(item.Preset.Id, svc.ApplyPreset(ChannelId.Mic, item.Preset.Id).PresetId);
        Assert.Throws<InvalidOperationException>(() => svc.ApplyPreset(ChannelId.Chat, item.Preset.Id));
        var again = svc.ImportSonar(includeBuiltIn: false);
        Assert.True(Assert.Single(again.Imported, i => i.Preset.Category == EqPresetCategory.Mic).Replaced);
    }
}
