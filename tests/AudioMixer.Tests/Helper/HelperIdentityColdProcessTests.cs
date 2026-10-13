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
    private static string ProbeExe()
    {
        // tests\AudioMixer.Tests\bin\<cfg>\<tfm>\  ->  tests\AudioMixer.IdentityProbe\bin\<cfg>\<tfm>\
        var here = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var tfm = Path.GetFileName(here);
        var cfg = Path.GetFileName(Path.GetDirectoryName(here)!);
        var testsDir = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(here)!)!)!)!;
        var exe = Path.Combine(testsDir, "AudioMixer.IdentityProbe", "bin", cfg, tfm, "AudioMixer.IdentityProbe.exe");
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
