using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using AudioMixer.App.Api;
using AudioMixer.Helper.Protocol;
using Json.Schema;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests.Api;

/// <summary>Device-rename routes, capability flag, devices.renamed event and re-apply at start, with the helper missing or present (fake).</summary>
public class DeviceRenameApiTests
{
    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Without_helper_capability_is_false_and_rename_is_503_helper_unavailable()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        Assert.False((await Read<VersionInfo>(await c.GetAsync("/api/v1/version"))).Capabilities.DeviceRename);
        var names = await Read<DeviceNames>(await c.GetAsync("/api/v1/device-names"));
        Assert.False(names.HelperAvailable);
        var version = await Read<VersionInfo>(await c.GetAsync("/api/v1/version"));
        Assert.Equal(names.HelperError, version.DeviceRenameError); // the reason is on /version too
        Assert.Contains("publish-helper.ps1", names.HelperError);
        Assert.Contains("install-helper.ps1 -ManifestSha256", names.HelperError);
        Assert.Equal(6, names.Lines.Count);
        Assert.Equal(["game", "chat", "media", "aux", "mic", "streaming"], names.Lines.Select(l => l.Target));

        var p = await Problem(await c.PostAsync("/api/v1/channels/game/rename-device", Body("{}")), 503, ProblemCodes.HelperUnavailable);
        Assert.Contains("publish-helper.ps1", p["detail"]!.GetValue<string>());
        Assert.Contains("install-helper.ps1 -ManifestSha256", p["detail"]!.GetValue<string>());
        Assert.Empty(host.RenameHelper.Writer.Writes);
    }

    [Fact]
    public async Task Capability_turns_on_when_the_helper_answers()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        host.RenameHelper.Installed = true;
        var names = await Read<DeviceNames>(await c.GetAsync("/api/v1/device-names")); // pings
        Assert.True(names.HelperAvailable);
        Assert.Equal("fake", names.Method);
        Assert.Null(names.HelperError);
        var version = await Read<VersionInfo>(await c.GetAsync("/api/v1/version"));
        Assert.True(version.Capabilities.DeviceRename);
        Assert.Null(version.DeviceRenameError);
    }

    [Fact]
    public async Task A_helper_that_refuses_this_account_reports_why_on_version()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        host.RenameHelper.Installed = true;
        host.RenameHelper.Refuses = true;
        var names = await Read<DeviceNames>(await c.GetAsync("/api/v1/device-names")); // pings
        Assert.False(names.HelperAvailable);
        var version = await Read<VersionInfo>(await c.GetAsync("/api/v1/version"));
        Assert.False(version.Capabilities.DeviceRename);
        Assert.Contains("refused this account (forbidden)", version.DeviceRenameError);
        Assert.Contains("audiomixer helper", version.DeviceRenameError);
    }

    [Fact]
    public async Task Rename_channel_renames_both_endpoints_with_the_display_name()
    {
        using var host = new ApiTestHost { HelperInstalled = true };
        var c = host.Client();
        await c.PatchAsync("/api/v1/channels/game", Body("""{"name":"Games"}"""));
        var r = await c.PostAsync("/api/v1/channels/game/rename-device", Body("{}"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var res = await Read<DeviceRenameResult>(r);
        Assert.Equal((1, "game", "Games"), (res.Line, res.Target, res.Name));
        Assert.Equal([StreamDirection.Render, StreamDirection.Capture], res.Endpoints.Select(e => e.Direction));
        Assert.All(res.Endpoints, e => Assert.Equal(("Line 1", "Games"), (e.PreviousName, e.Name)));
        Assert.Equal([(FakeEndpoints.VacRender(1), "Games"), (FakeEndpoints.VacCapture(1), "Games")], host.RenameHelper.Writer.Writes);

        var line = res.DeviceNames.Lines.Single(l => l.Line == 1);
        Assert.Equal(("Games", "Games", "Games", true), (line.PlaybackName, line.RecordingName, line.AppliedName, line.UpToDate));
        // The mapping survives the rename (wave-filter fallback) and shows the new Windows name.
        var game = await Read<Channel>(await c.GetAsync("/api/v1/channels/game"));
        Assert.True(game.VirtualDevice.Mapped);
        Assert.Equal("Games (Virtual Audio Cable)", game.VirtualDevice.AppEndpoint);
        // Persisted for re-apply.
        var settings = await Read<SettingsInfo>(await c.GetAsync("/api/v1/settings"));
        Assert.Equal("Games", settings.Document.GetProperty("windowsDeviceNames").GetProperty("1").GetString());
    }

    [Fact]
    public async Task Rename_with_explicit_name_then_restore()
    {
        using var host = new ApiTestHost { HelperInstalled = true };
        var c = host.Client();
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/api/v1/master/streaming/rename-device", Body("""{"name":"OBS Mix"}"""))).StatusCode);
        Assert.Equal("OBS Mix (Virtual Audio Cable)", (await Read<Master>(await c.GetAsync("/api/v1/master"))).Streaming.VirtualDevice!.RecordingEndpoint);

        var r = await Read<DeviceRenameResult>(await c.PostAsync("/api/v1/master/streaming/rename-device", Body("""{"restore":true}""")));
        Assert.Equal("Line 6", r.Name);
        var line = r.DeviceNames.Lines.Single(l => l.Line == 6);
        Assert.Equal(("Line 6", null), (line.PlaybackName, line.AppliedName));
        Assert.Empty(host.RenameHelper.Originals.All());

        // Restoring a line that was never renamed is a no-op, not an error.
        var again = await Read<DeviceRenameResult>(await c.PostAsync("/api/v1/channels/chat/rename-device", Body("""{"restore":true}""")));
        Assert.Empty(again.Endpoints);
    }

    [Theory]
    [InlineData("""{"name":"Line 3"}""")]
    [InlineData("""{"name":"a/b"}""")]
    [InlineData("""{"name":"   "}""")]
    [InlineData("""{"name":"123456789012345678901234567890123"}""")]
    [InlineData("""{"name":"Game","restore":true}""")]
    public async Task Invalid_rename_requests_are_400(string json)
    {
        using var host = new ApiTestHost { HelperInstalled = true };
        await Problem(await host.Client().PostAsync("/api/v1/channels/chat/rename-device", Body(json)), 400, ProblemCodes.ValidationFailed);
        Assert.Empty(host.RenameHelper.Writer.Writes);
    }

    [Fact]
    public async Task Display_name_too_long_for_windows_is_400_and_unknown_channel_404()
    {
        using var host = new ApiTestHost { HelperInstalled = true };
        var c = host.Client();
        await c.PatchAsync("/api/v1/channels/aux", Body("""{"name":"A display name of thirty-six chars!!"}"""));
        var p = await Problem(await c.PostAsync("/api/v1/channels/aux/rename-device", Body("{}")), 400, ProblemCodes.ValidationFailed);
        Assert.True(p["errors"]!.AsObject().ContainsKey("name")); // the derived name is the invalid field
        await Problem(await c.PostAsync("/api/v1/channels/stream/rename-device", Body("{}")), 404, ProblemCodes.NotFound);
    }

    [Fact]
    public async Task Helper_failure_is_502_and_rate_limit_is_429()
    {
        using var host = new ApiTestHost { HelperInstalled = true };
        var c = host.Client();
        host.RenameHelper.Writer.Fail = true;
        await Problem(await c.PostAsync("/api/v1/channels/media/rename-device", Body("""{"name":"Music"}""")), 502, ProblemCodes.HelperFailed);
        host.RenameHelper.Writer.Fail = false;
        HttpResponseMessage r;
        var n = 0;
        do r = await c.PostAsync("/api/v1/channels/media/rename-device", Body($$"""{"name":"Music {{n++}}"}"""));
        while (r.StatusCode == HttpStatusCode.OK && n < 50);
        await Problem(r, 429, ProblemCodes.RateLimited);
    }

    [Fact]
    public async Task Reapply_setting_can_be_changed()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        var r = await Read<DeviceNames>(await c.PatchAsync("/api/v1/device-names", Body("""{"reapplyOnStart":false}""")));
        Assert.False(r.ReapplyOnStart);
        await Problem(await c.PatchAsync("/api/v1/device-names", Body("""{"reapplyOnStart":"yes"}""")), 400, ProblemCodes.BadRequest);
    }

    [Fact]
    public async Task Stored_names_are_reapplied_at_start_when_windows_reset_them()
    {
        // Settings say Line 2 is "Voice"; Windows shows "Line 2" (as after a VAC update).
        using var host = new ApiTestHost { HelperInstalled = true, InitialSettingsJson = """{"windowsDeviceNames":{"2":"Voice"}}""" };
        var c = host.Client();
        await c.GetAsync("/api/v1/health"); // starts the host
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (host.RenameHelper.Writer.Writes.Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal([(FakeEndpoints.VacRender(2), "Voice"), (FakeEndpoints.VacCapture(2), "Voice")], host.RenameHelper.Writer.Writes);
        var names = await Read<DeviceNames>(await c.GetAsync("/api/v1/device-names"));
        Assert.True(names.Lines.Single(l => l.Line == 2).UpToDate);
    }

    [Fact]
    public async Task Reapply_is_skipped_when_disabled()
    {
        using var host = new ApiTestHost { HelperInstalled = true, InitialSettingsJson = """{"windowsDeviceNames":{"2":"Voice"},"reapplyDeviceNames":false}""" };
        var c = host.Client();
        var names = await Read<DeviceNames>(await c.GetAsync("/api/v1/device-names"));
        await Task.Delay(500);
        Assert.Empty(host.RenameHelper.Writer.Writes);
        Assert.False(names.Lines.Single(l => l.Line == 2).UpToDate);
    }

    [Fact]
    public async Task Rename_emits_devices_renamed_and_channel_updated_events_matching_the_schema()
    {
        using var host = new ApiTestHost { HelperInstalled = true };
        var c = host.Client();
        await c.GetAsync("/api/v1/device-names"); // helper status settles before we subscribe
        var schema = JsonSchema.FromText(File.ReadAllText(Path.Combine(RepoRoot(), "api", "events.schema.json")));
        var ws = host.Server.CreateWebSocketClient();
        ws.SubProtocols.Add("audiomixer.bearer");
        ws.SubProtocols.Add(ApiTestHost.Token);
        using var socket = await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{ApiTestHost.Port}/api/v1/events?meters=false"), CancellationToken.None);
        var snap = await Receive(socket, schema);
        Assert.True(snap["data"]!["deviceNames"]!["helperAvailable"]!.GetValue<bool>());

        await c.PostAsync("/api/v1/channels/chat/rename-device", Body("""{"name":"Discord"}"""));
        var seen = new List<JsonObject>();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!(seen.Any(e => e["type"]!.GetValue<string>() == ApiEvents.DevicesRenamed) && seen.Any(e => e["type"]!.GetValue<string>() == ApiEvents.ChannelUpdated)))
        {
            Assert.True(DateTime.UtcNow < deadline, "No devices.renamed/channel.updated in time: " + string.Join(", ", seen.Select(e => e["type"])));
            seen.Add(await Receive(socket, schema));
        }
        var renamed = seen.Last(e => e["type"]!.GetValue<string>() == ApiEvents.DevicesRenamed);
        var chat = renamed["data"]!["lines"]!.AsArray().Single(l => l!["line"]!.GetValue<int>() == 2)!;
        Assert.Equal("Discord", chat["appliedName"]!.GetValue<string>());
        var updated = seen.Last(e => e["type"]!.GetValue<string>() == ApiEvents.ChannelUpdated);
        Assert.Equal("Discord (Virtual Audio Cable)", updated["data"]!["virtualDevice"]!["appEndpoint"]!.GetValue<string>());
        // Versions stay gap-free.
        var versions = seen.Select(e => e["version"]!.GetValue<long>()).ToList();
        Assert.Equal(Enumerable.Range(0, versions.Count).Select(i => snap["version"]!.GetValue<long>() + 1 + i), versions);
    }

    private static async Task<JsonObject> Receive(WebSocket ws, JsonSchema schema)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buf = new byte[128 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await ws.ReceiveAsync(buf, cts.Token);
            ms.Write(buf, 0, r.Count);
        } while (!r.EndOfMessage);
        var node = JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray()))!;
        Assert.True(schema.Evaluate(node).IsValid, "Event does not match events.schema.json: " + node.ToJsonString()[..Math.Min(500, node.ToJsonString().Length)]);
        return node.AsObject();
    }

    [Fact]
    public void Helper_error_codes_map_to_problem_statuses()
    {
        Assert.True(DeviceRenameApi.TryMapProblem(new Engine.DeviceNames.HelperRejectedException(HelperErrors.NotVac, "x"), out var s, out var code));
        Assert.Equal((409, ProblemCodes.Conflict), (s, code));
        Assert.True(DeviceRenameApi.TryMapProblem(new Engine.DeviceNames.HelperUnavailableException("x"), out s, out code));
        Assert.Equal((503, ProblemCodes.HelperUnavailable), (s, code));
        Assert.False(DeviceRenameApi.TryMapProblem(new InvalidOperationException(), out _, out _));
    }
}
