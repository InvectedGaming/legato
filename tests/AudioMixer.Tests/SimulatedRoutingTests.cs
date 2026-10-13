using System.Text;
using System.Text.Json.Nodes;
using AudioMixer.App;
using AudioMixer.App.Api;
using AudioMixer.Engine.Routing;
using AudioMixer.Tests.Api;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests;

/// <summary>
/// Simulated routing (--fake-routing, implied by --no-audio): a dev instance keeps routes in memory and never reaches
/// the real Windows per-app setting. None of these tests construct WindowsAudioPolicyConfig.
/// </summary>
public class SimulatedRoutingTests
{
    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public void Store_keeps_sets_in_memory_and_clears()
    {
        var p = new SimulatedAudioPolicyConfig();
        Assert.Null(p.GetPersistedDefaultAudioEndpoint(1, AudioFlow.Render, AudioRole.Multimedia));
        p.SetPersistedDefaultAudioEndpoint(1, AudioFlow.Render, AudioRole.Multimedia, "dev-a");
        p.SetPersistedDefaultAudioEndpoint(1, AudioFlow.Render, AudioRole.Console, "dev-a");
        Assert.Equal("dev-a", p.GetPersistedDefaultAudioEndpoint(1, AudioFlow.Render, AudioRole.Multimedia));
        Assert.Null(p.GetPersistedDefaultAudioEndpoint(2, AudioFlow.Render, AudioRole.Multimedia));
        p.SetPersistedDefaultAudioEndpoint(1, AudioFlow.Render, AudioRole.Console, null);
        Assert.Equal(1, p.Count);
        p.ClearAllPersistedApplicationDefaultEndpoints();
        Assert.Equal(0, p.Count);
    }

    [Theory]
    [InlineData(new[] { "--no-audio" }, true)]
    [InlineData(new[] { "--fake-routing" }, true)]
    [InlineData(new[] { "--no-audio", "--fake-routing" }, true)]
    [InlineData(new string[0], false)]
    public void No_audio_implies_simulated_routing(string[] args, bool simulated)
    {
        var o = new MixerHostOptions();
        var normalized = MixerHostOptions.NormalizeArgs(args);
        foreach (var a in normalized)
        {
            if (a == "--AudioMixer:Audio=false") o.Audio = false;
            else if (a == "--AudioMixer:FakeRouting=true") o.FakeRouting = true;
            else Assert.Fail($"Unexpected mapping {a}");
        }
        Assert.Equal(simulated, o.RoutingSimulated);
        if (simulated) Assert.IsType<SimulatedAudioPolicyConfig>(o.CreateRoutingStore()); // never the Windows store
    }

    [Fact]
    public async Task Version_reports_routing_simulated()
    {
        using (var real = new ApiTestHost())
            Assert.False((await Read<VersionInfo>(await real.Client().GetAsync("/api/v1/version"))).RoutingSimulated);
        using var sim = new ApiTestHost { SimulatedRouting = true };
        Assert.True((await Read<VersionInfo>(await sim.Client().GetAsync("/api/v1/version"))).RoutingSimulated);
    }

    [Fact]
    public async Task Routes_are_reported_in_sessions_but_not_saved_to_settings()
    {
        using var host = new ApiTestHost { SimulatedRouting = true };
        var c = host.Client();
        var url = $"/api/v1/sessions/{FakeSessions.GamePid}/route";

        var routed = await Read<App.Api.AppSession>(await c.PutAsync(url, Json("""{"channel":"chat"}""")));
        Assert.Equal(SessionRoute.Channel, routed.Route);
        Assert.Equal(ApiChannelId.Chat, routed.Channel);
        var listed = await Read<List<App.Api.AppSession>>(await c.GetAsync("/api/v1/sessions"));
        Assert.Equal(ApiChannelId.Chat, listed.Single(s => s.Pid == FakeSessions.GamePid).Channel);
        Assert.Equal(2, host.SimulatedPolicy.Count); // console + multimedia, in memory
        Assert.Empty(host.Policy.Store); // the stand-in for the real store was never called

        var settings = JsonNode.Parse(await (await c.GetAsync("/api/v1/settings")).Content.ReadAsStringAsync())!["document"]!.AsObject();
        var assignments = settings.FirstOrDefault(p => string.Equals(p.Key, "appAssignments", StringComparison.OrdinalIgnoreCase)).Value;
        Assert.NotNull(assignments);
        Assert.Empty(assignments!.AsObject());

        var reset = await Read<App.Api.AppSession>(await c.DeleteAsync(url));
        Assert.Null(reset.Channel);
        Assert.Equal(0, host.SimulatedPolicy.Count);
    }
}
