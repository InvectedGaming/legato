using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;

namespace AudioMixer.Tests;

public class SettingsTests
{
    [Fact]
    public void Round_trips_through_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audiomixer-tests-" + Guid.NewGuid());
        try
        {
            var store = new SettingsStore(Path.Combine(dir, "settings.json"));
            var s = store.Load();
            s.Channel(ChannelId.Game).Monitor.Volume = 42;
            s.Channel(ChannelId.Chat).Stream.Muted = true;
            s.Master.Monitor.Volume = 10;
            s.Master.OutputDeviceId = "{0.0.0.00000000}.{abc}";
            s.Mic.InputDeviceName = "Microphone (3- HyperX SoloCast)";
            s.Mic.Monitor.Muted = false;
            s.ChatMix = -0.3;
            s.DisplayNames[ChannelId.Aux] = "Music";
            s.AppAssignments["Spotify"] = ChannelId.Media;
            store.Save(s);

            var r = store.Load();
            Assert.Equal(42, r.Channel(ChannelId.Game).Monitor.Volume);
            Assert.True(r.Channel(ChannelId.Chat).Stream.Muted);
            Assert.Equal(10, r.Master.Monitor.Volume);
            Assert.Equal("{0.0.0.00000000}.{abc}", r.Master.OutputDeviceId);
            Assert.Equal("Microphone (3- HyperX SoloCast)", r.Mic.InputDeviceName);
            Assert.False(r.Mic.Monitor.Muted);
            Assert.Equal(-0.3, r.ChatMix, 6);
            Assert.Equal("Music", r.DisplayName(ChannelId.Aux));
            Assert.Equal(ChannelId.Media, r.AppAssignments["spotify"]); // case-insensitive
            Assert.Equal(SettingsStore.Serialize(s), SettingsStore.Serialize(r));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Migrating_an_older_file_keeps_a_one_time_backup_of_the_original()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audiomixer-tests-" + Guid.NewGuid());
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "settings.json");
            var v1 = "{ \"version\": 1, \"chatMix\": -0.25, \"eq\": null }";
            File.WriteAllText(path, v1);
            var store = new SettingsStore(path);
            var s = store.Load();
            Assert.Equal(-0.25, s.ChatMix, 6);
            Assert.Equal(v1, File.ReadAllText(store.BackupPath(1))); // the original bytes, before the rewrite
            store.Save(s);
            Assert.Contains("\"version\": 4", File.ReadAllText(path));

            // Another version-1 file later: the first backup is kept, never overwritten.
            File.WriteAllText(path, "{ \"version\": 1, \"chatMix\": 0.5 }");
            store.Load();
            Assert.Equal(v1, File.ReadAllText(store.BackupPath(1)));

            // A current file, a missing file and an unreadable one make no backup.
            File.Delete(store.BackupPath(1));
            store.Save(new MixerSettings());
            store.Load();
            File.WriteAllText(path, "{ \"chatMix\": ");
            store.Load();
            Assert.Empty(Directory.GetFiles(dir, "settings.json.bak-v*"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Enums_are_written_as_names()
    {
        var s = new MixerSettings();
        s.AppAssignments["discord"] = ChannelId.Chat;
        var json = SettingsStore.Serialize(s);
        Assert.Contains("\"discord\": \"Chat\"", json);
        Assert.Contains("\"Game\"", json);
    }

    [Fact]
    public void Defaults_are_sane()
    {
        var s = new MixerSettings();
        s.Normalize();
        Assert.Equal(4, s.Channels.Count);
        Assert.True(s.Mic.Monitor.Muted); // sidetone off
        Assert.Equal(0, s.ChatMix);
        Assert.Equal(6, s.DisplayNames.Count);
        Assert.Null(s.Master.OutputDeviceName); // no device is preselected: the Windows default is used
        Assert.Null(s.Mic.InputDeviceName);
    }

    [Fact]
    public void Normalize_repairs_partial_and_out_of_range_json()
    {
        var s = SettingsStore.Deserialize("""{ "chatMix": 5, "channels": { "Game": { "monitor": { "volume": 400 } }, "Stream": {} }, "master": null }""");
        Assert.Equal(1, s.ChatMix);
        Assert.Equal(100, s.Channel(ChannelId.Game).Monitor.Volume);
        Assert.NotNull(s.Channel(ChannelId.Chat));
        Assert.False(s.Channels.ContainsKey(ChannelId.Stream));
        Assert.NotNull(s.Master.Monitor);
    }

    [Fact]
    public void Corrupt_file_falls_back_to_defaults_and_keeps_copy()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audiomixer-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{ not json");
            var s = new SettingsStore(path).Load();
            Assert.Equal(4, s.Channels.Count);
            Assert.True(File.Exists(path + ".corrupt"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("Headphones (2- Arctis Nova 7 Gen 2)", "headphones (arctis nova 7 gen 2)")]
    [InlineData("Headphones (5- Arctis Nova 7 Gen 2)", "headphones (arctis nova 7 gen 2)")]
    [InlineData("Speakers (Realtek(R) Audio)", "speakers (realtek(r) audio)")]
    public void Device_name_normalisation(string input, string expected) =>
        Assert.Equal(expected, DeviceResolver.NormalizeName(input));

    [Fact]
    public void Resolver_prefers_id_then_name_then_default()
    {
        var a = new EndpointInfo("A", "Headphones (5- Arctis Nova 7 Gen 2)", null, null, null, EndpointFlow.Render, true);
        var b = new EndpointInfo("B", "Speakers (Realtek(R) Audio)", null, null, null, EndpointFlow.Render, true);
        var list = new[] { b, a };
        Assert.Equal("B", DeviceResolver.Resolve(list, "B", "Headphones (2- Arctis Nova 7 Gen 2)", null)!.Id);
        Assert.Equal("A", DeviceResolver.Resolve(list, "gone", "Headphones (2- Arctis Nova 7 Gen 2)", "B")!.Id);
        Assert.Equal("B", DeviceResolver.Resolve(list, null, "Nothing", "B")!.Id);
        Assert.Equal("B", DeviceResolver.Resolve(list, null, null, "virtual-or-missing")!.Id); // first
        Assert.Null(DeviceResolver.Resolve(Array.Empty<EndpointInfo>(), "A", null, null));
    }
}
