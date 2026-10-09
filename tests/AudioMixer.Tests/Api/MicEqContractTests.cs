using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using AudioMixer.App.Api;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests.Api;

/// <summary>The mic EQ through /api/v1: same endpoints and shapes as the channel EQ, mic preset category, events and state.</summary>
public class MicEqContractTests
{
    private const string Url = "/api/v1/channels/mic/eq";

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Get_returns_the_mic_flat_eq_and_list_includes_mic()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var e = await Read<ChannelEq>(await c.GetAsync(Url));
        Assert.Equal(ApiChannelId.Mic, e.Channel);
        Assert.Equal(("mic-flat", "Flat", false), (e.PresetId, e.PresetName, e.Modified));
        Assert.True(e.Eq.Enabled);
        Assert.False(e.Eq.Limiter);
        Assert.Equal(10, e.Eq.Bands.Count);
        var all = await Read<List<ChannelEq>>(await c.GetAsync("/api/v1/eq"));
        Assert.Equal(e, all.Single(x => x.Channel == ApiChannelId.Mic) with { Eq = e.Eq });
        Assert.Equal(ApiChannelId.Mic, all[^1].Channel);
    }

    [Fact]
    public async Task Patch_updates_the_mic_eq_bumps_the_version_and_reaches_the_mic_chain()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var v0 = StateVersion(await c.GetAsync("/api/v1/state"));
        var r = await c.PatchAsync(Url, JsonBody("""{"voiceClarity":4,"bands":[{"index":0,"type":"highPass","frequency":100,"q":0.7071}],"limiter":false}"""));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var e = await Read<ChannelEq>(r);
        Assert.True(e.Modified);
        Assert.Equal("mic-flat", e.PresetId);
        Assert.Equal(4, e.Eq.VoiceClarity);
        Assert.Equal(EqBandType.HighPass, e.Eq.Bands[0].Type);
        Assert.Equal(v0 + 1, StateVersion(r)); // only the mic eq section changed

        var cfg = host.Engine.MicConfig!;
        Assert.True(cfg.EqEnabled);
        Assert.Equal(4, cfg.Eq!.VoiceClarity);
        Assert.False(cfg.Eq.Limiter);

        r = await c.PatchAsync(Url, JsonBody("""{"enabled":false}"""));
        Assert.False((await Read<ChannelEq>(r)).Eq.Enabled);
        Assert.False(host.Engine.MicConfig!.EqEnabled);

        var settings = await Read<JsonObject>(await c.GetAsync("/api/v1/settings"));
        Assert.Equal(4, settings["document"]!["eq"]!["Mic"]!["values"]!["voiceClarity"]!.GetValue<double>());
        Assert.Equal(AudioMixer.Engine.Settings.MixerSettings.CurrentVersion, settings["document"]!["version"]!.GetValue<int>());
    }

    [Fact]
    public async Task Mic_eq_rejects_the_eq_limiter()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var p = await Problem(await c.PatchAsync(Url, JsonBody("""{"limiter":true}""")), 400, "validation_failed");
        Assert.NotNull(p["errors"]!["limiter"]);
        p = await Problem(await c.PostAsync("/api/v1/presets", JsonBody("""{"name":"x","channel":"mic","eq":{"limiter":true}}""")), 400, "validation_failed");
        Assert.NotNull(p["errors"]!["eq.limiter"]);
        Assert.Equal(HttpStatusCode.OK, (await c.PatchAsync("/api/v1/channels/game/eq", JsonBody("""{"limiter":false}"""))).StatusCode);
    }

    [Fact]
    public async Task Presets_apply_only_within_their_category()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await Problem(await c.PutAsync(Url + "/preset", JsonBody("""{"presetId":"footsteps"}""")), 409, "conflict");
        await Problem(await c.PutAsync(Url + "/preset", JsonBody("""{"presetId":"flat"}""")), 409, "conflict");
        await Problem(await c.PutAsync("/api/v1/channels/game/eq/preset", JsonBody("""{"presetId":"mic-broadcast"}""")), 409, "conflict");
        await Problem(await c.PutAsync(Url + "/preset", JsonBody("""{"presetId":"nope"}""")), 404, "not_found");

        var e = await Read<ChannelEq>(await c.PutAsync(Url + "/preset", JsonBody("""{"presetId":"mic-broadcast"}""")));
        Assert.Equal(("mic-broadcast", "Broadcast", false, false), (e.PresetId, e.PresetName, e.Modified, e.Eq.Limiter));

        var presets = await Read<List<Preset>>(await c.GetAsync("/api/v1/presets"));
        var broadcast = presets.Single(p => p.Id == "mic-broadcast");
        Assert.Equal((PresetCategory.Mic, ApiChannelId.Mic, true), (broadcast.Category, broadcast.Channel!.Value, broadcast.BuiltIn));
        Assert.Equal(new[] { "mic-flat", "mic-broadcast", "mic-warm", "mic-clarity" },
            presets.Where(p => p.Category == PresetCategory.Mic).Select(p => p.Id));
        Assert.Equal(PresetCategory.Channel, presets.Single(p => p.Id == "flat").Category);
    }

    [Fact]
    public async Task Mic_presets_crud_keeps_the_category()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await c.PatchAsync(Url, JsonBody("""{"trebleBoost":2}"""));
        var saved = await Read<Preset>(await c.PostAsync("/api/v1/presets", JsonBody("""{"name":"My voice","fromChannel":"mic"}""")));
        Assert.Equal((PresetCategory.Mic, ApiChannelId.Mic, 2.0), (saved.Category, saved.Channel!.Value, saved.Eq.TrebleBoost));
        var mic = await Read<ChannelEq>(await c.GetAsync(Url));
        Assert.Equal((saved.Id, false), (mic.PresetId, mic.Modified));

        var created = await Read<Preset>(await c.PostAsync("/api/v1/presets", JsonBody("""{"name":"Bright voice","channel":"mic","eq":{"trebleBoost":5}}""")));
        Assert.Equal((PresetCategory.Mic, false), (created.Category, created.Eq.Limiter));

        await Problem(await c.PatchAsync($"/api/v1/presets/{saved.Id}", JsonBody("""{"clearChannel":true}""")), 400, "validation_failed");
        await Problem(await c.PatchAsync($"/api/v1/presets/{saved.Id}", JsonBody("""{"channel":"game"}""")), 400, "validation_failed");
        await Problem(await c.PatchAsync($"/api/v1/presets/{saved.Id}", JsonBody("""{"eq":{"limiter":true}}""")), 400, "validation_failed");
        await Problem(await c.PatchAsync("/api/v1/presets/u-doesnotexist", JsonBody("""{"name":"x"}""")), 404, "not_found");
        var renamed = await Read<Preset>(await c.PatchAsync($"/api/v1/presets/{saved.Id}", JsonBody("""{"name":"Voice 2","channel":"mic","eq":{"preamp":-2}}""")));
        Assert.Equal(("Voice 2", PresetCategory.Mic, -2.0), (renamed.Name, renamed.Category, renamed.Eq.Preamp));

        var channelPreset = await Read<Preset>(await c.PostAsync("/api/v1/presets", JsonBody("""{"name":"Chan","eq":{}}""")));
        Assert.Equal(PresetCategory.Channel, channelPreset.Category);
        await Problem(await c.PatchAsync($"/api/v1/presets/{channelPreset.Id}", JsonBody("""{"channel":"mic"}""")), 400, "validation_failed");
        await Problem(await c.PutAsync(Url + "/preset", JsonBody($$"""{"presetId":"{{channelPreset.Id}}"}""")), 409, "conflict");
    }

    [Fact]
    public async Task Response_curve_works_for_the_mic()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await c.PatchAsync(Url, JsonBody("""{"bands":[{"index":5,"gain":6}]}"""));
        var r = await Read<EqResponse>(await c.GetAsync(Url + "/response?points=64"));
        Assert.Equal(ApiChannelId.Mic, r.Channel);
        Assert.Equal(64, r.Points.Count);
        var at1k = r.Points.MinBy(p => Math.Abs(p.Frequency - 1000))!;
        Assert.InRange(at1k.GainDb, 5, 6.5);
    }

    [Fact]
    public async Task Mic_processing_reset_also_resets_the_mic_eq()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await c.PutAsync(Url + "/preset", JsonBody("""{"presetId":"mic-warm"}"""));
        await c.PatchAsync(Url, JsonBody("""{"enabled":false}"""));
        await c.PostAsync("/api/v1/channels/mic/processing/reset", null);
        var e = await Read<ChannelEq>(await c.GetAsync(Url));
        Assert.Equal(("mic-flat", false, true), (e.PresetId, e.Modified, e.Eq.Enabled));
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

    [Fact]
    public async Task Mic_eq_and_mic_preset_changes_emit_schema_valid_versioned_events()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var client = host.Server.CreateWebSocketClient();
        client.SubProtocols.Add("audiomixer.bearer");
        client.SubProtocols.Add(ApiTestHost.Token);
        using var ws = await client.ConnectAsync(new Uri($"ws://127.0.0.1:{ApiTestHost.Port}/api/v1/events?meters=false"), CancellationToken.None);
        var schema = Json.Schema.JsonSchema.FromText(File.ReadAllText(Path.Combine(RepoRoot(), "api", "events.schema.json")));

        var snap = await Receive(ws);
        Assert.True(schema.Evaluate(snap).IsValid);
        Assert.Contains(snap["data"]!["eq"]!.AsArray(), e => e!["channel"]!.GetValue<string>() == "mic");
        Assert.Contains("eq", snap["data"]!["micProcessing"]!["order"]!.AsArray().Select(n => n!.GetValue<string>()));
        var v0 = snap["version"]!.GetValue<long>();

        await c.PatchAsync(Url, JsonBody("""{"bassBoost":-3}"""));
        var e1 = await Receive(ws);
        Assert.Equal(("eq.updated", v0 + 1, "mic"), (e1["type"]!.GetValue<string>(), e1["version"]!.GetValue<long>(), e1["data"]!["channel"]!.GetValue<string>()));
        Assert.True(schema.Evaluate(e1).IsValid);

        await c.PostAsync("/api/v1/presets", JsonBody("""{"name":"Voice","channel":"mic","eq":{}}"""));
        var e2 = await Receive(ws);
        Assert.Equal(("presets.changed", v0 + 2), (e2["type"]!.GetValue<string>(), e2["version"]!.GetValue<long>()));
        Assert.Contains(e2["data"]!.AsArray(), p => p!["name"]!.GetValue<string>() == "Voice" && p["category"]!.GetValue<string>() == "mic");
        Assert.True(schema.Evaluate(e2).IsValid);
    }
}
