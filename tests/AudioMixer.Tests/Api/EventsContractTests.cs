using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Json.Schema;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests.Api;

/// <summary>The /api/v1/events WebSocket: snapshot on connect, versioned deltas, meters, schema conformance.</summary>
public class EventsContractTests
{
    private static readonly Lazy<JsonSchema> Schema = new(() =>
        JsonSchema.FromText(File.ReadAllText(Path.Combine(RepoRoot(), "api", "events.schema.json"))));

    private static async Task<WebSocket> Connect(ApiTestHost host, string query = "", string? origin = null, string? token = ApiTestHost.Token)
    {
        var client = host.Server.CreateWebSocketClient();
        if (token is not null)
        {
            client.SubProtocols.Add("audiomixer.bearer");
            client.SubProtocols.Add(token);
        }
        if (origin is not null) client.ConfigureRequest = r => r.Headers.Origin = origin;
        return await client.ConnectAsync(new Uri($"ws://127.0.0.1:{ApiTestHost.Port}/api/v1/events{query}"), CancellationToken.None);
    }

    private static async Task<JsonObject> Receive(WebSocket ws, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await ws.ReceiveAsync(buf, cts.Token);
            ms.Write(buf, 0, r.Count);
        } while (!r.EndOfMessage);
        var text = Encoding.UTF8.GetString(ms.ToArray());
        var node = JsonNode.Parse(text)!;
        AssertValid(node);
        return node.AsObject();
    }

    /// <summary>Receives until an event of the given type arrives (skipping meters/other events), within the timeout.</summary>
    private static async Task<JsonObject> ReceiveType(WebSocket ws, string type, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            Assert.True(left > TimeSpan.Zero, $"No '{type}' event in time.");
            var e = await Receive(ws, left);
            if (e["type"]!.GetValue<string>() == type) return e;
        }
    }

    private static void AssertValid(JsonNode node)
    {
        var result = Schema.Value.Evaluate(node, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (!result.IsValid)
        {
            var errors = (result.Details ?? []).Where(d => d.HasErrors)
                .SelectMany(d => d.Errors!.Select(e => $"{d.InstanceLocation} ({d.EvaluationPath}): {e.Value}")).Take(20);
            Assert.Fail("Event does not match events.schema.json:\n" + string.Join("\n", errors) + "\n" + node.ToJsonString()[..Math.Min(2000, node.ToJsonString().Length)]);
        }
    }

    [Theory]
    [InlineData("""{"type":"meters","version":1,"data":{"game":"loud"}}""")]
    [InlineData("""{"type":"nope","version":1,"data":{}}""")]
    [InlineData("""{"type":"chatmix.updated","version":1,"data":{"balance":0,"gameLevel":100}}""")]
    [InlineData("""{"type":"chatmix.updated","data":{"balance":0,"gameLevel":100,"chatLevel":100}}""")]
    public void Schema_rejects_malformed_events(string json) =>
        Assert.False(Schema.Value.Evaluate(JsonNode.Parse(json)).IsValid);

    [Fact]
    public async Task Connect_sends_snapshot_matching_rest_state()
    {
        using var host = new ApiTestHost();
        var rest = await Read<JsonObject>(await host.Client().GetAsync("/api/v1/state"));
        using var ws = await Connect(host, "?meters=false");
        var snap = await Receive(ws);
        Assert.Equal("snapshot", snap["type"]!.GetValue<string>());
        Assert.Equal(rest["version"]!.GetValue<long>(), snap["version"]!.GetValue<long>());
        Assert.Equal(rest["version"]!.GetValue<long>(), snap["data"]!["version"]!.GetValue<long>());
        Assert.Equal(5, snap["data"]!["channels"]!.AsArray().Count);
    }

    [Fact]
    public async Task Rest_change_produces_delta_with_next_version()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        using var ws = await Connect(host, "?meters=false");
        var snap = await Receive(ws);
        var v0 = snap["version"]!.GetValue<long>();

        var r = await c.PatchAsync("/api/v1/channels/chat",
            new StringContent("""{"monitoring":{"volume":25}}""", Encoding.UTF8, "application/json"));
        var e = await ReceiveType(ws, "channel.updated");
        Assert.Equal(v0 + 1, e["version"]!.GetValue<long>());
        Assert.Equal(StateVersion(r), e["version"]!.GetValue<long>());
        Assert.Equal("chat", e["data"]!["id"]!.GetValue<string>());
        Assert.Equal(25, e["data"]!["monitoring"]!["volume"]!.GetValue<double>());

        // Full Game ducks only Chat: chat channel.updated + chatmix.updated, consecutive versions.
        await c.PutAsync("/api/v1/chatmix", new StringContent("""{"balance":-1}""", Encoding.UTF8, "application/json"));
        var seen = new List<(string type, long version)>();
        for (var i = 0; i < 2; i++)
        {
            var d = await Receive(ws);
            seen.Add((d["type"]!.GetValue<string>(), d["version"]!.GetValue<long>()));
        }
        Assert.Equal(new[] { v0 + 2, v0 + 3 }, seen.Select(s => s.version));
        Assert.Contains(seen, s => s.type == "chatmix.updated");
    }

    [Fact]
    public async Task Device_selection_and_session_changes_produce_typed_events()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        using var ws = await Connect(host, "?meters=false");
        await Receive(ws);

        await c.PutAsync("/api/v1/devices/input",
            new StringContent($$"""{"id":"{{FakeEndpoints.Webcam}}"}""", Encoding.UTF8, "application/json"));
        var dev = await ReceiveType(ws, "devices.changed");
        Assert.Equal(FakeEndpoints.Webcam, dev["data"]!["selectedInputId"]!.GetValue<string>());

        host.Sessions.Set([new Engine.Routing.AppSession(3333, "newapp", "New App", true, [FakeEndpoints.Headphones])]);
        var sessions = await ReceiveType(ws, "sessions.changed", TimeSpan.FromSeconds(6)); // picked up by the 2 s session poll
        Assert.Equal(3333u, sessions["data"]!.AsArray().Single()!["pid"]!.GetValue<uint>());
    }

    [Fact]
    public async Task Meters_are_sent_when_audio_is_present()
    {
        using var host = new ApiTestHost();
        host.Engine.SetMeters(game: 1f, monitor: 0.001f);
        using var ws = await Connect(host);
        await Receive(ws);
        var m = await ReceiveType(ws, "meters", TimeSpan.FromSeconds(3));
        Assert.Equal(1, m["data"]!["game"]!.GetValue<double>());
        Assert.Equal(0, m["data"]!["chat"]!.GetValue<double>());
        Assert.Equal(0, m["data"]!["monitoring"]!.GetValue<double>()); // -60 dBFS = bottom of the scale
    }

    [Fact]
    public async Task Meters_can_be_disabled()
    {
        using var host = new ApiTestHost();
        host.Engine.SetMeters(game: 0.5f, monitor: 0.5f);
        using var ws = await Connect(host, "?meters=false");
        await Receive(ws);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ws.ReceiveAsync(new byte[4096], cts.Token));
    }

    [Fact]
    public async Task Cross_origin_websocket_is_rejected()
    {
        using var host = new ApiTestHost();
        await Assert.ThrowsAnyAsync<Exception>(() => Connect(host, origin: "http://evil.example"));
    }
}
