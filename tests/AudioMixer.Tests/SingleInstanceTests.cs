using System.Net;
using System.Net.Sockets;
using AudioMixer.App;

namespace AudioMixer.Tests;

public class SingleInstanceTests
{
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    [Fact]
    public void Mutex_name_is_per_user_and_per_port()
    {
        Assert.Equal("Local\audiomixer-47800", SingleInstance.MutexName(47800));
        Assert.NotEqual(SingleInstance.MutexName(47800), SingleInstance.MutexName(47801));
    }

    [Fact]
    public void Port_free_then_held_is_detected()
    {
        var port = FreePort();
        Assert.True(SingleInstance.IsPortFree(port));
        var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        try { Assert.False(SingleInstance.IsPortFree(port)); }
        finally { l.Stop(); }
    }

    [Fact]
    public void Health_body_shape_is_recognised()
    {
        Assert.True(SingleInstance.LooksLikeHealth("""{"status":"ok","version":3,"backend":"vac","problems":[],"streamsRunning":1,"streamsFailed":0,"uptimeSeconds":9}"""));
        Assert.False(SingleInstance.LooksLikeHealth("""{"status":"ok"}"""));
        Assert.False(SingleInstance.LooksLikeHealth("not json"));
        Assert.False(SingleInstance.LooksLikeHealth("[]"));
    }

    [Fact]
    public async Task Port_held_by_a_non_audiomixer_listener_is_PortBusy()
    {
        var port = FreePort();
        using var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        var accept = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await l.AcceptTcpClientAsync();
                var s = c.GetStream();
                var body = "hello";
                var bytes = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                await s.ReadAsync(new byte[2048]);
                await s.WriteAsync(bytes);
            }
        });
        Assert.Equal(StartupCheck.PortBusy, await SingleInstance.CheckAsync(port));
        l.Stop();
        try { await accept; } catch { /* listener stopped */ }
    }

    [Fact]
    public async Task Free_port_proceeds()
    {
        Assert.Equal(StartupCheck.Proceed, await SingleInstance.CheckAsync(FreePort()));
    }

    [Fact]
    public async Task Health_endpoint_of_a_running_instance_is_AlreadyRunning()
    {
        var port = FreePort();
        using var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        var accept = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await l.AcceptTcpClientAsync();
                var body = """{"status":"ok","version":1,"backend":"vac","problems":[],"streamsRunning":0,"streamsFailed":0,"uptimeSeconds":1}""";
                var bytes = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                var st = c.GetStream();
                await st.ReadAsync(new byte[2048]); // consume the request first, or the close can reset the reply
                await st.WriteAsync(bytes);
            }
        });
        Assert.Equal(StartupCheck.AlreadyRunning, await SingleInstance.CheckAsync(port));
        l.Stop();
        try { await accept; } catch { /* listener stopped */ }
    }
}
