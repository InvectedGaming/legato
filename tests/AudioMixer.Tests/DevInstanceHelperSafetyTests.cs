using AudioMixer.App;
using AudioMixer.App.Fixtures;
using AudioMixer.Engine.DeviceNames;
using AudioMixer.Helper.Protocol;

namespace AudioMixer.Tests;

/// <summary>
/// A dev/test instance must never reach the real rename helper (a SYSTEM service that renames real Windows audio devices):
/// --no-audio, --fake-routing and --fixture-devices each imply --no-rename-helper; --allow-rename-helper is the explicit opt-in.
/// </summary>
public class DevInstanceHelperSafetyTests
{
    private static MixerHostOptions Parse(params string[] args)
    {
        var o = new MixerHostOptions();
        foreach (var a in MixerHostOptions.NormalizeArgs(args))
        {
            switch (a)
            {
                case "--AudioMixer:Audio=false": o.Audio = false; break;
                case "--AudioMixer:FakeRouting=true": o.FakeRouting = true; break;
                case "--AudioMixer:FixtureDevices=true": o.FixtureDevices = true; break;
                case "--AudioMixer:NoRenameHelper=true": o.NoRenameHelper = true; break;
                case "--AudioMixer:AllowRenameHelper=true": o.AllowRenameHelper = true; break;
                default: Assert.Fail($"Unexpected mapping {a}"); break;
            }
        }
        return o;
    }

    [Theory]
    [InlineData(new string[0], null)]
    [InlineData(new[] { "--no-audio" }, "--no-audio")]
    [InlineData(new[] { "--fake-routing" }, "--fake-routing")]
    [InlineData(new[] { "--fixture-devices" }, "--fixture-devices")]
    [InlineData(new[] { "--no-rename-helper" }, "--no-rename-helper")]
    [InlineData(new[] { "--no-audio", "--fake-routing" }, "--no-audio")]
    [InlineData(new[] { "--no-audio", "--fixture-devices" }, "--fixture-devices")]
    [InlineData(new[] { "--no-audio", "--no-rename-helper" }, "--no-rename-helper")]
    public void Dev_flags_disable_the_helper(string[] args, string? reason)
    {
        var o = Parse(args);
        Assert.Equal(reason, o.RenameHelperDisabledReason);
        Assert.Equal(reason is not null, o.RenameHelperDisabled);
    }

    [Theory]
    [InlineData("--no-audio --allow-rename-helper")]
    [InlineData("--fake-routing --allow-rename-helper")]
    [InlineData("--allow-rename-helper")]
    public void Allow_flag_reenables_the_helper_for_no_audio_and_fake_routing(string combined)
    {
        var o = Parse(combined.Split(' '));
        Assert.Null(o.RenameHelperDisabledReason);
        Assert.False(o.RenameHelperDisabled);
    }

    [Theory]
    [InlineData(new[] { "--fixture-devices", "--allow-rename-helper" }, "--fixture-devices")]
    [InlineData(new[] { "--no-rename-helper", "--allow-rename-helper" }, "--no-rename-helper")]
    [InlineData(new[] { "--no-audio", "--no-rename-helper", "--allow-rename-helper" }, "--no-rename-helper")]
    public void Allow_flag_never_overrides_explicit_or_fixture_disable(string[] args, string reason)
    {
        var o = Parse(args);
        Assert.Equal(reason, o.RenameHelperDisabledReason);
    }

    [Fact]
    public async Task Disabled_client_reports_the_flag_and_never_sends()
    {
        var c = new DisabledRenameHelperClient("--no-audio");
        var ex = await Assert.ThrowsAsync<HelperUnavailableException>(() => c.SendAsync(HelperRequest.Ping()));
        Assert.StartsWith("disabled for dev instance (--no-audio)", ex.Message);
        Assert.StartsWith("disabled for dev instance (--no-audio)", DisabledRenameHelperClient.Describe("--no-audio"));
    }

    [Fact]
    public async Task Rename_service_surfaces_the_reason_as_status_error()
    {
        var svc = new DeviceRenameService(null!, new DisabledRenameHelperClient("--no-audio"), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var st = await svc.CheckAsync();
        Assert.False(st.Available);
        Assert.StartsWith("disabled for dev instance (--no-audio)", st.Error);
    }
}
