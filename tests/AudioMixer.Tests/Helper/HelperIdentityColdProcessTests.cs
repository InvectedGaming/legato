using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;

namespace AudioMixer.Tests.Helper;

/// <summary>
/// Regression test for "forbidden" for the installing user (2026-10-12): the helper read the client SID with
/// RunAsClient + WindowsIdentity.GetCurrent. Clients connect at Identification level, and while the service thread
/// impersonates an Identification token every file open fails. In the fresh service process WindowsIdentity's
/// dependencies (System.Collections, ...) were not loaded yet, so the first load happened inside the impersonation window,
/// failed with FileNotFoundException, was swallowed, and the SID came back null: every client was refused, forever (a
/// failed assembly load is cached). Tests running inside this process never saw it, because xunit had loaded those
/// assemblies long before. This test runs the check in a separate, cold process (AudioMixer.IdentityProbe).
/// </summary>
public class HelperIdentityColdProcessTests
{
    /// <summary>
    /// The probe's build output. Both build layouts put it at this test assembly's folder with the project folder name swapped:
    /// default <c>tests\AudioMixer.Tests\bin\cfg\tfm</c> becomes <c>tests\AudioMixer.IdentityProbe\bin\cfg\tfm</c>, and with
    /// --artifacts-path <c>artifacts\bin\AudioMixer.Tests\pivot</c> becomes <c>artifacts\bin\AudioMixer.IdentityProbe\pivot</c>.
    /// (The old lookup counted folders up from the default layout, so it always failed under --artifacts-path.)
    /// </summary>
    private static string ProbeExe()
    {
        var parts = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar).Split(Path.DirectorySeparatorChar);
        var i = Array.LastIndexOf(parts, "AudioMixer.Tests");
        Assert.True(i >= 0, "unexpected test output folder: " + AppContext.BaseDirectory);
        parts[i] = "AudioMixer.IdentityProbe";
        var exe = Path.Combine(string.Join(Path.DirectorySeparatorChar, parts), "AudioMixer.IdentityProbe.exe");
        Assert.True(File.Exists(exe), "probe not built: " + exe);
        return exe;
    }

    [Fact]
    public async Task A_cold_server_process_reads_the_identification_level_clients_sid()
    {
        var name = "audiomixer.test.cold." + Guid.NewGuid().ToString("n");
        using var probe = Process.Start(new ProcessStartInfo(ProbeExe(), name)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        try
        {
            Assert.Equal("ready", await probe.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                await client.ConnectAsync(10000);
                await client.WriteAsync(new byte[] { 1 });
                await client.FlushAsync();
                var line = await probe.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal("sid=" + WindowsIdentity.GetCurrent().User!.Value, line);
            }
            Assert.True(probe.WaitForExit(10000));
            Assert.Equal(0, probe.ExitCode);
        }
        finally
        {
            if (!probe.HasExited) probe.Kill();
        }
    }
}
