using AudioMixer.Engine;
using AudioMixer.Engine.Backends;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;
using AudioMixer.Tests.Api;
using Microsoft.Extensions.Logging.Abstractions;

namespace AudioMixer.Tests;

/// <summary>EQ persistence, presets (store + MixerService), the engine hand-off and the Sonar mapping.</summary>
public class EqSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "audiomixer-tests", "eq-" + Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private sealed class RecordingEngine : NullAudioEngine, IAudioEngine
    {
        public readonly List<(ChannelId channel, EqValues values)> Calls = new();
        void IAudioEngine.SetChannelEq(ChannelId channel, EqValues values) => Calls.Add((channel, values));
    }

    private MixerService Service(RecordingEngine? engine = null) =>
        new(new SettingsStore(SettingsPath), new FakeEndpoints(), new VacBackend(), new FakeSessions(), new FakePolicy(),
            NullLogger.Instance, (_, _) => engine ?? new RecordingEngine()) { SonarSource = new FixtureSonarSource() };

    [Fact]
    public void Old_settings_without_eq_get_flat_eq_on_every_channel()
    {
        var s = SettingsStore.Deserialize("""{ "version": 1, "eq": null }""");
        foreach (var c in Channels.AppChannels)
        {
            Assert.Equal(EqPreset.FlatId, s.ChannelEq(c).PresetId);
            Assert.True(s.ChannelEq(c).Values.ValueEquals(EqValues.Flat()));
        }
        Assert.Equal(EqPreset.MicFlatId, s.ChannelEq(ChannelId.Mic).PresetId);
        Assert.True(s.ChannelEq(ChannelId.Mic).Values.ValueEquals(EqValues.Flat(EqPresetCategory.Mic)));
    }

    [Fact]
    public void Eq_round_trips_through_the_settings_document()
    {
        var s = new MixerSettings();
        s.Normalize();
        s.ChannelEq(ChannelId.Chat).Values.Bands[3] = new EqBandSettings { Type = EqFilterType.Notch, Frequency = 60, Q = 8, Enabled = true };
        s.ChannelEq(ChannelId.Chat).Values.TrebleBoost = 4;
        s.ChannelEq(ChannelId.Chat).PresetId = null;
        var back = SettingsStore.Deserialize(SettingsStore.Serialize(s));
        var e = back.ChannelEq(ChannelId.Chat);
        Assert.Null(e.PresetId);
        Assert.Equal(4, e.Values.TrebleBoost);
        Assert.Equal(EqFilterType.Notch, e.Values.Bands[3].Type);
        Assert.Equal(60, e.Values.Bands[3].Frequency);
    }

    [Fact]
    public void Service_pushes_eq_to_engine_and_tracks_modified()
    {
        var engine = new RecordingEngine();
        using var svc = Service(engine);
        Assert.Equal(4, engine.Calls.Count); // one per app channel at start-up
        engine.Calls.Clear();

        var dto = svc.ApplyPreset(ChannelId.Game, "footsteps");
        Assert.Equal("footsteps", dto.PresetId);
        Assert.False(dto.Modified);
        var pushed = Assert.Single(engine.Calls);
        Assert.Equal(ChannelId.Game, pushed.channel);
        Assert.True(pushed.values.ValueEquals(BuiltInPresets.Find("footsteps")!.Values));

        dto = svc.UpdateEq(ChannelId.Game, v => v.Bands[0].Gain = 3);
        Assert.True(dto.Modified);
        Assert.Equal("footsteps", dto.PresetId);
        Assert.Equal(2, engine.Calls.Count);
        Assert.NotSame(engine.Calls[0].values, engine.Calls[1].values); // a fresh snapshot each time (reference swap)

        dto = svc.UpdateEq(ChannelId.Game, v => v.Bands[0].Gain = 0);
        Assert.False(dto.Modified); // back to the preset's values

        svc.UpdateEq(ChannelId.Game, v => v.Bands[0].Gain = 0); // no change: nothing pushed
        Assert.Equal(3, engine.Calls.Count);

        Assert.Throws<KeyNotFoundException>(() => svc.UpdateEq(ChannelId.Stream, _ => { }));
        Assert.Throws<KeyNotFoundException>(() => svc.ApplyPreset(ChannelId.Chat, "nope"));
        Assert.Equal(3, engine.Calls.Count);
        svc.UpdateEq(ChannelId.Mic, v => v.TrebleBoost = 2); // the mic EQ goes to the mic chain, not SetChannelEq
        Assert.Equal(3, engine.Calls.Count);
    }

    [Fact]
    public void User_presets_persist_in_presets_json_next_to_settings()
    {
        string id;
        using (var svc = Service())
        {
            svc.UpdateEq(ChannelId.Media, v => v.BassBoost = 5);
            var p = svc.CreatePreset("  My Media ", ChannelId.Media, null, ChannelId.Media);
            id = p.Id;
            Assert.Equal("My Media", p.Name);
            Assert.Equal(5, p.Values.BassBoost);
            Assert.Equal(id, svc.GetEq(ChannelId.Media).PresetId); // "save as" links the channel
            Assert.False(svc.GetEq(ChannelId.Media).Modified);
            Assert.Equal(Path.Combine(_dir, "presets.json"), svc.PresetsPath);
        }
        Assert.True(File.Exists(Path.Combine(_dir, "presets.json")));
        var store = new PresetStore(PresetStore.PathFor(SettingsPath));
        var loaded = Assert.Single(store.Stored);
        Assert.Equal(id, loaded.Id);
        Assert.Equal(PresetSource.User, loaded.Source);
        Assert.Equal(ChannelId.Media, loaded.Channel);

        using (var svc = Service())
        {
            Assert.Equal(id, svc.GetEq(ChannelId.Media).PresetId); // settings.json saved on dispose
            svc.UpdatePreset(id, "Renamed", true, null, null);
            Assert.Null(svc.GetPreset(id).Channel);
            svc.DeletePreset(id);
            Assert.Null(svc.GetEq(ChannelId.Media).PresetId);
            Assert.Equal(5, svc.GetEq(ChannelId.Media).Values.BassBoost); // values stay
            Assert.Throws<KeyNotFoundException>(() => svc.GetPreset(id));
        }
        Assert.Empty(new PresetStore(PresetStore.PathFor(SettingsPath)).Stored);
    }

    [Fact]
    public void Built_in_presets_are_read_only_and_names_are_validated()
    {
        using var svc = Service();
        Assert.Throws<InvalidOperationException>(() => svc.UpdatePreset(EqPreset.FlatId, "x", false, null, null));
        Assert.Throws<InvalidOperationException>(() => svc.DeletePreset("bass-boost"));
        Assert.Throws<ArgumentException>(() => svc.CreatePreset(" ", null, EqValues.Flat(), null));
        Assert.Throws<ArgumentException>(() => svc.CreatePreset(new string('a', 41), null, EqValues.Flat(), null));
        Assert.Throws<ArgumentException>(() => svc.CreatePreset("both", null, EqValues.Flat(), ChannelId.Game));
        Assert.Contains(svc.GetPresets(), p => p.Id == EqPreset.FlatId && p.BuiltIn);
    }

    [Fact]
    public void Corrupt_presets_file_is_kept_aside_and_ignored()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "presets.json"), "{ not json");
        var store = new PresetStore(PresetStore.PathFor(SettingsPath));
        Assert.Empty(store.Stored);
        Assert.True(File.Exists(Path.Combine(_dir, "presets.json.corrupt")));
        Assert.Equal(BuiltInPresets.All.Count, store.All.Count);
    }

    [Fact]
    public void Built_in_presets_are_valid()
    {
        Assert.Equal(BuiltInPresets.All.Count, BuiltInPresets.All.Select(p => p.Id).Distinct().Count());
        Assert.All(BuiltInPresets.All, p =>
        {
            Assert.True(p.BuiltIn);
            Assert.Equal(EqLimits.BandCount, p.Values.Bands.Count);
            var copy = p.Values.Clone();
            copy.Normalize();
            Assert.True(copy.ValueEquals(p.Values), p.Id + " is not normalized");
        });
        Assert.True(BuiltInPresets.Find(EqPreset.FlatId)!.Values.ValueEquals(EqValues.Flat()));
    }

    // ---------- Sonar mapping (fixture JSON, never the real database) ----------

    [Fact]
    public void Sonar_config_maps_types_values_and_reports_ignored_fields()
    {
        var game = FixtureSonarSource.Rows().Single(r => r.Role == 1);
        var m = SonarImport.Map(game.Data);
        var v = m.Values;
        Assert.True(v.Enabled);
        Assert.Equal(-3, v.Preamp);
        Assert.Equal(2.8, v.BassBoost);
        Assert.Equal(0, v.TrebleBoost); // trebleBoostState.enabled = false
        Assert.Equal(EqFilterType.HighPass, v.Bands[0].Type);
        Assert.Equal(EqFilterType.LowShelf, v.Bands[1].Type);
        Assert.Equal(4, v.Bands[1].Gain);
        Assert.Equal((EqFilterType.Peaking, 1000.0, -2.5, 1.5), (v.Bands[2].Type, v.Bands[2].Frequency, v.Bands[2].Gain, v.Bands[2].Q));
        Assert.Equal(EqFilterType.HighShelf, v.Bands[3].Type);
        Assert.Equal(EqFilterType.Notch, v.Bands[4].Type);
        Assert.Equal(EqFilterType.LowPass, v.Bands[5].Type);
        Assert.False(v.Bands[5].Enabled);
        Assert.Equal(12, v.Bands[6].Gain); // 20 dB clamped
        Assert.False(v.Bands[7].Enabled); // unknown type "bandPass" disables the band
        Assert.Contains(m.Warnings, w => w.Contains("filter7.gain"));
        Assert.Contains(m.Warnings, w => w.Contains("bandPass"));
        foreach (var f in new[] { "smartVolume", "virtualSurroundState", "virtualSurroundChannels", "reverbGainDB", "formFactor", "parametricEQ.filter9.slope" })
            Assert.Contains(f, m.IgnoredFields);
        Assert.Contains(m.IgnoredFields, f => f.StartsWith("parametricEQ.filter8.type"));
        Assert.DoesNotContain("parametricEQ", m.IgnoredFields);
        Assert.DoesNotContain("globalEnableState", m.IgnoredFields);
    }

    [Fact]
    public void Sonar_chat_config_disables_eq_and_reports_noise_features()
    {
        var chat = FixtureSonarSource.Rows().Single(r => r.Role == 2);
        var m = SonarImport.Map(chat.Data);
        Assert.False(m.Values.Enabled); // globalEnableState false
        Assert.All(m.Values.Bands, b => Assert.False(b.Enabled)); // parametricEQ.enabled false: every band, listed or not
        Assert.Contains("noiseReductionState", m.IgnoredFields);
        Assert.Contains("noiseGateState", m.IgnoredFields);
    }

    [Theory]
    [InlineData(1, ChannelId.Game)]
    [InlineData(2, ChannelId.Chat)]
    [InlineData(3, ChannelId.Mic)]
    [InlineData(4, ChannelId.Media)]
    [InlineData(5, ChannelId.Aux)]
    public void Sonar_roles_map_to_channels(int role, ChannelId channel) => Assert.Equal(channel, SonarImport.ChannelForRole(role));

    [Fact]
    public void Sonar_unknown_roles_have_no_channel()
    {
        Assert.Null(SonarImport.ChannelForRole(0));
        Assert.Null(SonarImport.ChannelForRole(6));
    }

    [Fact]
    public void Sonar_import_is_idempotent_and_reports_skips()
    {
        using var svc = Service();
        var r = svc.ImportSonar(includeBuiltIn: false);
        Assert.Equal(3, r.Imported.Count); // game + chat + mic customs
        Assert.Equal(1, r.BuiltInSkipped);
        Assert.DoesNotContain(r.Skipped, s => s.Role == 3);
        Assert.Contains(r.Skipped, s => s.Role == 9);
        Assert.Contains(r.Skipped, s => s.Name == "Broken" && s.Reason.Contains("JSON"));
        Assert.All(r.Imported, i => Assert.False(i.Replaced));
        Assert.Equal("Sonar Game: Custom", r.Imported[0].Preset.Name);
        Assert.Equal(PresetSource.Sonar, r.Imported[0].Preset.Source);

        var again = svc.ImportSonar(includeBuiltIn: true);
        Assert.Equal(4, again.Imported.Count);
        Assert.Equal(3, again.Imported.Count(i => i.Replaced));
        Assert.Equal(0, again.BuiltInSkipped);
        Assert.Equal(4, svc.GetPresets().Count(p => p.Source == PresetSource.Sonar));
        var bass = svc.GetPresets().Single(p => p.Name == "Sonar Media: Music: Deep Bass");
        Assert.Equal(6, bass.Values.BassBoost);
    }

    [Fact]
    public void Missing_sonar_database_is_not_found()
    {
        using var svc = Service();
        svc.SonarSource = new SonarDatabaseSource(Path.Combine(_dir, "no-such.db"));
        Assert.Throws<KeyNotFoundException>(() => svc.ImportSonar(false));
    }
}
