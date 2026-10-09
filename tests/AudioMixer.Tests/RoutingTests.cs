using AudioMixer.Engine.Backends;
using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Routing;

namespace AudioMixer.Tests;

/// <summary>Routing logic against a fake policy store. Never touches the real Windows per-app setting.</summary>
public class RoutingTests
{
    private sealed class FakePolicy : IAudioPolicyConfig
    {
        public readonly Dictionary<(uint, AudioFlow, AudioRole), string?> Store = new();
        public int ClearAllCalls;

        public void SetPersistedDefaultAudioEndpoint(uint pid, AudioFlow flow, AudioRole role, string? id) => Store[(pid, flow, role)] = id;
        public string? GetPersistedDefaultAudioEndpoint(uint pid, AudioFlow flow, AudioRole role) => Store.GetValueOrDefault((pid, flow, role));
        public void ClearAllPersistedApplicationDefaultEndpoints() { ClearAllCalls++; Store.Clear(); }
    }

    private static ChannelEndpointMap Map()
    {
        var eps = new List<EndpointInfo>();
        for (var i = 1; i <= 6; i++)
        {
            eps.Add(new($"{{0.0.0.00000000}}.{{render-{i}}}", $"Line {i} (Virtual Audio Cable)", $"Line {i}", "Virtual Audio Cable", null, EndpointFlow.Render, true));
            eps.Add(new($"{{0.0.1.00000000}}.{{capture-{i}}}", $"Line {i} (Virtual Audio Cable)", $"Line {i}", "Virtual Audio Cable", null, EndpointFlow.Capture, true));
        }
        return new VacBackend().Map(eps);
    }

    [Fact]
    public void Pack_and_unpack_device_ids()
    {
        const string id = "{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}";
        var packed = DeviceIdFormat.Pack(id, AudioFlow.Render);
        Assert.Equal(@"\\?\SWD#MMDEVAPI#{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}#{e6327cad-dcec-4949-ae8a-991e976a79d2}", packed);
        Assert.Equal(id, DeviceIdFormat.Unpack(packed));
        Assert.Equal(id, DeviceIdFormat.Unpack(DeviceIdFormat.Pack(id, AudioFlow.Capture)));
        Assert.Null(DeviceIdFormat.Unpack(""));
        Assert.Null(DeviceIdFormat.Unpack(null));
    }

    [Fact]
    public void Assign_sets_console_and_multimedia_render_to_channel_cable()
    {
        var policy = new FakePolicy();
        var router = new AppRouter(policy);
        var map = Map();
        router.Assign(1234, ChannelId.Chat, map);

        var expected = DeviceIdFormat.Pack("{0.0.0.00000000}.{render-2}", AudioFlow.Render);
        Assert.Equal(expected, policy.Store[(1234, AudioFlow.Render, AudioRole.Console)]);
        Assert.Equal(expected, policy.Store[(1234, AudioFlow.Render, AudioRole.Multimedia)]);
        Assert.False(policy.Store.ContainsKey((1234, AudioFlow.Render, AudioRole.Communications)));
        Assert.Equal(ChannelId.Chat, router.GetChannel(1234, map));
    }

    [Fact]
    public void Reset_clears_both_roles()
    {
        var policy = new FakePolicy();
        var router = new AppRouter(policy);
        var map = Map();
        router.Assign(5, ChannelId.Game, map);
        router.Reset(5);
        Assert.Null(policy.Store[(5, AudioFlow.Render, AudioRole.Console)]);
        Assert.Null(policy.Store[(5, AudioFlow.Render, AudioRole.Multimedia)]);
        Assert.Null(router.GetChannel(5, map));
    }

    [Fact]
    public void ResetAll_calls_clear_all()
    {
        var policy = new FakePolicy();
        new AppRouter(policy).ResetAll();
        Assert.Equal(1, policy.ClearAllCalls);
    }

    [Theory]
    [InlineData(ChannelId.Mic)]
    [InlineData(ChannelId.Stream)]
    public void Cannot_route_apps_to_mic_or_stream(ChannelId channel)
    {
        var policy = new FakePolicy();
        Assert.Throws<ArgumentException>(() => new AppRouter(policy).Assign(1, channel, Map()));
        Assert.Empty(policy.Store);
    }

    [Fact]
    public void App_pinned_to_non_mixer_device_has_no_channel()
    {
        var policy = new FakePolicy();
        policy.Store[(9, AudioFlow.Render, AudioRole.Multimedia)] = DeviceIdFormat.Pack("{0.0.0.00000000}.{speakers}", AudioFlow.Render);
        var router = new AppRouter(policy);
        Assert.Equal("{0.0.0.00000000}.{speakers}", router.GetAssignedEndpoint(9));
        Assert.Null(router.GetChannel(9, Map()));
    }

    [Fact]
    public void Unmapped_channel_throws_without_touching_policy()
    {
        var policy = new FakePolicy();
        var empty = ChannelEndpointMap.Empty("test", "none");
        Assert.Throws<InvalidOperationException>(() => new AppRouter(policy).Assign(1, ChannelId.Game, empty));
        Assert.Empty(policy.Store);
    }
}
