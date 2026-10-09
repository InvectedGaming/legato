using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;

namespace AudioMixer.Tests;

/// <summary>
/// Settings version 4 covers per-channel EQ, mic processing, the mic EQ and the Windows device names (rename helper). Version 3 was
/// written by two separate builds (rename: device names, no mic EQ; mic EQ: mic EQ, no device names), so migration goes by the
/// fields present. Every earlier shape must load into version 4 without losing data: plain v1, the v1 + eq shape the EQ build
/// wrote, the v2-without-eq shape the mic-processing build wrote, the v1 + windowsDeviceNames shape the rename build wrote, merged
/// v2 (eq for the app channels, no mic EQ, no device names), rename v3 and mic EQ v3.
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
        Assert.Equal(MixerSettings.CurrentVersion, s.Version);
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
        Assert.Equal(MixerSettings.CurrentVersion, s.Version);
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
        Assert.Equal(MixerSettings.CurrentVersion, s.Version);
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
        Assert.Equal(MixerSettings.CurrentVersion, s.Version);
        Assert.Equal("footsteps", s.ChannelEq(ChannelId.Game).PresetId);
        Assert.Equal(3, s.ChannelEq(ChannelId.Game).Values.BassBoost);
        Assert.Equal(5, s.ChannelEq(ChannelId.Chat).Values.VoiceClarity);
        Assert.True(s.Mic.Processing.Enabled);
        Assert.Equal(70, s.Mic.Processing.Compressor.Amount);
        AssertMicFlatEq(s);
        // Written back as v4, with the mic EQ in the eq section.
        var json = SettingsStore.Serialize(s);
        Assert.Contains("\"version\": 4", json);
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
    public void Mic_eq_fields_round_trip()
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

    [Fact]
    public void Current_version_is_4()
    {
        Assert.Equal(4, MixerSettings.CurrentVersion);
        Assert.Equal(4, new MixerSettings().Version);
    }

    [Fact]
    public void Merged_v2_without_device_names_keeps_eq_and_processing_and_gets_rename_defaults()
    {
        var s = SettingsStore.Deserialize("""
            { "version": 2,
              "eq": { "Game": { "presetId": null, "values": { "bassBoost": 6 } } },
              "mic": { "processing": { "enabled": true, "gate": { "thresholdDb": -40 } } } }
            """);
        Assert.Equal(MixerSettings.CurrentVersion, s.Version);
        Assert.Equal(6, s.ChannelEq(ChannelId.Game).Values.BassBoost);
        Assert.True(s.Mic.Processing.Enabled);
        Assert.Equal(-40, s.Mic.Processing.Gate.ThresholdDb);
        Assert.Empty(s.WindowsDeviceNames);
        Assert.True(s.ReapplyDeviceNames);
    }

    [Fact]
    public void V1_from_the_rename_build_keeps_device_names_and_gets_flat_eq_and_processing_off()
    {
        var s = SettingsStore.Deserialize("""
            { "version": 1, "eq": null,
              "windowsDeviceNames": { "1": " Games ", "2": "Voice", "99": "Out of range", "3": "Line 3" },
              "reapplyDeviceNames": false }
            """);
        Assert.Equal(MixerSettings.CurrentVersion, s.Version);
        Assert.Equal("Games", s.WindowsDeviceNames[1]);
        Assert.Equal("Voice", s.WindowsDeviceNames[2]);
        Assert.False(s.WindowsDeviceNames.ContainsKey(99)); // line out of range
        Assert.False(s.WindowsDeviceNames.ContainsKey(3));  // a driver label is not a name the app applied
        Assert.False(s.ReapplyDeviceNames);
        AssertFlatEqEverywhere(s);
        AssertDefaultProcessingOff(s);
    }

    [Fact]
    public void V4_round_trips_all_features()
    {
        var s = new MixerSettings();
        s.Normalize();
        s.ChannelEq(ChannelId.Chat).Values.TrebleBoost = 3;
        s.ChannelEq(ChannelId.Chat).PresetId = null;
        s.ChannelEq(ChannelId.Mic).Values.Bands[2].Gain = -2;
        s.ChannelEq(ChannelId.Mic).PresetId = "mic-broadcast";
        s.Mic.Processing.Enabled = true;
        s.WindowsDeviceNames[1] = "Games";
        s.ReapplyDeviceNames = false;
        var json = SettingsStore.Serialize(s);
        var back = SettingsStore.Deserialize(json);
        Assert.Equal(json, SettingsStore.Serialize(back));
        Assert.Equal(3, back.ChannelEq(ChannelId.Chat).Values.TrebleBoost);
        Assert.True(back.Mic.Processing.Enabled);
        Assert.Equal("Games", back.WindowsDeviceNames[1]);
        Assert.False(back.ReapplyDeviceNames);
        Assert.Equal(-2, back.ChannelEq(ChannelId.Mic).Values.Bands[2].Gain);
        Assert.Equal("mic-broadcast", back.ChannelEq(ChannelId.Mic).PresetId);
        Assert.Contains("\"version\": 4", json);
    }

    [Fact]
    public void Rename_v3_keeps_device_names_and_gets_the_mic_flat_eq()
    {
        // Version 3 as the rename build wrote it: app-channel eq, processing and device names, but no mic EQ.
        var s = SettingsStore.Deserialize("""
            { "version": 3,
              "eq": { "Game": { "presetId": null, "values": { "bassBoost": 4 } } },
              "mic": { "processing": { "enabled": true, "gate": { "thresholdDb": -38 } } },
              "windowsDeviceNames": { "1": "Games", "2": "Voice" },
              "reapplyDeviceNames": false }
            """);
        Assert.Equal(4, s.Version);
        Assert.Equal(4, s.ChannelEq(ChannelId.Game).Values.BassBoost);
        Assert.True(s.Mic.Processing.Enabled);
        Assert.Equal(-38, s.Mic.Processing.Gate.ThresholdDb);
        Assert.Equal("Games", s.WindowsDeviceNames[1]);
        Assert.Equal("Voice", s.WindowsDeviceNames[2]);
        Assert.False(s.ReapplyDeviceNames);
        AssertMicFlatEq(s);
    }

    [Fact]
    public void Mic_eq_v3_keeps_the_mic_eq_and_gets_rename_defaults()
    {
        // Version 3 as the mic EQ build wrote it: eq including the mic, processing, but no device names.
        var s = SettingsStore.Deserialize("""
            { "version": 3,
              "eq": { "Chat": { "presetId": null, "values": { "voiceClarity": 2 } },
                      "Mic": { "presetId": null, "values": { "trebleBoost": 3 } } },
              "mic": { "processing": { "enabled": true, "compressor": { "amount": 60 } } } }
            """);
        Assert.Equal(4, s.Version);
        Assert.Equal(2, s.ChannelEq(ChannelId.Chat).Values.VoiceClarity);
        var mic = s.ChannelEq(ChannelId.Mic);
        Assert.Null(mic.PresetId);
        Assert.Equal(3, mic.Values.TrebleBoost);
        Assert.False(mic.Values.Limiter);
        Assert.True(s.Mic.Processing.Enabled);
        Assert.Equal(60, s.Mic.Processing.Compressor.Amount);
        Assert.Empty(s.WindowsDeviceNames);
        Assert.True(s.ReapplyDeviceNames);
        Assert.Equal(EqPreset.FlatId, s.ChannelEq(ChannelId.Game).PresetId);
    }

    [Fact]
    public void V1_from_the_rename_build_gets_the_mic_flat_eq_too()
    {
        var s = SettingsStore.Deserialize("""
            { "version": 1, "windowsDeviceNames": { "4": "Music" } }
            """);
        Assert.Equal(4, s.Version);
        Assert.Equal("Music", s.WindowsDeviceNames[4]);
        AssertMicFlatEq(s);
    }

    [Fact]
    public void Merged_v2_gets_the_mic_flat_eq_and_rename_defaults()
    {
        var s = SettingsStore.Deserialize("""
            { "version": 2, "eq": { "Media": { "presetId": null, "values": { "bassBoost": 2 } } } }
            """);
        Assert.Equal(4, s.Version);
        Assert.Equal(2, s.ChannelEq(ChannelId.Media).Values.BassBoost);
        AssertMicFlatEq(s);
        Assert.Empty(s.WindowsDeviceNames);
        Assert.True(s.ReapplyDeviceNames);
    }
}
