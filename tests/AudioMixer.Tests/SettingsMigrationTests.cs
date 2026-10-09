using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;

namespace AudioMixer.Tests;

/// <summary>
/// Settings version 2 covers both per-channel EQ and mic processing. Every earlier shape must load into it without losing data:
/// plain v1, the v1 + eq shape the EQ build wrote, and the v2-without-eq shape the mic-processing build wrote.
/// </summary>
public class SettingsMigrationTests
{
    private static void AssertFlatEqEverywhere(MixerSettings s)
    {
        foreach (var c in Channels.AppChannels)
        {
            Assert.Equal(EqPreset.FlatId, s.ChannelEq(c).PresetId);
            Assert.True(s.ChannelEq(c).Values.ValueEquals(EqValues.Flat()));
        }
        Assert.False(s.Eq!.ContainsKey(ChannelId.Mic));
    }

    private static void AssertDefaultProcessingOff(MixerSettings s)
    {
        var p = s.Mic.Processing;
        Assert.False(p.Enabled);
        Assert.Equal(80, p.HighPass.FrequencyHz);
        Assert.Equal(-1, p.Limiter.CeilingDb);
    }

    [Fact]
    public void Plain_v1_gets_flat_eq_and_processing_off()
    {
        var s = SettingsStore.Deserialize("""
            { "version": 1, "eq": null, "mic": { "main": { "volume": 70, "muted": false } } }
            """);
        Assert.Equal(2, s.Version);
        Assert.Equal(70, s.Mic.Main.Volume);
        AssertFlatEqEverywhere(s);
        AssertDefaultProcessingOff(s);
    }

    [Fact]
    public void V1_with_eq_from_the_eq_build_keeps_its_eq_and_gets_processing_off()
    {
        var s = SettingsStore.Deserialize("""
            { "version": 1,
              "eq": { "Chat": { "presetId": null, "values": { "trebleBoost": 4, "preamp": -3 } } },
              "mic": { "main": { "volume": 90, "muted": false } } }
            """);
        Assert.Equal(2, s.Version);
        var chat = s.ChannelEq(ChannelId.Chat);
        Assert.Null(chat.PresetId);
        Assert.Equal(4, chat.Values.TrebleBoost);
        Assert.Equal(-3, chat.Values.Preamp);
        Assert.Equal(EqPreset.FlatId, s.ChannelEq(ChannelId.Game).PresetId); // channels it did not have get the flat EQ
        AssertDefaultProcessingOff(s);
    }

    [Fact]
    public void V2_without_eq_from_the_mic_build_keeps_processing_and_gets_flat_eq()
    {
        var s = SettingsStore.Deserialize("""
            { "version": 2, "mic": { "processing": { "enabled": true, "gate": { "thresholdDb": -42 } } } }
            """);
        Assert.Equal(2, s.Version);
        Assert.True(s.Mic.Processing.Enabled);
        Assert.Equal(-42, s.Mic.Processing.Gate.ThresholdDb);
        AssertFlatEqEverywhere(s);
    }

    [Fact]
    public void Merged_v2_round_trips_both_features()
    {
        var s = new MixerSettings();
        s.Normalize();
        s.ChannelEq(ChannelId.Media).Values.BassBoost = 5;
        s.ChannelEq(ChannelId.Media).PresetId = null;
        s.Mic.Processing.Enabled = true;
        s.Mic.Processing.Compressor.Ratio = 4;
        var json = SettingsStore.Serialize(s);
        var back = SettingsStore.Deserialize(json);
        Assert.Equal(json, SettingsStore.Serialize(back));
        Assert.Equal(5, back.ChannelEq(ChannelId.Media).Values.BassBoost);
        Assert.True(back.Mic.Processing.Enabled);
        Assert.Equal(4, back.Mic.Processing.Compressor.Ratio);
    }
}
