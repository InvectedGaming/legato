using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using AudioMixer.App.Api;
using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;
using AudioMixer.Tests.Api;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests;

/// <summary>ChatMix with a selectable channel pair: gain math, settings migration, validation, REST and events.</summary>
public class ChatMixPairTests
{
    private static MixerSettings Settings(double balance, ChannelId left, ChannelId right)
    {
        var s = new MixerSettings { ChatMix = balance, ChatMixLeft = left, ChatMixRight = right };
        s.Normalize();
        return s;
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string p = "") => p;

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    // ---------- gain math ----------

    [Fact]
    public void Chat_media_pair_ducks_media_towards_the_left_and_leaves_game_and_aux_alone()
    {
        var g = MixMath.Compute(Settings(-0.5, ChannelId.Chat, ChannelId.Media));
        Assert.Equal(1f, g.Source(ChannelId.Chat, Bus.Monitor), 5);
        Assert.Equal(0.5f, g.Source(ChannelId.Media, Bus.Monitor), 5);
        Assert.Equal(1f, g.Source(ChannelId.Game, Bus.Monitor), 5); // not in the pair: unaffected
        Assert.Equal(1f, g.Source(ChannelId.Aux, Bus.Monitor), 5);
    }

    [Fact]
    public void Chat_media_pair_ducks_chat_towards_the_right()
    {
        var g = MixMath.Compute(Settings(0.25, ChannelId.Chat, ChannelId.Media));
        Assert.Equal(0.75f, g.Source(ChannelId.Chat, Bus.Monitor), 5);
        Assert.Equal(1f, g.Source(ChannelId.Media, Bus.Monitor), 5);
        Assert.Equal(1f, g.Source(ChannelId.Game, Bus.Monitor), 5);
    }

    [Theory]
    [InlineData(-1, 1f, 0f)]
    [InlineData(0, 1f, 1f)]
    [InlineData(1, 0f, 1f)]
    public void Pair_ends_and_centre_match_the_default_behaviour(double balance, float left, float right)
    {
        var g = MixMath.Compute(Settings(balance, ChannelId.Aux, ChannelId.Game));
        Assert.Equal(left, g.Source(ChannelId.Aux, Bus.Monitor), 5);
        Assert.Equal(right, g.Source(ChannelId.Game, Bus.Monitor), 5);
        Assert.Equal(1f, g.Source(ChannelId.Chat, Bus.Monitor), 5);
        Assert.Equal(1f, g.Source(ChannelId.Media, Bus.Monitor), 5);
    }

    [Fact]
    public void Pair_applies_to_monitoring_only_and_keeps_fader_gain()
    {
        var s = Settings(1, ChannelId.Chat, ChannelId.Media);
        s.Channel(ChannelId.Chat).Monitor.Volume = 50;
        s.Channel(ChannelId.Chat).Stream.Volume = 50;
        var g = MixMath.Compute(s);
        Assert.Equal(0f, g.Source(ChannelId.Chat, Bus.Monitor)); // ducked to exactly 0
        Assert.Equal(0.25f, g.Source(ChannelId.Chat, Bus.Stream), 5); // streaming untouched
        Assert.Equal(1f, g.Source(ChannelId.Media, Bus.Stream), 5);
    }

    [Fact]
    public void Default_pair_gives_the_old_game_chat_result()
    {
        var g = MixMath.Compute(Settings(-0.5, ChannelId.Game, ChannelId.Chat));
        Assert.Equal(1f, g.Source(ChannelId.Game, Bus.Monitor), 5);
        Assert.Equal(0.5f, g.Source(ChannelId.Chat, Bus.Monitor), 5);
    }

    // ---------- settings ----------

    [Fact]
    public void Old_settings_file_without_a_pair_migrates_to_game_chat()
    {
        var s = SettingsStore.Deserialize("""{ "version": 1, "chatMix": -0.4 }""");
        Assert.Equal(ChannelId.Game, s.ChatMixLeft);
        Assert.Equal(ChannelId.Chat, s.ChatMixRight);
        Assert.Equal(-0.4, s.ChatMix, 6);
    }

    [Theory]
    [InlineData("""{ "chatMixLeft": "Chat", "chatMixRight": "Chat" }""")]
    [InlineData("""{ "chatMixLeft": "Mic", "chatMixRight": "Chat" }""")]
    [InlineData("""{ "chatMixLeft": "Game", "chatMixRight": "Stream" }""")]
    public void Invalid_pair_in_a_file_falls_back_to_the_default(string json)
    {
        var s = SettingsStore.Deserialize(json);
        Assert.Equal(ChannelId.Game, s.ChatMixLeft);
        Assert.Equal(ChannelId.Chat, s.ChatMixRight);
    }

    [Fact]
    public void Pair_round_trips_through_the_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audiomixer-tests-" + Guid.NewGuid());
        try
        {
            var store = new SettingsStore(Path.Combine(dir, "settings.json"));
            var s = store.Load();
            s.ChatMixLeft = ChannelId.Chat;
            s.ChatMixRight = ChannelId.Media;
            store.Save(s);
            var r = store.Load();
            Assert.Equal(ChannelId.Chat, r.ChatMixLeft);
            Assert.Equal(ChannelId.Media, r.ChatMixRight);
            Assert.Contains("\"chatMixLeft\": \"Chat\"", File.ReadAllText(store.Path));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Valid_pair_rules()
    {
        Assert.True(MixerSettings.IsValidChatMixPair(ChannelId.Chat, ChannelId.Media));
        Assert.True(MixerSettings.IsValidChatMixPair(ChannelId.Aux, ChannelId.Game));
        Assert.False(MixerSettings.IsValidChatMixPair(ChannelId.Chat, ChannelId.Chat));
        Assert.False(MixerSettings.IsValidChatMixPair(ChannelId.Mic, ChannelId.Chat));
        Assert.False(MixerSettings.IsValidChatMixPair(ChannelId.Game, ChannelId.Stream));
    }

    // ---------- REST ----------

    [Fact]
    public async Task Default_pair_is_game_and_chat()
    {
        using var host = new ApiTestHost();
        var cm = await Read<ChatMix>(await host.Client().GetAsync("/api/v1/chatmix"));
        Assert.Equal(ApiChannelId.Game, cm.Left);
        Assert.Equal(ApiChannelId.Chat, cm.Right);
        Assert.Equal(100, cm.LeftLevel);
        Assert.Equal(100, cm.RightLevel);
    }

    [Fact]
    public async Task Put_pair_and_balance_together()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var r = await c.PutAsync("/api/v1/chatmix", JsonBody("""{"left":"chat","right":"media","balance":0.5}"""));
        var cm = await Read<ChatMix>(r);
        Assert.Equal(ApiChannelId.Chat, cm.Left);
        Assert.Equal(ApiChannelId.Media, cm.Right);
        Assert.Equal(0.5, cm.Balance);
        Assert.Equal(50, cm.LeftLevel);
        Assert.Equal(100, cm.RightLevel);
        Assert.Equal(100, cm.GameLevel); // game is not in the pair
        Assert.Equal(50, cm.ChatLevel);

        var game = await Read<Channel>(await c.GetAsync("/api/v1/channels/game"));
        var chat = await Read<Channel>(await c.GetAsync("/api/v1/channels/chat"));
        var media = await Read<Channel>(await c.GetAsync("/api/v1/channels/media"));
        Assert.Equal(0, game.Effective.MonitoringDb);
        Assert.Equal(-6, chat.Effective.MonitoringDb);
        Assert.Equal(0, media.Effective.MonitoringDb);
        Assert.Equal(0, chat.Effective.StreamingDb);

        Assert.Equal(ApiChannelId.Media, (await Read<ChatMix>(await c.GetAsync("/api/v1/chatmix"))).Right);
        Assert.Equal(ApiChannelId.Chat, (await Read<State>(await c.GetAsync("/api/v1/state"))).ChatMix.Left);
    }

    [Fact]
    public async Task Changing_only_the_pair_keeps_the_balance_and_regains_the_old_channel()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await c.PutAsync("/api/v1/chatmix", JsonBody("""{"balance":1}""")); // default pair: game silent
        Assert.Null((await Read<Channel>(await c.GetAsync("/api/v1/channels/game"))).Effective.MonitoringDb);

        var cm = await Read<ChatMix>(await c.PutAsync("/api/v1/chatmix", JsonBody("""{"left":"media","right":"aux"}""")));
        Assert.Equal(1, cm.Balance);
        Assert.Equal(0, cm.LeftLevel);
        Assert.Equal(0, (await Read<Channel>(await c.GetAsync("/api/v1/channels/game"))).Effective.MonitoringDb); // game is free again
        Assert.Null((await Read<Channel>(await c.GetAsync("/api/v1/channels/media"))).Effective.MonitoringDb);
    }

    [Fact]
    public async Task Swapping_left_and_right_is_allowed()
    {
        using var host = new ApiTestHost();
        var cm = await Read<ChatMix>(await host.Client().PutAsync("/api/v1/chatmix", JsonBody("""{"left":"chat","right":"game"}""")));
        Assert.Equal(ApiChannelId.Chat, cm.Left);
        Assert.Equal(ApiChannelId.Game, cm.Right);
    }

    [Theory]
    [InlineData("""{"left":"chat","right":"chat"}""", "right")]
    [InlineData("""{"left":"chat"}""", "left")]   // right is still chat
    [InlineData("""{"right":"game"}""", "right")] // left is still game
    [InlineData("""{"left":"mic"}""", "left")]
    [InlineData("""{"right":"mic"}""", "right")]
    [InlineData("""{"left":"mic","right":"mic"}""", "left")]
    public async Task Invalid_pairs_are_400(string body, string field)
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var p = await Problem(await c.PutAsync("/api/v1/chatmix", JsonBody(body)), 400, "validation_failed");
        Assert.NotNull(p["errors"]![field]);
        var cm = await Read<ChatMix>(await c.GetAsync("/api/v1/chatmix")); // nothing changed
        Assert.Equal(ApiChannelId.Game, cm.Left);
        Assert.Equal(ApiChannelId.Chat, cm.Right);
    }

    [Theory]
    [InlineData("""{"left":"stream"}""")]
    [InlineData("""{"left":"nope","right":"game"}""")]
    [InlineData("""{"right":3}""")]
    public async Task Unknown_channel_values_are_400_bad_request(string body)
    {
        using var host = new ApiTestHost();
        await Problem(await host.Client().PutAsync("/api/v1/chatmix", JsonBody(body)), 400, "bad_request");
    }

    [Fact]
    public async Task Empty_update_is_400_and_a_bad_balance_does_not_change_the_pair()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await Problem(await c.PutAsync("/api/v1/chatmix", JsonBody("{}")), 400, "validation_failed");
        await Problem(await c.PutAsync("/api/v1/chatmix", JsonBody("""{"left":"chat","right":"media","balance":2}""")), 400, "validation_failed");
        Assert.Equal(ApiChannelId.Game, (await Read<ChatMix>(await c.GetAsync("/api/v1/chatmix"))).Left);
    }

    [Fact]
    public async Task Pair_survives_a_settings_export_and_restore()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await c.PutAsync("/api/v1/chatmix", JsonBody("""{"left":"aux","right":"media","balance":-0.5}"""));
        var exported = JsonNode.Parse(await c.GetStringAsync("/api/v1/settings"))!["document"]!.ToJsonString();
        await c.PutAsync("/api/v1/chatmix", JsonBody("""{"left":"game","right":"chat","balance":0}"""));
        var restored = await c.PutAsync("/api/v1/settings", JsonBody("{\"document\":" + exported + "}"));
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        var cm = await Read<ChatMix>(await c.GetAsync("/api/v1/chatmix"));
        Assert.Equal(ApiChannelId.Aux, cm.Left);
        Assert.Equal(ApiChannelId.Media, cm.Right);
        Assert.Equal(-0.5, cm.Balance);
    }

    // ---------- events ----------

    [Fact]
    public async Task Pair_change_sends_chatmix_updated_with_left_and_right_matching_the_schema()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var client = host.Server.CreateWebSocketClient();
        client.SubProtocols.Add("audiomixer.bearer");
        client.SubProtocols.Add(ApiTestHost.Token);
        using var ws = await client.ConnectAsync(new Uri($"ws://127.0.0.1:{ApiTestHost.Port}/api/v1/events?meters=false"), CancellationToken.None);
        var schema = Json.Schema.JsonSchema.FromText(File.ReadAllText(Path.Combine(ApiAssert.RepoRoot(Path.Combine(Path.GetDirectoryName(Here())!, "Api", "x.cs")), "api", "events.schema.json")));

        async Task<JsonObject> Next()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var buf = new byte[64 * 1024];
            using var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do { r = await ws.ReceiveAsync(buf, cts.Token); ms.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
            var node = JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray()))!;
            Assert.True(schema.Evaluate(node).IsValid, "Event does not match the schema: " + node.ToJsonString());
            return node.AsObject();
        }

        var snapshot = await Next();
        Assert.Equal("game", snapshot["data"]!["chatMix"]!["left"]!.GetValue<string>());
        var v0 = snapshot["version"]!.GetValue<long>();

        await c.PutAsync("/api/v1/chatmix", JsonBody("""{"left":"chat","right":"media","balance":0.5}"""));
        JsonObject? chatmix = null;
        var versions = new List<long>();
        for (var i = 0; i < 3 && chatmix is null; i++)
        {
            var e = await Next();
            versions.Add(e["version"]!.GetValue<long>());
            if (e["type"]!.GetValue<string>() == "chatmix.updated") chatmix = e;
        }
        Assert.NotNull(chatmix);
        Assert.Equal("chat", chatmix!["data"]!["left"]!.GetValue<string>());
        Assert.Equal("media", chatmix["data"]!["right"]!.GetValue<string>());
        Assert.Equal(Enumerable.Range(1, versions.Count).Select(i => v0 + i), versions);
    }
}
