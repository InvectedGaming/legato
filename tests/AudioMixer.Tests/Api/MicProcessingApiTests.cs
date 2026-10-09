using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using AudioMixer.App.Api;
using AudioMixer.Engine.Dsp.Mic;
using Json.Schema;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests.Api;

/// <summary>GET/PATCH /api/v1/channels/mic/processing, its event, meters and persistence.</summary>
public class MicProcessingApiTests
{
    private const string Url = "/api/v1/channels/mic/processing";

    private static readonly Lazy<JsonSchema> Schema = new(() =>
        JsonSchema.FromText(File.ReadAllText(Path.Combine(RepoRoot(), "api", "events.schema.json"))));

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Get_returns_defaults_in_chain_order_with_limits()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var p = await Read<MicProcessing>(await c.GetAsync(Url));
        Assert.False(p.Enabled);
        Assert.Equal(new[] { MicStageId.InputGain, MicStageId.HighPass, MicStageId.NoiseSuppression, MicStageId.Gate, MicStageId.Eq,
                MicStageId.Compressor, MicStageId.Limiter },
            p.Order);
        Assert.False(p.NoiseSuppression.Resampled); // the fake mic runs at 48 kHz
        Assert.Equal(80, p.HighPass.FrequencyHz);
        Assert.Equal("rnnoise", p.NoiseSuppression.Engine);
        Assert.False(p.NoiseSuppression.Active);
        Assert.Equal("Mic processing is off.", p.NoiseSuppression.Status);
        Assert.Equal(0, p.LatencyMs);
        Assert.Equal(20, p.NoiseSuppression.LatencyMs);
        Assert.Equal(MicCompressorMode.Simple, p.Compressor.Mode);
        Assert.Equal(CompressorParams.FromAmount(50).ThresholdDb, p.Compressor.Effective.ThresholdDb, 2);

        var v = await Read<VersionInfo>(await c.GetAsync("/api/v1/version"));
        Assert.True(v.Capabilities.MicProcessing);
        Assert.Equal(new MicParamRange(-90, 0), v.Limits.MicProcessing.GateThresholdDb);
        Assert.Equal(new MicParamRange(1, 20), v.Limits.MicProcessing.CompressorRatio);

        var state = await Read<State>(await c.GetAsync("/api/v1/state"));
        Assert.Equal(p, state.MicProcessing with { Order = p.Order });
    }

    [Fact]
    public async Task Patch_updates_stages_bumps_version_reaches_the_engine_and_persists()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var v0 = StateVersion(await c.GetAsync("/api/v1/state"));
        var r = await c.PatchAsync(Url, JsonBody("""
            { "enabled": true, "gate": { "thresholdDb": -42, "holdMs": 250 }, "compressor": { "mode": "manual", "ratio": 6 },
              "noiseSuppression": { "strength": 70 } }
            """));
        Assert.Equal(System.Net.HttpStatusCode.OK, r.StatusCode);
        var p = await Read<MicProcessing>(r);
        Assert.True(p.Enabled);
        Assert.Equal(-42, p.Gate.ThresholdDb);
        Assert.Equal(250, p.Gate.HoldMs);
        Assert.Equal(6, p.Gate.HysteresisDb); // untouched
        Assert.Equal(MicCompressorMode.Manual, p.Compressor.Mode);
        Assert.Equal(6, p.Compressor.Effective.Ratio);
        Assert.Equal(70, p.NoiseSuppression.Strength);
        // The fake engine reports a running 48 kHz mic, so the denoiser is active and adds its latency.
        Assert.True(p.NoiseSuppression.Active);
        Assert.Null(p.NoiseSuppression.Status);
        Assert.Equal(20, p.LatencyMs);
        Assert.Equal(v0 + 1, StateVersion(r)); // one section changed: exactly one delta

        var cfg = host.Engine.MicConfig!;
        Assert.True(cfg.Enabled);
        Assert.Equal(-42, cfg.GateThresholdDb);
        Assert.Equal(6, cfg.Compressor.Ratio);
        Assert.Equal(70, cfg.NoiseSuppressionStrength);

        var settings = await Read<JsonObject>(await c.GetAsync("/api/v1/settings"));
        Assert.Equal(-42, settings["document"]!["mic"]!["processing"]!["gate"]!["thresholdDb"]!.GetValue<double>());

        // Reset puts every stage back to defaults but keeps the global switch.
        var reset = await Read<MicProcessing>(await c.PostAsync(Url + "/reset", null));
        Assert.True(reset.Enabled);
        Assert.Equal(-50, reset.Gate.ThresholdDb);
        Assert.Equal(MicCompressorMode.Simple, reset.Compressor.Mode);
    }

    [Theory]
    [InlineData("""{"gate":{"thresholdDb":5}}""", "gate.thresholdDb")]
    [InlineData("""{"gate":{"hysteresisDb":-1}}""", "gate.hysteresisDb")]
    [InlineData("""{"compressor":{"ratio":0.5}}""", "compressor.ratio")]
    [InlineData("""{"compressor":{"amount":101}}""", "compressor.amount")]
    [InlineData("""{"limiter":{"ceilingDb":1}}""", "limiter.ceilingDb")]
    [InlineData("""{"highPass":{"frequencyHz":10}}""", "highPass.frequencyHz")]
    [InlineData("""{"inputGain":{"gainDb":30}}""", "inputGain.gainDb")]
    [InlineData("""{"noiseSuppression":{"strength":-5}}""", "noiseSuppression.strength")]
    [InlineData("""{}""", "enabled")]
    public async Task Patch_validation_errors(string body, string field)
    {
        using var host = new ApiTestHost();
        var p = await Problem(await host.Client().PatchAsync(Url, JsonBody(body)), 400, "validation_failed");
        Assert.NotNull(p["errors"]![field]);
    }

    [Theory]
    [InlineData("""{"gate":{"treshold":-40}}""")]
    [InlineData("""{"compressor":{"mode":"heavy"}}""")]
    [InlineData("""{"enabled":"yes"}""")]
    public async Task Patch_bad_shapes_are_400(string body)
    {
        using var host = new ApiTestHost();
        await Problem(await host.Client().PatchAsync(Url, JsonBody(body)), 400, "bad_request");
    }

    [Fact]
    public async Task Requires_the_token()
    {
        using var host = new ApiTestHost();
        await Problem(await host.AnonymousClient().GetAsync(Url), 401, "unauthorized");
        await Problem(await host.AnonymousClient().PatchAsync(Url, JsonBody("""{"enabled":true}""")), 401, "unauthorized");
    }

    // ---------- events ----------

    private static async Task<WebSocket> Connect(ApiTestHost host, string query = "")
    {
        var client = host.Server.CreateWebSocketClient();
        client.SubProtocols.Add("audiomixer.bearer");
        client.SubProtocols.Add(ApiTestHost.Token);
        return await client.ConnectAsync(new Uri($"ws://127.0.0.1:{ApiTestHost.Port}/api/v1/events{query}"), CancellationToken.None);
    }

    private static async Task<JsonObject> ReceiveType(WebSocket ws, string type)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buf = new byte[64 * 1024];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buf, cts.Token);
                ms.Write(buf, 0, r.Count);
            } while (!r.EndOfMessage);
            var node = JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray()))!;
            var result = Schema.Value.Evaluate(node);
            Assert.True(result.IsValid, "Event does not match events.schema.json: " + node.ToJsonString()[..Math.Min(1500, node.ToJsonString().Length)]);
            if (node["type"]!.GetValue<string>() == type) return node.AsObject();
        }
    }

    [Fact]
    public async Task Snapshot_includes_processing_and_patch_emits_one_versioned_event()
    {
        using var host = new ApiTestHost();
        using var ws = await Connect(host, "?meters=false");
        var snap = await ReceiveType(ws, "snapshot");
        Assert.NotNull(snap["data"]!["micProcessing"]!["gate"]);
        var v0 = snap["version"]!.GetValue<long>();

        await host.Client().PatchAsync(Url, JsonBody("""{"limiter":{"ceilingDb":-3}}"""));
        var e = await ReceiveType(ws, "mic.processing.updated");
        Assert.Equal(v0 + 1, e["version"]!.GetValue<long>());
        Assert.Equal(-3, e["data"]!["limiter"]!["ceilingDb"]!.GetValue<double>());
    }

    [Fact]
    public async Task Meters_carry_mic_processing_levels_and_gain_reduction()
    {
        using var host = new ApiTestHost();
        host.Engine.SetMeters(game: 0.5f, monitor: 0.5f);
        host.Engine.SetMicMeters(new MicProcessingMeters(true, 0.5f, 0.25f, false, 37.04f, 6.26f, 0.01f, 0.87f));
        using var ws = await Connect(host);
        var m = (await ReceiveType(ws, "meters"))["data"]!["micProcessing"]!;
        Assert.True(m["active"]!.GetValue<bool>());
        Assert.False(m["gateOpen"]!.GetValue<bool>());
        Assert.Equal(37, m["gateReductionDb"]!.GetValue<double>());
        Assert.Equal(6.3, m["compressorReductionDb"]!.GetValue<double>());
        Assert.Equal(0, m["limiterReductionDb"]!.GetValue<double>());
        Assert.Equal(0.87, m["voiceProbability"]!.GetValue<double>(), 3);
        Assert.InRange(m["input"]!.GetValue<double>(), 0.89, 0.91); // -6 dBFS on the -60..0 scale
    }
}
