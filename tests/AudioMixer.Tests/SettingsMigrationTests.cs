using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;

namespace AudioMixer.Tests;

/// <summary>
/// Settings version 3 covers per-channel EQ, mic processing and the mic EQ. Every earlier shape must load into it without losing
/// data: plain v1, the v1 + eq shape the EQ build wrote, the v2-without-eq shape the mic-processing build wrote, and merged v2
/// (eq for the app channels, no mic EQ).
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
        AssertMicFlatEq(s);
    }

    /// <summary>The mic EQ a migrated file gets: on, mic Flat preset, no EQ limiter (transparent, so the mic sounds as before).</summary>
    private static void AssertMicFlatEq(MixerSettings s)
    {
        Assert.True(s.Eq!.ContainsKey(ChannelId.Mic));
        var mic = s.ChannelEq(ChannelId.Mic);
        Assert.Equal(EqPreset.MicFlatId, mic.PresetId);
        Assert.True(mic.Values.Enabled);
        Assert.False(mic.Values.Limiter);
        Assert.True(mic.Values.ValueEquals(EqValues.Flat(EqPresetCategory.Mic)));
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
        Assert.Equal(3, s.Version);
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
        Assert.Equal(3, s.Version);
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
        Assert.Equal(3, s.Version);
        Assert.True(s.Mic.Processing.Enabled);
        Assert.Equal(-42, s.Mic.Processing.Gate.ThresholdDb);
        AssertFlatEqEverywhere(s);
    }

    [Fact]
    public void Merged_v2_keeps_channel_eq_and_processing_and_gets_the_mic_flat_eq()
    {
        var s = SettingsStore.Deserialize("""
            { "version": 2,
              "eq": { "Game": { "presetId": "footsteps", "values": { "bassBoost": 3 } },
                      "Chat": { "presetId": null, "values": { "voiceClarity": 5 } } },
              "mic": { "processing": { "enabled": true, "compressor": { "amount": 70 } } } }
            """);
        Assert.Equal(3, s.Version);
        Assert.Equal(MixerSettings.CurrentVersion, s.Version);
        Assert.Equal("footsteps", s.ChannelEq(ChannelId.Game).PresetId);
        Assert.Equal(3, s.ChannelEq(ChannelId.Game).Values.BassBoost);
        Assert.Equal(5, s.ChannelEq(ChannelId.Chat).Values.VoiceClarity);
        Assert.True(s.Mic.Processing.Enabled);
        Assert.Equal(70, s.Mic.Processing.Compressor.Amount);
        AssertMicFlatEq(s);
        // Written back as v3, with the mic EQ in the eq section.
        var json = SettingsStore.Serialize(s);
        Assert.Contains("\"version\": 3", json);
        Assert.Contains("\"Mic\"", json);
        Assert.Contains("\"mic-flat\"", json);
    }

    [Fact]
    public void Mic_eq_with_the_limiter_on_is_normalized_off()
    {
        // A hand-edited file cannot turn the EQ limiter on for the mic: the mic chain ends in its own limiter.
        var s = SettingsStore.Deserialize("""
            { "version": 3, "eq": { "Mic": { "presetId": null, "values": { "limiter": true, "trebleBoost": 2 } } } }
            """);
        var mic = s.ChannelEq(ChannelId.Mic);
        Assert.False(mic.Values.Limiter);
        Assert.Equal(2, mic.Values.TrebleBoost);
        Assert.Null(mic.PresetId);
        Assert.True(s.ChannelEq(ChannelId.Game).Values.Limiter); // channel EQs keep theirs
    }

    [Fact]
    public void Merged_v3_round_trips_all_features()
    {
        var s = new MixerSettings();
        s.Normalize();
        s.ChannelEq(ChannelId.Mic).Values.Bands[7].Gain = 3;
        s.ChannelEq(ChannelId.Mic).PresetId = "mic-broadcast";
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
        Assert.Equal(3, back.ChannelEq(ChannelId.Mic).Values.Bands[7].Gain);
        Assert.Equal("mic-broadcast", back.ChannelEq(ChannelId.Mic).PresetId);
    }
}
