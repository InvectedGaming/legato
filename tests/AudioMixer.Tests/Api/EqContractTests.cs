using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AudioMixer.App.Api;
using AudioMixer.Engine.Settings;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests.Api;

/// <summary>Sonar configs from tests/AudioMixer.Tests/Fixtures/sonar-configs.json (never the real Sonar database).</summary>
public sealed class FixtureSonarSource : ISonarConfigSource
{
    public static string FixturePath => Path.Combine(RepoRoot(), "tests", "AudioMixer.Tests", "Fixtures", "sonar-configs.json");

    public string Description => "fixture:sonar-configs.json";

    public static IReadOnlyList<SonarConfigRow> Rows() =>
        JsonNode.Parse(File.ReadAllText(FixturePath))!.AsArray().Select(n => new SonarConfigRow(
            n!["id"]!.GetValue<string>(), n["name"]!.GetValue<string>(), n["role"]!.GetValue<int>(),
            n["data"] is JsonValue s && s.TryGetValue<string>(out var raw) ? raw : n["data"]!.ToJsonString(),
            n["isPreset"]!.GetValue<bool>())).ToList();

    public IReadOnlyList<SonarConfigRow> ReadConfigs() => Rows();
}

/// <summary>/api/v1 EQ and preset endpoints and their events.</summary>
public class EqContractTests
{
    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> Patch(HttpClient c, string url, string json) => c.PatchAsync(url, JsonBody(json));

    private static Task<HttpResponseMessage> Put(HttpClient c, string url, string json) => c.PutAsync(url, JsonBody(json));

    private static Task<HttpResponseMessage> Post(HttpClient c, string url, string json) => c.PostAsync(url, JsonBody(json));

    [Fact]
    public async Task Version_publishes_eq_limits()
    {
        using var host = new ApiTestHost();
        var v = await Read<VersionInfo>(await host.Client().GetAsync("/api/v1/version"));
        Assert.True(v.Capabilities.Eq && v.Capabilities.Presets);
        var eq = v.Limits.Eq;
        Assert.Equal(new[] { ApiChannelId.Game, ApiChannelId.Chat, ApiChannelId.Media, ApiChannelId.Aux, ApiChannelId.Mic }, eq.ChannelIds);
        Assert.True(v.Capabilities.MicEq);
        Assert.Equal(10, eq.BandCount);
        Assert.Equal((20, 20000, -12, 12, 0.1, 10), (eq.FrequencyMin, eq.FrequencyMax, eq.GainMin, eq.GainMax, eq.QMin, eq.QMax));
        Assert.Equal(0, eq.LimiterCeilingDb);
    }

    [Fact]
    public async Task State_contains_eq_and_presets()
    {
        using var host = new ApiTestHost();
        var s = await Read<State>(await host.Client().GetAsync("/api/v1/state"));
        Assert.Equal(5, s.Eq.Count);
        Assert.All(s.Eq.Where(e => e.Channel != ApiChannelId.Mic), e =>
        {
            Assert.Equal("flat", e.PresetId);
            Assert.Equal("Flat", e.PresetName);
            Assert.False(e.Modified);
            Assert.True(e.Eq.Enabled && e.Eq.Limiter);
            Assert.Equal(10, e.Eq.Bands.Count);
        });
        var mic = s.Eq.Single(e => e.Channel == ApiChannelId.Mic);
        Assert.Equal(("mic-flat", "Flat", false, true, false), (mic.PresetId, mic.PresetName, mic.Modified, mic.Eq.Enabled, mic.Eq.Limiter));
        Assert.Equal("flat", s.Presets[0].Id);
        Assert.All(s.Presets, p => Assert.True(p.BuiltIn && p.Origin == PresetOrigin.BuiltIn));
        Assert.All(s.Presets, p => Assert.Equal(p.Channel == ApiChannelId.Mic ? PresetCategory.Mic : PresetCategory.Channel, p.Category));
    }

    [Fact]
    public async Task Patch_eq_updates_bands_and_marks_modified()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var r = await Patch(c, "/api/v1/channels/game/eq",
            """{"bassBoost":4,"bands":[{"index":0,"type":"highPass","frequency":80,"q":0.7071},{"index":5,"gain":-3.5}]}""");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var e = await Read<ChannelEq>(r);
        Assert.Equal(ApiChannelId.Game, e.Channel);
        Assert.Equal(4, e.Eq.BassBoost);
        Assert.Equal(EqBandType.HighPass, e.Eq.Bands[0].Type);
        Assert.Equal(80, e.Eq.Bands[0].Frequency);
        Assert.Equal(-3.5, e.Eq.Bands[5].Gain);
        Assert.True(e.Modified);
        Assert.Equal("flat", e.PresetId);

        var json = await c.GetStringAsync("/api/v1/channels/game/eq");
        Assert.Contains("\"type\":\"highPass\"", json); // enums are camelCase strings

        var settings = await Read<SettingsInfo>(await c.GetAsync("/api/v1/settings"));
        Assert.Equal(4, settings.Document.GetProperty("eq").GetProperty("Game").GetProperty("values").GetProperty("bassBoost").GetDouble());
    }

    [Theory]
    [InlineData("""{"preamp":13}""", "preamp")]
    [InlineData("""{"bands":[{"index":10,"gain":1}]}""", "bands[0].index")]
    [InlineData("""{"bands":[{"gain":1}]}""", "bands[0].index")]
    [InlineData("""{"bands":[{"index":1,"frequency":19}]}""", "bands[0].frequency")]
    [InlineData("""{"bands":[{"index":1,"q":0}]}""", "bands[0].q")]
    [InlineData("""{"bands":[{"index":1,"gain":1},{"index":1,"gain":2}]}""", "bands[1].index")]
    public async Task Patch_eq_rejects_out_of_range_values(string body, string field)
    {
        using var host = new ApiTestHost();
        var p = await Problem(await Patch(host.Client(), "/api/v1/channels/chat/eq", body), 400, "validation_failed");
        Assert.NotNull(p["errors"]![field]);
    }

    [Theory]
    [InlineData("""{"bands":[{"index":1,"type":"bandPass"}]}""")]
    [InlineData("""{"bass":1}""")]
    public async Task Patch_eq_rejects_unknown_enum_or_property(string body)
    {
        using var host = new ApiTestHost();
        await Problem(await Patch(host.Client(), "/api/v1/channels/chat/eq", body), 400, "bad_request");
    }

    [Theory]
    [InlineData("/api/v1/channels/stream/eq")]
    [InlineData("/api/v1/channels/stream/eq/response")]
    [InlineData("/api/v1/channels/nope/eq")]
    public async Task Channels_without_eq_are_not_found(string url)
    {
        using var host = new ApiTestHost();
        await Problem(await host.Client().GetAsync(url), 404, "not_found");
    }

    [Fact]
    public async Task Apply_preset_copies_values_and_clears_modified()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await Patch(c, "/api/v1/channels/chat/eq", """{"preamp":-6}""");
        var r = await Put(c, "/api/v1/channels/chat/eq/preset", """{"presetId":"voice-clarity"}""");
        var e = await Read<ChannelEq>(r);
        Assert.Equal("voice-clarity", e.PresetId);
        Assert.Equal("Voice Clarity", e.PresetName);
        Assert.False(e.Modified);
        Assert.Equal(0, e.Eq.Preamp);
        Assert.Equal(EqBandType.HighPass, e.Eq.Bands[0].Type);

        await Problem(await Put(c, "/api/v1/channels/chat/eq/preset", """{"presetId":"nope"}"""), 404, "not_found");
        await Problem(await Put(c, "/api/v1/channels/chat/eq/preset", """{}"""), 400, "validation_failed");
    }

    [Fact]
    public async Task Response_curve_reflects_the_eq()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await Patch(c, "/api/v1/channels/media/eq", """{"bands":[{"index":5,"gain":6,"frequency":1000}]}""");
        var resp = await Read<EqResponse>(await c.GetAsync("/api/v1/channels/media/eq/response?points=201"));
        Assert.Equal(201, resp.Points.Count);
        Assert.Equal(20, resp.Points[0].Frequency, 3);
        Assert.Equal(20000, resp.Points[^1].Frequency, 3);
        var peak = resp.Points.MaxBy(p => p.GainDb)!;
        Assert.InRange(peak.Frequency, 900, 1100);
        Assert.InRange(peak.GainDb, 5.8, 6.01);
        Assert.InRange(resp.Points[0].GainDb, -0.1, 0.1);

        var dflt = await Read<EqResponse>(await c.GetAsync("/api/v1/channels/media/eq/response"));
        Assert.Equal(128, dflt.Points.Count);
        await Problem(await c.GetAsync("/api/v1/channels/media/eq/response?points=1"), 400, "validation_failed");
        await Problem(await c.GetAsync("/api/v1/channels/media/eq/response?points=5000"), 400, "validation_failed");
    }

    [Fact]
    public async Task Preset_crud()
    {
        using var host = new ApiTestHost();
        var c = host.Client();

        var r = await Post(c, "/api/v1/presets", """{"name":"Night","channel":"media","eq":{"bassBoost":-4,"bands":[{"index":9,"gain":-6}]}}""");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var p = await Read<Preset>(r);
        Assert.StartsWith("u-", p.Id);
        Assert.Equal(("Night", false, PresetOrigin.User, ApiChannelId.Media), (p.Name, p.BuiltIn, p.Origin, p.Channel!.Value));
        Assert.Equal(-4, p.Eq.BassBoost);
        Assert.Equal(-6, p.Eq.Bands[9].Gain);

        var forGame = await Read<List<Preset>>(await c.GetAsync("/api/v1/presets?channel=game"));
        Assert.DoesNotContain(forGame, x => x.Id == p.Id);
        Assert.Contains(forGame, x => x.Id == "footsteps");
        Assert.DoesNotContain(forGame, x => x.Id == "movie-dialog");
        Assert.DoesNotContain(forGame, x => x.Category == PresetCategory.Mic);
        var forMedia = await Read<List<Preset>>(await c.GetAsync("/api/v1/presets?channel=media"));
        Assert.Contains(forMedia, x => x.Id == p.Id);
        var forMic = await Read<List<Preset>>(await c.GetAsync("/api/v1/presets?channel=mic"));
        Assert.All(forMic, x => Assert.Equal(PresetCategory.Mic, x.Category));
        Assert.Contains(forMic, x => x.Id == "mic-broadcast");
        await Problem(await c.GetAsync("/api/v1/presets?channel=stream"), 400, "bad_request"); // unknown enum value

        var u = await Read<Preset>(await Patch(c, $"/api/v1/presets/{p.Id}", """{"name":"Late night","clearChannel":true,"eq":{"preamp":-2}}"""));
        Assert.Equal("Late night", u.Name);
        Assert.Null(u.Channel);
        Assert.Equal(-2, u.Eq.Preamp);
        Assert.Equal(-4, u.Eq.BassBoost); // unchanged

        // Save a channel's EQ as a preset: the channel is linked to it.
        await Patch(c, "/api/v1/channels/aux/eq", """{"trebleBoost":3}""");
        var fromAux = await Read<Preset>(await Post(c, "/api/v1/presets", """{"name":"Aux tone","fromChannel":"aux"}"""));
        Assert.Equal(3, fromAux.Eq.TrebleBoost);
        var aux = await Read<ChannelEq>(await c.GetAsync("/api/v1/channels/aux/eq"));
        Assert.Equal((fromAux.Id, false), (aux.PresetId, aux.Modified));

        var remaining = await Read<List<Preset>>(await c.DeleteAsync($"/api/v1/presets/{fromAux.Id}"));
        Assert.DoesNotContain(remaining, x => x.Id == fromAux.Id);
        aux = await Read<ChannelEq>(await c.GetAsync("/api/v1/channels/aux/eq"));
        Assert.Null(aux.PresetId);
        Assert.Equal(3, aux.Eq.TrebleBoost);

        await Problem(await c.GetAsync($"/api/v1/presets/{fromAux.Id}"), 404, "not_found");
        await Problem(await c.DeleteAsync("/api/v1/presets/flat"), 409, "conflict");
        await Problem(await Patch(c, "/api/v1/presets/bass-boost", """{"name":"x"}"""), 409, "conflict");
        await Problem(await Post(c, "/api/v1/presets", """{"name":"  "}"""), 400, "validation_failed");
        await Problem(await Post(c, "/api/v1/presets", """{"eq":{}}"""), 400, "validation_failed");
        await Problem(await Post(c, "/api/v1/presets", """{"name":"x","eq":{},"fromChannel":"game"}"""), 400, "validation_failed");
        await Problem(await Post(c, "/api/v1/presets", """{"name":"x","channel":"stream"}"""), 400, "bad_request"); // not a channel id
        await Problem(await Post(c, "/api/v1/presets", """{"name":"x","channel":"game","fromChannel":"mic"}"""), 400, "validation_failed");
        await Problem(await Patch(c, $"/api/v1/presets/{p.Id}", """{"channel":"game","clearChannel":true}"""), 400, "validation_failed");

        // Persisted next to the settings file.
        var stored = new PresetStore(PresetStore.PathFor(host.SettingsPath)).Stored;
        Assert.Equal(p.Id, Assert.Single(stored).Id);
    }

    [Fact]
    public async Task Sonar_import_returns_imported_and_skipped()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var r = await c.PostAsync("/api/v1/presets/import/sonar", null);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var report = await Read<SonarImportReport>(r);
        Assert.Equal("fixture:sonar-configs.json", report.Source);
        Assert.Equal(3, report.Imported.Count); // game, chat and mic
        Assert.Equal(1, report.BuiltInSkipped);
        Assert.Equal(2, report.Skipped.Count); // unknown role, broken JSON
        var mic = report.Imported.Single(i => i.Preset.Channel == ApiChannelId.Mic);
        Assert.Equal((PresetCategory.Mic, "Sonar Mic: Custom", false), (mic.Preset.Category, mic.Preset.Name, mic.Preset.Eq.Limiter));
        Assert.Contains("noiseCancelingState", mic.IgnoredFields);
        var game = report.Imported.Single(i => i.Preset.Channel == ApiChannelId.Game);
        Assert.Equal(PresetOrigin.Sonar, game.Preset.Origin);
        Assert.Contains("reverbGainDB", game.IgnoredFields);
        Assert.NotEmpty(game.Warnings);

        var all = await Read<SonarImportReport>(await Post(c, "/api/v1/presets/import/sonar", """{"includeBuiltIn":true}"""));
        Assert.Equal(4, all.Imported.Count);
        Assert.Equal(3, all.Imported.Count(i => i.Replaced));
        var state = await Read<State>(await c.GetAsync("/api/v1/state"));
        Assert.Equal(4, state.Presets.Count(p => p.Origin == PresetOrigin.Sonar));

        await Problem(await Post(c, "/api/v1/presets/import/sonar", """{"builtIn":true}"""), 400, "bad_request");
    }

    // ---------- events ----------

    private static async Task<JsonObject> Receive(WebSocket ws)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buf = new byte[256 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await ws.ReceiveAsync(buf, cts.Token);
            ms.Write(buf, 0, r.Count);
        } while (!r.EndOfMessage);
        return JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray()))!.AsObject();
    }

    private static async Task<WebSocket> Connect(ApiTestHost host)
    {
        var client = host.Server.CreateWebSocketClient();
        client.SubProtocols.Add("audiomixer.bearer");
        client.SubProtocols.Add(ApiTestHost.Token);
        return await client.ConnectAsync(new Uri($"ws://127.0.0.1:{ApiTestHost.Port}/api/v1/events?meters=false"), CancellationToken.None);
    }

    [Fact]
    public async Task Eq_and_preset_changes_emit_versioned_events()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        using var ws = await Connect(host);
        var snap = await Receive(ws);
        Assert.Equal(5, snap["data"]!["eq"]!.AsArray().Count);
        var v0 = snap["version"]!.GetValue<long>();

        var r = await Patch(c, "/api/v1/channels/chat/eq", """{"voiceClarity":3}""");
        var e = await Receive(ws);
        Assert.Equal("eq.updated", e["type"]!.GetValue<string>());
        Assert.Equal(v0 + 1, e["version"]!.GetValue<long>());
        Assert.Equal(StateVersion(r), e["version"]!.GetValue<long>());
        Assert.Equal("chat", e["data"]!["channel"]!.GetValue<string>());
        Assert.True(e["data"]!["modified"]!.GetValue<bool>());

        await Post(c, "/api/v1/presets", """{"name":"Mine","eq":{}}""");
        var pe = await Receive(ws);
        Assert.Equal("presets.changed", pe["type"]!.GetValue<string>());
        Assert.Equal(v0 + 2, pe["version"]!.GetValue<long>());
        Assert.Contains(pe["data"]!.AsArray(), p => p!["name"]!.GetValue<string>() == "Mine");

        // Saving a channel as a preset: the preset list and the channel's link change: two deltas, consecutive versions.
        await Post(c, "/api/v1/presets", """{"name":"Chat now","fromChannel":"chat"}""");
        var a = await Receive(ws);
        var b = await Receive(ws);
        Assert.Equal(new[] { v0 + 3, v0 + 4 }, new[] { a["version"]!.GetValue<long>(), b["version"]!.GetValue<long>() });
        Assert.Equal(new[] { "eq.updated", "presets.changed" }.OrderBy(x => x), new[] { a["type"]!.GetValue<string>(), b["type"]!.GetValue<string>() }.OrderBy(x => x));
    }

    [Fact]
    public void Events_schema_accepts_eq_events_and_rejects_bad_ones()
    {
        var schema = Json.Schema.JsonSchema.FromText(File.ReadAllText(Path.Combine(RepoRoot(), "api", "events.schema.json")));
        var band = """{"enabled":true,"type":"peaking","frequency":1000,"gain":0,"q":1.41}""";
        var bands = "[" + string.Join(",", Enumerable.Repeat(band, 10)) + "]";
        var ok = """{"type":"eq.updated","version":3,"data":{"channel":"game","presetId":null,"presetName":null,"modified":false,"eq":{"enabled":true,"preamp":0,"bassBoost":0,"trebleBoost":0,"voiceClarity":0,"limiter":true,"bands":BANDS}}}"""
            .Replace("BANDS", bands);
        Assert.True(schema.Evaluate(JsonNode.Parse(ok)).IsValid);
        Assert.False(schema.Evaluate(JsonNode.Parse(ok.Replace("\"peaking\"", "\"wobble\""))).IsValid);
        Assert.False(schema.Evaluate(JsonNode.Parse("""{"type":"presets.changed","version":3,"data":{}}""")).IsValid);
    }
}
