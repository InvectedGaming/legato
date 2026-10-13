using System.Text.Json;
using System.Text.Json.Nodes;
using AudioMixer.App;
using AudioMixer.App.Api;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Dsp.Mic;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;
using Microsoft.Extensions.Configuration;
using AudioMixer.Tests.Api;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests;

/// <summary>
/// The machine-readable spec files under spec/ are the single source of truth for data a second implementation must match
/// (docs/BEHAVIOUR.md). These tests hold the .NET implementation to them. The settings fixtures' expected outputs are generated
/// from this implementation once (AUDIOMIXER_UPDATE_SPEC=1) and reviewed; after that the code must keep producing them.
/// </summary>
public class SpecFixtureTests
{
    private static bool Update => Environment.GetEnvironmentVariable("AUDIOMIXER_UPDATE_SPEC") == "1";

    private static string Root([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    private static string Spec(params string[] parts) => Path.Combine([Root(), "spec", .. parts]);

    private static JsonNode ReadJson(string path) => JsonNode.Parse(File.ReadAllText(path))!;

    private static StringContent JsonBody(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    // ---------- compressor amount ----------

    [Fact]
    public void Compressor_amount_table_matches_the_mapping_exactly()
    {
        var doc = ReadJson(Spec("compressor-amount.json"));
        var c = doc["constants"]!;
        Assert.Equal(SimpleCompressor.ThresholdAt0, c["thresholdAt0"]!.GetValue<double>());
        Assert.Equal(SimpleCompressor.ThresholdAt100, c["thresholdAt100"]!.GetValue<double>());
        Assert.Equal(SimpleCompressor.RatioAt0, c["ratioAt0"]!.GetValue<double>());
        Assert.Equal(SimpleCompressor.RatioAt100, c["ratioAt100"]!.GetValue<double>());
        Assert.Equal(SimpleCompressor.AttackMs, c["attackMs"]!.GetValue<double>());
        Assert.Equal(SimpleCompressor.ReleaseMs, c["releaseMs"]!.GetValue<double>());
        Assert.Equal(SimpleCompressor.KneeDb, c["kneeDb"]!.GetValue<double>());
        var rows = doc["table"]!.AsArray();
        Assert.True(rows.Count >= 101);
        foreach (var row in rows)
        {
            var e = SimpleCompressor.Effective(row!["amount"]!.GetValue<double>());
            Assert.Equal(row["thresholdDb"]!.GetValue<double>(), e.ThresholdDb);
            Assert.Equal(row["ratio"]!.GetValue<double>(), e.Ratio);
            Assert.Equal(row["attackMs"]!.GetValue<double>(), e.AttackMs);
            Assert.Equal(row["releaseMs"]!.GetValue<double>(), e.ReleaseMs);
            Assert.Equal(row["kneeDb"]!.GetValue<double>(), e.KneeDb);
            Assert.Equal(row["makeupDb"]!.GetValue<double>(), e.MakeupDb);
        }
    }

    [Fact]
    public void The_audio_path_uses_the_published_compressor_values()
    {
        var p = CompressorParams.FromAmount(60f);
        Assert.Equal(-25f, p.ThresholdDb);
        Assert.Equal(4.2f, p.Ratio);
        Assert.Equal(9.52f, p.MakeupDb);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(37)]
    [InlineData(12.34)]
    [InlineData(100)]
    public async Task Effective_compressor_after_PATCH_is_the_table_row(double amount)
    {
        using var host = new ApiTestHost();
        var inv = amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var r = await host.Client().PatchAsync("/api/v1/channels/mic/processing", JsonBody("{\"compressor\":{\"mode\":\"simple\",\"amount\":" + inv + "}}"));
        var body = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        var row = ReadJson(Spec("compressor-amount.json"))["table"]!.AsArray().First(x => x!["amount"]!.GetValue<double>() == amount)!;
        var eff = body["compressor"]!["effective"]!;
        foreach (var k in new[] { "thresholdDb", "ratio", "attackMs", "releaseMs", "kneeDb", "makeupDb" })
            Assert.Equal(row[k]!.GetValue<double>(), eff[k]!.GetValue<double>());
    }

    // ---------- built-in presets ----------

    [Fact]
    public void Builtin_presets_come_from_the_spec_file()
    {
        var spec = ReadJson(Spec("presets.builtin.json"))["presets"]!.AsArray();
        Assert.Equal(spec.Select(p => p!["id"]!.GetValue<string>()), BuiltInPresets.All.Select(p => p.Id));
        Assert.Equal(11, BuiltInPresets.All.Count);
    }

    [Fact]
    public async Task Builtin_presets_on_the_wire_equal_the_spec_file()
    {
        using var host = new ApiTestHost();
        var list = JsonNode.Parse(await (await host.Client().GetAsync("/api/v1/presets")).Content.ReadAsStringAsync())!.AsArray();
        var builtIn = new JsonArray(list.Where(p => p!["builtIn"]!.GetValue<bool>()).Select(p => p!.DeepClone()).ToArray());
        var spec = ReadJson(Spec("presets.builtin.json"))["presets"]!;
        Assert.True(JsonNode.DeepEquals(spec, builtIn), "GET /presets built-ins differ from spec/presets.builtin.json");
    }

    [Fact]
    public void A_bad_builtin_preset_file_fails_loudly()
    {
        var json = File.ReadAllText(Spec("presets.builtin.json")).Replace("\"q\": 1.41 }", "\"q\": 99 }");
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<InvalidOperationException>(() => BuiltInPresets.Parse(doc.RootElement));
    }

    // ---------- settings migration fixtures ----------

    public static IEnumerable<object[]> SettingsCases() =>
        ReadJson(Spec("settings", "fixtures.json"))["cases"]!.AsArray()
            .Select(c => new object[] { c!["name"]!.GetValue<string>() });

    private static JsonNode Case(string name) =>
        ReadJson(Spec("settings", "fixtures.json"))["cases"]!.AsArray().First(c => c!["name"]!.GetValue<string>() == name)!;

    /// <summary>Loads like the app does at start (corrupt files included) and returns what it would write back.</summary>
    private static (string written, bool corruptCopy) LoadAndSave(string inputPath)
    {
        var dir = Path.Combine(Path.GetTempPath(), "audiomixer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.Copy(inputPath, path);
            var store = new SettingsStore(path);
            store.Save(store.Load());
            return (File.ReadAllText(path), File.Exists(path + ".corrupt") && File.ReadAllText(path + ".corrupt") == File.ReadAllText(inputPath));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Theory]
    [MemberData(nameof(SettingsCases))]
    public void Settings_fixture_migrates_to_the_expected_v4_document(string name)
    {
        var c = Case(name);
        var input = Spec("settings", c["input"]!.GetValue<string>());
        var expectedPath = Spec("settings", c["expected"]!.GetValue<string>());
        var (written, corruptCopy) = LoadAndSave(input);
        Assert.Equal(c["corrupt"]!.GetValue<bool>(), corruptCopy);
        if (Update && expectedPath != input && !c["corrupt"]!.GetValue<bool>())
        {
            File.WriteAllText(expectedPath, written.Replace("\r\n", "\n") + "\n");
            return;
        }
        Assert.True(JsonNode.DeepEquals(ReadJson(expectedPath), JsonNode.Parse(written)), $"{name}: the written document differs from {c["expected"]}");
    }

    [Theory]
    [MemberData(nameof(SettingsCases))]
    public void Expected_settings_documents_are_valid_v4_and_stable(string name)
    {
        var expectedPath = Spec("settings", Case(name)["expected"]!.GetValue<string>());
        var schema = Json.Schema.JsonSchema.FromFile(Spec("settings.v4.schema.json"));
        var result = schema.Evaluate(JsonNode.Parse(File.ReadAllText(expectedPath)), new Json.Schema.EvaluationOptions { OutputFormat = Json.Schema.OutputFormat.List });
        Assert.True(result.IsValid, $"{name}: {string.Join("; ", result.Details.Where(d => d.HasErrors).SelectMany(d => d.Errors!.Select(e => d.InstanceLocation + ": " + e.Value)))}");
        var (again, _) = LoadAndSave(expectedPath);
        Assert.True(JsonNode.DeepEquals(ReadJson(expectedPath), JsonNode.Parse(again)), $"{name}: loading the expected document changed it");
    }

    [Fact]
    public void A_missing_file_gives_the_empty_case()
    {
        var path = Path.Combine(Path.GetTempPath(), "audiomixer-tests", Guid.NewGuid().ToString("n"), "settings.json");
        var written = SettingsStore.Serialize(new SettingsStore(path).Load());
        Assert.True(JsonNode.DeepEquals(ReadJson(Spec("settings", "empty.expected.json")), JsonNode.Parse(written)));
    }

    // ---------- numbers on the wire ----------

    [Theory]
    [InlineData(0.125, 2, 0.13)]   // banker's rounding would give 0.12
    [InlineData(-0.125, 2, -0.13)]
    [InlineData(2.5, 0, 3)]
    [InlineData(0.25, 1, 0.3)]
    public void Reported_numbers_round_half_away_from_zero(double v, int digits, double expected) =>
        Assert.Equal(expected, MeterScale.Round(v, digits));

    [Fact]
    public void Display_names_are_normalized_on_load()
    {
        Assert.Equal("Game", MixerSettings.NormalizeDisplayName(ChannelId.Game, "   "));
        Assert.Equal("Chat", MixerSettings.NormalizeDisplayName(ChannelId.Chat, "a\tb"));
        Assert.Equal("Padded", MixerSettings.NormalizeDisplayName(ChannelId.Aux, "  Padded "));
        Assert.Equal(40, MixerSettings.NormalizeDisplayName(ChannelId.Media, new string('x', 60)).Length);
    }

    // ---------- process start-up ----------

    [Theory]
    [InlineData("--port", "0")]
    [InlineData("--port", "70000")]
    [InlineData("--port", "abc")]
    [InlineData("--token", "short")]
    public void Invalid_options_are_reported_before_start(string flag, string value)
    {
        var config = new ConfigurationBuilder()
            .AddCommandLine(MixerHostOptions.NormalizeArgs([flag, value]), MixerHostOptions.SwitchMappings).Build();
        Assert.NotNull(MixerHostOptions.Validate(config));
    }

    [Fact]
    public void Valid_options_pass()
    {
        var config = new ConfigurationBuilder()
            .AddCommandLine(MixerHostOptions.NormalizeArgs(["--port", "47801", "--token", "abcDEF012-_ghijk", "--no-audio"]), MixerHostOptions.SwitchMappings).Build();
        Assert.Null(MixerHostOptions.Validate(config));
        Assert.Equal((0, 1, 2), (MixerHostOptions.ExitOk, MixerHostOptions.ExitPortBusy, MixerHostOptions.ExitInvalidArguments));
    }

    // ---------- request strictness ----------

    [Theory]
    [InlineData("/api/v1/channels/game", """{"Monitoring":{"volume":10}}""")]   // property names are case-sensitive
    [InlineData("/api/v1/channels/game", """{"monitoring":{"volume":"10"}}""")] // numbers must be JSON numbers
    [InlineData("/api/v1/channels/chat/eq", """{"bands":[{"index":0,"type":"Peaking"}]}""")] // enum strings are case-sensitive
    [InlineData("/api/v1/channels/chat/eq", """{"bands":[{"index":0,"type":2}]}""")]         // and never numbers
    [InlineData("/api/v1/channels/game", """{"monitoring":{"volume":10,"volume":20}}""")] // a repeated property
    [InlineData("/api/v1/channels/chat/eq", """{"bands":[{"index":0,"gain":1},{"index":1,"gain":2,"gain":3}]}""")]
    public async Task Requests_are_matched_exactly(string url, string body)
    {
        using var host = new ApiTestHost();
        await Problem(await host.Client().PatchAsync(url, JsonBody(body)), 400, ProblemCodes.BadRequest);
    }
}
