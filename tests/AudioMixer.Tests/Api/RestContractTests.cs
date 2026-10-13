using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AudioMixer.App.Api;
using AudioMixer.Engine.Routing;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests.Api;

/// <summary>Happy paths and validation errors for every /api/v1 REST endpoint, against fakes.</summary>
public class RestContractTests
{
    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> Patch(HttpClient c, string url, string json) => c.PatchAsync(url, JsonBody(json));

    private static Task<HttpResponseMessage> Put(HttpClient c, string url, string json) => c.PutAsync(url, JsonBody(json));

    // ---------- meta ----------

    [Fact]
    public async Task Version_lists_capabilities_and_limits()
    {
        using var host = new ApiTestHost();
        var v = await Read<VersionInfo>(await host.Client().GetAsync("/api/v1/version"));
        Assert.Equal("1.0.0", v.Api);
        Assert.True(v.Capabilities.Channels && v.Capabilities.ChatMix && v.Capabilities.AppRouting && v.Capabilities.Meters);
        Assert.True(v.Capabilities.Eq && v.Capabilities.Presets && v.Capabilities.MicProcessing);
        Assert.False(v.Capabilities.DeviceRename);
        Assert.Equal(new[] { ApiChannelId.Game, ApiChannelId.Chat, ApiChannelId.Media, ApiChannelId.Aux, ApiChannelId.Mic }, v.Limits.ChannelIds);
        Assert.DoesNotContain(ApiChannelId.Mic, v.Limits.RoutableChannelIds);
        Assert.Equal(100, v.Limits.VolumeMax);
        Assert.Equal(40, v.Limits.NameMaxLength);
    }

    [Fact]
    public async Task Health_reports_ok_with_running_fake_engine()
    {
        using var host = new ApiTestHost();
        var r = await host.Client().GetAsync("/api/v1/health");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var h = await Read<Health>(r);
        Assert.Equal(HealthStatus.Ok, h.Status);
        Assert.Equal(8, h.StreamsRunning);
        Assert.Equal("Virtual Audio Cable", h.Backend);
    }

    [Fact]
    public async Task State_snapshot_has_every_section()
    {
        using var host = new ApiTestHost();
        var r = await host.Client().GetAsync("/api/v1/state");
        var s = await Read<State>(r);
        Assert.Equal(StateVersion(r), s.Version);
        Assert.Equal(new[] { ApiChannelId.Game, ApiChannelId.Chat, ApiChannelId.Media, ApiChannelId.Aux, ApiChannelId.Mic }, s.Channels.Select(c => c.Id));
        Assert.All(s.Channels, c => Assert.True(c.VirtualDevice.Mapped));
        Assert.Equal("Line 1 (Virtual Audio Cable)", s.Channels[0].VirtualDevice.AppEndpoint);
        Assert.Equal(5, s.Channels.Single(c => c.Id == ApiChannelId.Mic).VirtualDevice.Line);
        Assert.NotNull(s.Channels.Single(c => c.Id == ApiChannelId.Mic).Main);
        Assert.Null(s.Channels[0].Main);
        Assert.Equal(MixId.Streaming, s.Master.Streaming.Id);
        Assert.Equal(6, s.Master.Streaming.VirtualDevice!.Line);
        Assert.Equal(2, s.Sessions.Count);
        Assert.Equal(8, s.Engine.Streams.Count);
        // VAC endpoints are never offered as real devices.
        Assert.DoesNotContain(s.Devices.Outputs, d => d.Name.Contains("Virtual Audio Cable"));
        Assert.Equal(2, s.Devices.Outputs.Count);
        // Default name match picks the Arctis headphones even though Windows' default is the speakers.
        Assert.Equal(FakeEndpoints.Headphones, s.Devices.SelectedOutputId);
        Assert.True(s.Devices.Outputs.Single(d => d.Id == FakeEndpoints.Speakers).IsWindowsDefault);
    }

    [Fact]
    public async Task Engine_lists_streams_with_derived_drift()
    {
        using var host = new ApiTestHost();
        var e = await Read<EngineStatus>(await host.Client().GetAsync("/api/v1/engine"));
        var mon = e.Streams.Single(s => s.Id == "outputMonitor");
        Assert.Equal(StreamDirection.Render, mon.Direction);
        Assert.Equal("monitoring", mon.Target);
        Assert.Equal(20, mon.DriftPpm);
        Assert.Null(e.Streams.Single(s => s.Id == "captureGame").DriftPpm);
    }

    // ---------- channels ----------

    [Fact]
    public async Task Channels_list_and_get()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var list = await Read<List<Channel>>(await c.GetAsync("/api/v1/channels"));
        Assert.Equal(5, list.Count);
        var game = await Read<Channel>(await c.GetAsync("/api/v1/channels/game"));
        Assert.Equal("Game", game.Name);
        Assert.Equal(ChannelKind.Playback, game.Kind);
        Assert.True(game.Routable);
        Assert.Equal(0, game.Monitoring.GainDb);
    }

    [Theory]
    [InlineData("/api/v1/channels/stream")]
    [InlineData("/api/v1/channels/Game")]
    [InlineData("/api/v1/channels/nope")]
    public async Task Unknown_channel_is_404(string url)
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await Problem(await c.GetAsync(url), 404, "not_found");
        await Problem(await Patch(c, url, "{}"), 404, "not_found");
    }

    [Fact]
    public async Task Patch_channel_updates_faders_and_bumps_version()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var before = StateVersion(await c.GetAsync("/api/v1/state"));
        var r = await Patch(c, "/api/v1/channels/game", """{"monitoring":{"volume":50},"streaming":{"muted":true}}""");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var game = await Read<Channel>(r);
        Assert.Equal(50, game.Monitoring.Volume);
        Assert.Equal(-12, game.Monitoring.GainDb);
        Assert.True(game.Streaming.Muted);
        Assert.Equal(100, game.Streaming.Volume);
        Assert.Null(game.Effective.StreamingDb);
        Assert.Equal(-12, game.Effective.MonitoringDb);
        Assert.Equal(before + 1, StateVersion(r));
    }

    [Fact]
    public async Task Patch_channel_name_sets_and_resets()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var renamed = await Read<Channel>(await Patch(c, "/api/v1/channels/chat", """{"name":"  Discord  "}"""));
        Assert.Equal("Discord", renamed.Name);
        Assert.Equal("Chat", renamed.DefaultName);
        var reset = await Read<Channel>(await Patch(c, "/api/v1/channels/chat", """{"name":""}"""));
        Assert.Equal("Chat", reset.Name);
    }

    [Fact]
    public async Task Patch_mic_main_mutes_mic_everywhere()
    {
        using var host = new ApiTestHost();
        var mic = await Read<Channel>(await Patch(host.Client(), "/api/v1/channels/mic", """{"main":{"muted":true}}"""));
        Assert.True(mic.Main!.Muted);
        Assert.Null(mic.Effective.StreamingDb);
        Assert.Null(mic.Effective.MonitoringDb);
    }

    [Theory]
    [InlineData("""{"monitoring":{"volume":150}}""", "monitoring.volume")]
    [InlineData("""{"streaming":{"volume":-1}}""", "streaming.volume")]
    [InlineData("""{"main":{"volume":10}}""", "main")]
    [InlineData("""{"name":"12345678901234567890123456789012345678901"}""", "name")]
    public async Task Patch_channel_validation_errors(string body, string field)
    {
        using var host = new ApiTestHost();
        var p = await Problem(await Patch(host.Client(), "/api/v1/channels/game", body), 400, "validation_failed");
        Assert.NotNull(p["errors"]![field]);
    }

    [Theory]
    [InlineData("""{"volum":1}""")]
    [InlineData("""{"monitoring":{"volume":"loud"}}""")]
    [InlineData("""{"monitoring":""")]
    public async Task Patch_channel_bad_json_is_400(string body)
    {
        using var host = new ApiTestHost();
        await Problem(await Patch(host.Client(), "/api/v1/channels/game", body), 400, "bad_request");
    }

    [Fact]
    public async Task Non_json_body_is_415()
    {
        using var host = new ApiTestHost();
        var r = await host.Client().PatchAsync("/api/v1/channels/game", new StringContent("volume=1", Encoding.UTF8, "application/x-www-form-urlencoded"));
        await Problem(r, 415, "unsupported_media_type");
    }

    // ---------- master ----------

    [Fact]
    public async Task Master_get_and_patch()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var m = await Read<Master>(await c.GetAsync("/api/v1/master"));
        Assert.Equal(FakeEndpoints.Headphones, m.Monitoring.OutputDevice!.Id);
        Assert.False(m.Monitoring.Renameable);
        Assert.Equal(m.Streaming.DefaultName, m.Streaming.Name); // a fresh streaming name is its default
        var r = await Patch(c, "/api/v1/master", """{"monitoring":{"volume":50},"streaming":{"name":"OBS","muted":true}}""");
        var updated = await Read<Master>(r);
        Assert.Equal(50, updated.Monitoring.Fader.Volume);
        Assert.Equal("OBS", updated.Streaming.Name);
        Assert.True(updated.Streaming.Fader.Muted);
        Assert.Equal(m.Streaming.DefaultName, (await Read<Master>(await Patch(c, "/api/v1/master", """{"streaming":{"name":""}}"""))).Streaming.Name);
        // Master monitor at 50 = -12 dB lands in every channel's effective monitoring gain.
        var game = await Read<Channel>(await c.GetAsync("/api/v1/channels/game"));
        Assert.Equal(-12, game.Effective.MonitoringDb);
        Assert.Null(game.Effective.StreamingDb);
    }

    [Theory]
    [InlineData("""{"monitoring":{"name":"Phones"}}""", "monitoring.name")]
    [InlineData("""{"streaming":{"volume":101}}""", "streaming.volume")]
    public async Task Master_validation_errors(string body, string field)
    {
        using var host = new ApiTestHost();
        var p = await Problem(await Patch(host.Client(), "/api/v1/master", body), 400, "validation_failed");
        Assert.NotNull(p["errors"]![field]);
    }

    // ---------- chatmix ----------

    [Fact]
    public async Task ChatMix_put_computes_levels()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        Assert.Equal(0, (await Read<ChatMix>(await c.GetAsync("/api/v1/chatmix"))).Balance);
        var cm = await Read<ChatMix>(await Put(c, "/api/v1/chatmix", """{"balance":0.5}"""));
        Assert.Equal(0.5, cm.Balance);
        Assert.Equal(50, cm.GameLevel);
        Assert.Equal(100, cm.ChatLevel);
        var game = await Read<Channel>(await c.GetAsync("/api/v1/channels/game"));
        Assert.Equal(-6, game.Effective.MonitoringDb);
        Assert.Equal(0, game.Effective.StreamingDb); // ChatMix never touches streaming
    }

    [Theory]
    [InlineData("-1", 100, 0)]
    [InlineData("0", 100, 100)]
    [InlineData("1", 0, 100)]
    public async Task ChatMix_ends_and_centre(string balance, double gameLevel, double chatLevel)
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var cm = await Read<ChatMix>(await Put(c, "/api/v1/chatmix", "{\"balance\":" + balance + "}"));
        Assert.Equal(gameLevel, cm.GameLevel);
        Assert.Equal(chatLevel, cm.ChatLevel);
        var g = await Read<Channel>(await c.GetAsync("/api/v1/channels/game"));
        var ch = await Read<Channel>(await c.GetAsync("/api/v1/channels/chat"));
        Assert.Equal(gameLevel == 0, g.Effective.MonitoringDb is null); // null = true silence
        Assert.Equal(chatLevel == 0, ch.Effective.MonitoringDb is null);
        Assert.Equal(0, g.Effective.StreamingDb);
    }

    [Theory]
    [InlineData("""{"balance":1.5}""")]
    [InlineData("""{}""")]
    [InlineData("""{"balance":null}""")]
    public async Task ChatMix_validation_errors(string body)
    {
        using var host = new ApiTestHost();
        var p = await Problem(await Put(host.Client(), "/api/v1/chatmix", body), 400, "validation_failed");
        Assert.NotNull(p["errors"]!["balance"]);
    }

    // ---------- devices ----------

    [Fact]
    public async Task Devices_select_output_and_input()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var d = await Read<Devices>(await Put(c, "/api/v1/devices/output", $$"""{"id":"{{FakeEndpoints.Speakers}}"}"""));
        Assert.Equal(FakeEndpoints.Speakers, d.SelectedOutputId);
        Assert.True(d.Outputs.Single(o => o.Id == FakeEndpoints.Speakers).Selected);
        d = await Read<Devices>(await Put(c, "/api/v1/devices/input", $$"""{"id":"{{FakeEndpoints.Webcam}}"}"""));
        Assert.Equal(FakeEndpoints.Webcam, d.SelectedInputId);
        var master = await Read<Master>(await c.GetAsync("/api/v1/master"));
        Assert.Equal(FakeEndpoints.Speakers, master.Monitoring.OutputDevice!.Id);
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/api/v1/devices/refresh", null)).StatusCode);
    }

    [Fact]
    public async Task Devices_unknown_or_virtual_id_is_404_and_missing_id_is_400()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await Problem(await Put(c, "/api/v1/devices/output", """{"id":"{nope}"}"""), 404, "not_found");
        await Problem(await Put(c, "/api/v1/devices/output", $$"""{"id":"{{FakeEndpoints.VacRender(1)}}"}"""), 404, "not_found");
        await Problem(await Put(c, "/api/v1/devices/input", $$"""{"id":"{{FakeEndpoints.Headphones}}"}"""), 404, "not_found");
        await Problem(await Put(c, "/api/v1/devices/input", """{}"""), 400, "validation_failed");
    }

    // ---------- sessions ----------

    [Fact]
    public async Task Sessions_list_and_get()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var list = await Read<List<App.Api.AppSession>>(await c.GetAsync("/api/v1/sessions"));
        Assert.Equal(2, list.Count);
        var browser = await Read<App.Api.AppSession>(await c.GetAsync($"/api/v1/sessions/{FakeSessions.BrowserPid}"));
        Assert.Equal(SessionRoute.Default, browser.Route);
        Assert.Equal(ApiChannelId.Media, browser.PlayingOn.Single().Channel);
        Assert.Equal("Media", browser.PlayingOn.Single().Name);
        await Problem(await c.GetAsync("/api/v1/sessions/999"), 404, "not_found");
        await Problem(await c.GetAsync("/api/v1/sessions/abc"), 400, "bad_request");
    }

    [Fact]
    public async Task Route_and_reset_a_session_through_the_fake_policy()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var routed = await Read<App.Api.AppSession>(await Put(c, $"/api/v1/sessions/{FakeSessions.GamePid}/route", """{"channel":"game"}"""));
        Assert.Equal(SessionRoute.Channel, routed.Route);
        Assert.Equal(ApiChannelId.Game, routed.Channel);
        Assert.Equal(DeviceIdFormat.Pack(FakeEndpoints.VacRender(1), AudioFlow.Render),
            host.Policy.Store[(FakeSessions.GamePid, AudioFlow.Render, AudioRole.Multimedia)]);

        var reset = await Read<App.Api.AppSession>(await c.DeleteAsync($"/api/v1/sessions/{FakeSessions.GamePid}/route"));
        Assert.Equal(SessionRoute.Default, reset.Route);
        Assert.Null(reset.Channel);
        Assert.Null(host.Policy.Store[(FakeSessions.GamePid, AudioFlow.Render, AudioRole.Multimedia)]);
    }

    [Fact]
    public async Task Session_pinned_elsewhere_reports_other_device()
    {
        using var host = new ApiTestHost();
        host.Policy.SetPersistedDefaultAudioEndpoint(FakeSessions.GamePid, AudioFlow.Render, AudioRole.Multimedia,
            DeviceIdFormat.Pack(FakeEndpoints.Speakers, AudioFlow.Render));
        var s = await Read<App.Api.AppSession>(await host.Client().GetAsync($"/api/v1/sessions/{FakeSessions.GamePid}"));
        Assert.Equal(SessionRoute.OtherDevice, s.Route);
        Assert.Equal("Speakers (Realtek)", s.PinnedDevice);
    }

    [Fact]
    public async Task Route_validation_errors()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var url = $"/api/v1/sessions/{FakeSessions.GamePid}/route";
        await Problem(await Put(c, url, """{"channel":"mic"}"""), 400, "validation_failed");
        await Problem(await Put(c, url, """{}"""), 400, "validation_failed");
        await Problem(await Put(c, url, """{"channel":"stream"}"""), 400, "bad_request");
        await Problem(await Put(c, url, """{"channel":0}"""), 400, "bad_request");
        await Problem(await Put(c, "/api/v1/sessions/999/route", """{"channel":"game"}"""), 404, "not_found");
        await Problem(await c.DeleteAsync("/api/v1/sessions/999/route"), 404, "not_found");
        Assert.Empty(host.Policy.Store);
    }

    [Fact]
    public async Task Reset_all_routes_clears_the_fake_policy()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await Put(c, $"/api/v1/sessions/{FakeSessions.GamePid}/route", """{"channel":"chat"}""");
        var r = await c.PostAsync("/api/v1/sessions/reset-routes", null);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(1, host.Policy.ClearAllCalls);
        Assert.All(await Read<List<App.Api.AppSession>>(r), s => Assert.Equal(SessionRoute.Default, s.Route));
    }

    // ---------- settings ----------

    [Fact]
    public async Task Settings_export_and_restore()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await Patch(c, "/api/v1/channels/media", """{"name":"Music","monitoring":{"volume":30}}""");
        var exported = await Read<JsonObject>(await c.GetAsync("/api/v1/settings"));
        Assert.Equal(host.SettingsPath, exported["path"]!.GetValue<string>());
        var doc = exported["document"]!.DeepClone();

        await Patch(c, "/api/v1/channels/media", """{"name":"","monitoring":{"volume":90}}""");
        var r = await Put(c, "/api/v1/settings", new JsonObject { ["document"] = doc }.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var media = await Read<Channel>(await c.GetAsync("/api/v1/channels/media"));
        Assert.Equal("Music", media.Name);
        Assert.Equal(30, media.Monitoring.Volume);
    }

    [Theory]
    [InlineData("""{"document":5}""", 400, "bad_request")]       // wrong JSON type
    [InlineData("""{"document":[]}""", 400, "bad_request")]
    [InlineData("""{"document":null}""", 400, "validation_failed")] // missing
    [InlineData("""{}""", 400, "validation_failed")]
    [InlineData("""{"document":{"chatMix":"left"}}""", 400, "bad_request")]
    public async Task Settings_restore_validation(string body, int status, string code)
    {
        using var host = new ApiTestHost();
        await Problem(await Put(host.Client(), "/api/v1/settings", body), status, code);
    }

    // ---------- cross-cutting ----------

    [Fact]
    public async Task Cross_origin_and_foreign_host_are_403()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var req = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/channels/game") { Content = JsonBody("""{"monitoring":{"volume":1}}""") };
        req.Headers.Add("Origin", "http://evil.example");
        await Problem(await c.SendAsync(req), 403, "forbidden");

        var rebind = host.CreateClient(new() { BaseAddress = new Uri("http://attacker.example:" + ApiTestHost.Port) });
        await Problem(await rebind.GetAsync("/api/v1/state"), 403, "forbidden");

        var same = new HttpRequestMessage(HttpMethod.Get, "/api/v1/state");
        same.Headers.Add("Origin", ApiTestHost.BaseUri.ToString().TrimEnd('/'));
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(same)).StatusCode);
        Assert.Equal(100, (await Read<Channel>(await c.GetAsync("/api/v1/channels/game"))).Monitoring.Volume);
    }

    [Fact]
    public async Task Unknown_route_and_wrong_method_are_problems()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        await Problem(await c.GetAsync("/api/v1/nope"), 404, "not_found");
        await Problem(await c.DeleteAsync("/api/v1/state"), 405, "method_not_allowed");
    }

    [Fact]
    public async Task Events_endpoint_without_upgrade_is_400()
    {
        using var host = new ApiTestHost();
        await Problem(await host.Client().GetAsync("/api/v1/events"), 400, "bad_request");
    }
}
