using AudioMixer.Engine.Backends;
using AudioMixer.Engine.Devices;
using AudioMixer.Engine.Model;

namespace AudioMixer.Tests;

public class VacBackendTests
{
    private const string VacPath = @"\\?\root#{83ed7f0e-2028-4956-b0b4-39c76fdaef1d}#0000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\wave";

    // Endpoint GUIDs deliberately random: mapping must not depend on them.
    private static EndpointInfo Vac(EndpointFlow flow, int line, bool active = true, string? friendly = null, string? desc = null) =>
        new($"{{0.0.{(flow == EndpointFlow.Render ? 0 : 1)}.00000000}}.{{{Guid.NewGuid()}}}",
            friendly ?? $"Line {line} (Virtual Audio Cable)",
            desc ?? $"Line {line}", "Virtual Audio Cable", VacPath + line, flow, active);

    private static List<EndpointInfo> FullVac()
    {
        var list = new List<EndpointInfo>();
        for (var i = 1; i <= 6; i++)
        {
            list.Add(Vac(EndpointFlow.Render, i));
            list.Add(Vac(EndpointFlow.Capture, i));
            list.Add(Vac(EndpointFlow.Capture, i, active: false, desc: $"Mic {i}", friendly: $"Mic {i} (Virtual Audio Cable)"));
        }
        list.Add(new EndpointInfo("{0.0.0.00000000}.{aaaa}", "Headphones (2- Arctis Nova 7 Gen 2)", "Headphones", "Arctis Nova 7 Gen 2", @"\\?\usb#vid_1038", EndpointFlow.Render, true));
        list.Add(new EndpointInfo("{0.0.1.00000000}.{bbbb}", "Microphone (3- HyperX SoloCast)", "Microphone", "HyperX SoloCast", @"\\?\usb#vid_0951", EndpointFlow.Capture, true));
        return list;
    }

    [Fact]
    public void Maps_all_six_channels_to_their_lines()
    {
        var eps = FullVac();
        var map = new VacBackend().Map(eps);
        Assert.Empty(map.Problems);
        foreach (var (ch, line) in VacBackend.DefaultLines)
        {
            var c = map.Get(ch)!;
            Assert.True(c.IsComplete, ch.ToString());
            Assert.Equal(line, c.Line);
            Assert.Equal($"Line {line}", c.Render!.DeviceDescription);
            Assert.Equal(EndpointFlow.Render, c.Render.Flow);
            Assert.Equal($"Line {line}", c.Capture!.DeviceDescription);
            Assert.Equal(EndpointFlow.Capture, c.Capture.Flow);
        }
    }

    [Fact]
    public void Real_devices_are_not_owned_and_excluded()
    {
        var eps = FullVac();
        var map = new VacBackend().Map(eps);
        Assert.DoesNotContain("{0.0.0.00000000}.{aaaa}", map.AllEndpointIds);
        var outs = DeviceResolver.RealDevices(eps, EndpointFlow.Render, map.AllEndpointIds);
        Assert.Single(outs);
        Assert.Equal("Headphones (2- Arctis Nova 7 Gen 2)", outs[0].FriendlyName);
    }

    [Fact]
    public void Renamed_endpoint_still_maps_by_device_description()
    {
        var eps = FullVac();
        var idx = eps.FindIndex(e => e.Flow == EndpointFlow.Render && e.DeviceDescription == "Line 1");
        eps[idx] = eps[idx] with { FriendlyName = "Game (my rename)" };
        var map = new VacBackend().Map(eps);
        Assert.Equal("Game (my rename)", map.Get(ChannelId.Game)!.Render!.FriendlyName);
    }

    [Fact]
    public void Identifies_vac_by_device_path_even_without_interface_name()
    {
        var e = Vac(EndpointFlow.Render, 3) with { InterfaceName = null };
        Assert.True(new VacBackend().Owns(e));
        Assert.Equal(3, VacBackend.LineNumber(e));
    }

    [Fact]
    public void Identifies_vac_by_interface_name_without_device_path()
    {
        var e = Vac(EndpointFlow.Capture, 2) with { DevicePath = null };
        Assert.True(new VacBackend().Owns(e));
    }

    [Fact]
    public void Falls_back_to_friendly_name_when_description_missing()
    {
        var e = Vac(EndpointFlow.Render, 4) with { DeviceDescription = null };
        Assert.Equal(4, VacBackend.LineNumber(e));
    }

    [Fact]
    public void Mic_and_spdif_endpoints_are_not_lines()
    {
        var e = Vac(EndpointFlow.Capture, 1, desc: "Mic 1");
        Assert.Null(VacBackend.LineNumber(e));
        Assert.Null(VacBackend.LineNumber(Vac(EndpointFlow.Capture, 1, desc: "S/PDIF 1")));
    }

    [Fact]
    public void Missing_line_reports_problem_and_incomplete_channel()
    {
        var eps = FullVac().Where(e => !(e.DeviceDescription == "Line 6" && e.Flow == EndpointFlow.Render)).ToList();
        var map = new VacBackend().Map(eps);
        Assert.False(map.Get(ChannelId.Stream)!.IsComplete);
        Assert.Contains(map.Problems, p => p.Contains("Line 6") && p.Contains("render"));
        Assert.True(map.Get(ChannelId.Game)!.IsComplete);
    }

    [Fact]
    public void Prefers_active_endpoint_when_duplicate_line()
    {
        var eps = FullVac();
        eps.Insert(0, Vac(EndpointFlow.Render, 1, active: false));
        var map = new VacBackend().Map(eps);
        Assert.True(map.Get(ChannelId.Game)!.Render!.IsActive);
    }

    [Fact]
    public void No_vac_installed()
    {
        var map = new VacBackend().Map(FullVac().Where(e => !e.FriendlyName.Contains("Virtual")).ToList());
        Assert.Empty(map.Channels);
        Assert.Single(map.Problems);
    }

    [Fact]
    public void Custom_line_assignment_is_honoured()
    {
        var lines = new Dictionary<ChannelId, int>(VacBackend.DefaultLines) { [ChannelId.Game] = 4, [ChannelId.Aux] = 1 };
        var map = new VacBackend(lines).Map(FullVac());
        Assert.Equal("Line 4", map.Get(ChannelId.Game)!.Render!.DeviceDescription);
        Assert.Equal(ChannelId.Aux, map.ChannelForRenderId(map.Get(ChannelId.Aux)!.Render!.Id));
    }

    [Fact]
    public void Renamed_line_endpoints_map_by_their_wave_filter_path()
    {
        // As on a real VAC 4.71 install after the rename helper wrote "Game"/"Chat": the description no longer says
        // "Line N", but the device path ends in \wave<N>_r_rt or \wave<N>_c_rt. Mic N / S/PDIF N share the capture filter.
        var eps = new List<EndpointInfo>();
        string P(int n, char side) => $"{{2}}.{VacPath[..^4]}wave{n}_{side}_rt";
        for (var i = 1; i <= 6; i++)
        {
            var name = i switch { 1 => "Game", 2 => "Chat", _ => $"Line {i}" };
            eps.Add(new($"{{0.0.0.00000000}}.{{{Guid.NewGuid()}}}", $"{name} (Virtual Audio Cable)", name, "Virtual Audio Cable", P(i, 'r'), EndpointFlow.Render, true));
            eps.Add(new($"{{0.0.1.00000000}}.{{{Guid.NewGuid()}}}", $"{name} (Virtual Audio Cable)", name, "Virtual Audio Cable", P(i, 'c'), EndpointFlow.Capture, true));
            eps.Add(new($"{{0.0.1.00000000}}.{{{Guid.NewGuid()}}}", $"Mic {i} (Virtual Audio Cable)", $"Mic {i}", "Virtual Audio Cable", P(i, 'c'), EndpointFlow.Capture, false));
            eps.Add(new($"{{0.0.1.00000000}}.{{{Guid.NewGuid()}}}", $"S/PDIF {i} (Virtual Audio Cable)", $"S/PDIF {i}", "Virtual Audio Cable", P(i, 'c'), EndpointFlow.Capture, false));
        }
        var map = new VacBackend().Map(eps);
        Assert.Empty(map.Problems);
        Assert.Equal("Game", map.Get(ChannelId.Game)!.Render!.DeviceDescription);
        Assert.Equal("Game", map.Get(ChannelId.Game)!.Capture!.DeviceDescription);
        Assert.Equal("Chat", map.Get(ChannelId.Chat)!.Capture!.DeviceDescription);
        Assert.True(map.Get(ChannelId.Chat)!.IsComplete);
    }

    [Fact]
    public void Wave_path_fallback_needs_the_vac_driver_and_the_matching_side()
    {
        var notVac = new EndpointInfo("{0.0.0.00000000}.{x}", "Game (Other)", "Game", "Other", @"{2}.\?\root#media#0000#{x}\wave1_r_rt", EndpointFlow.Render, true);
        Assert.Null(VacBackend.LineNumber(notVac));
        var wrongSide = new EndpointInfo("{0.0.0.00000000}.{x}", "Game (Virtual Audio Cable)", "Game", "Virtual Audio Cable", $"{{2}}.{VacPath[..^4]}wave1_c_rt", EndpointFlow.Render, true);
        Assert.Null(VacBackend.LineNumber(wrongSide));
    }

    [Theory]
    [InlineData("Line \u0663")]       // Arabic-Indic 3
    [InlineData("Line \u0969")]       // Devanagari 3
    [InlineData("Line \uFF13")]       // fullwidth 3
    [InlineData("Line 99999999999")]  // overflow
    public void Non_ascii_digits_are_not_a_line_number_and_never_throw(string desc)
    {
        var e = new EndpointInfo("{0.0.0.00000000}.{x}", desc + " (Virtual Audio Cable)", desc, "Virtual Audio Cable", null, EndpointFlow.Render, true);
        Assert.Null(VacBackend.LineNumber(e));
        var noDesc = e with { DeviceDescription = "", FriendlyName = desc + " (Virtual Audio Cable)" };
        Assert.Null(VacBackend.LineNumber(noDesc));
        Assert.Null(VacBackend.LineNumber(e with { DeviceDescription = null! }));
        Assert.Equal(3, VacBackend.LineNumber(new EndpointInfo("{0.0.0.00000000}.{x}", "Line 3 (Virtual Audio Cable)", "Line 3", "Virtual Audio Cable", null, EndpointFlow.Render, true)));
    }

    [Fact]
    public void Non_ascii_digit_description_falls_back_to_the_device_path()
    {
        var path = $"{{2}}.{VacPath[..^4]}wave2_r_rt";
        var e = new EndpointInfo("{0.0.0.00000000}.{x}", "Line \u0663 (Virtual Audio Cable)", "Line \u0663", "Virtual Audio Cable", path, EndpointFlow.Render, true);
        Assert.Equal(2, VacBackend.LineNumber(e));
    }}

