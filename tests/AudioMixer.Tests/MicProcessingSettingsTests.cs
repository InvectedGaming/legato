using AudioMixer.Engine.Dsp.Mic;
using AudioMixer.Engine.Settings;

namespace AudioMixer.Tests;

public class MicProcessingSettingsTests
{
    [Fact]
    public void Version_1_file_without_processing_gets_defaults_with_processing_off()
    {
        const string v1 = """
            { "version": 1, "mic": { "inputDeviceName": "Microphone (3- HyperX SoloCast)", "main": { "volume": 80, "muted": false } } }
            """;
        var s = SettingsStore.Deserialize(v1);
        Assert.Equal(MixerSettings.CurrentVersion, s.Version);
        Assert.Equal(3, s.Version);
        Assert.Equal(80, s.Mic.Main.Volume);
        var p = s.Mic.Processing;
        Assert.False(p.Enabled); // the mic sounds exactly as before until the user turns processing on
        Assert.True(p.HighPass.Enabled && p.NoiseSuppression.Enabled && p.Gate.Enabled && p.Compressor.Enabled && p.Limiter.Enabled);
        Assert.Equal(80, p.HighPass.FrequencyHz);
        Assert.Equal(CompressorMode.Simple, p.Compressor.Mode);
        Assert.Equal(-1, p.Limiter.CeilingDb);
    }

    [Fact]
    public void Partial_and_out_of_range_processing_sections_are_filled_and_clamped()
    {
        const string json = """
            { "version": 2, "mic": { "processing": { "enabled": true, "gate": { "thresholdDb": -500, "holdMs": 99999 },
              "compressor": { "ratio": 0.2, "mode": "Manual" }, "limiter": null, "highPass": { "frequencyHz": 5000 } } } }
            """;
        var p = SettingsStore.Deserialize(json).Mic.Processing;
        Assert.True(p.Enabled);
        Assert.Equal(-90, p.Gate.ThresholdDb);
        Assert.Equal(2000, p.Gate.HoldMs);
        Assert.Equal(1, p.Compressor.Ratio);
        Assert.Equal(CompressorMode.Manual, p.Compressor.Mode);
        Assert.Equal(300, p.HighPass.FrequencyHz);
        Assert.NotNull(p.Limiter);
        Assert.Equal(-1, p.Limiter.CeilingDb);
        Assert.NotNull(p.NoiseSuppression);
    }

    [Fact]
    public void Processing_round_trips_and_builds_the_chain_config()
    {
        var s = new MixerSettings();
        s.Normalize();
        s.Mic.Processing.Enabled = true;
        s.Mic.Processing.Gate.ThresholdDb = -42;
        s.Mic.Processing.Compressor.Mode = CompressorMode.Manual;
        s.Mic.Processing.Compressor.Ratio = 5;
        var r = SettingsStore.Deserialize(SettingsStore.Serialize(s));
        Assert.Equal(SettingsStore.Serialize(s), SettingsStore.Serialize(r));
        var cfg = MicChainConfig.From(r.Mic.Processing);
        Assert.True(cfg.Enabled);
        Assert.Equal(-42, cfg.GateThresholdDb);
        Assert.Equal(5, cfg.Compressor.Ratio);

        // Simple mode derives every compressor parameter from the amount.
        r.Mic.Processing.Compressor.Mode = CompressorMode.Simple;
        r.Mic.Processing.Compressor.Amount = 100;
        Assert.Equal(CompressorParams.FromAmount(100), MicChainConfig.From(r.Mic.Processing).Compressor);
    }
}
