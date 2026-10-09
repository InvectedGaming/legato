using System.Net.WebSockets;
using System.Text;
using AudioMixer.App.Api;
using Microsoft.Extensions.DependencyInjection;
using AppSession = AudioMixer.Engine.Routing.AppSession;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests.Api;

/// <summary>App sessions are polled only while a WebSocket client is subscribed; REST calls that need fresh data refresh once.</summary>
public class SessionPollingTests
{
    private static async Task<WebSocket> Connect(ApiTestHost host)
    {
        var client = host.Server.CreateWebSocketClient();
        client.SubProtocols.Add("audiomixer.bearer");
        client.SubProtocols.Add(ApiTestHost.Token);
        return await client.ConnectAsync(new Uri($"ws://127.0.0.1:{ApiTestHost.Port}/api/v1/events?meters=false"), CancellationToken.None);
    }

    private static async Task<string> NextText(WebSocket ws, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await ws.ReceiveAsync(buf, cts.Token);
            ms.Write(buf, 0, r.Count);
        } while (!r.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for: " + what);
            await Task.Delay(20);
        }
    }

    private static AppSession Extra(uint pid) => new(pid, "player", "Player", true, new[] { FakeEndpoints.Speakers });

    [Fact]
    public async Task No_polling_without_websocket_clients()
    {
        using var host = new ApiTestHost { SessionPollMs = 50 };
        host.Client(); // starts the host
        var tracker = host.Services.GetRequiredService<StateTracker>();
        await Task.Delay(100);
        var calls = host.Sessions.Calls;
        await Task.Delay(500); // ten poll intervals
        Assert.Equal(calls, host.Sessions.Calls);
        Assert.False(tracker.SessionPollingActive);
    }

    [Fact]
    public async Task Polling_runs_while_a_client_is_connected_and_stops_after_the_last_one_leaves()
    {
        using var host = new ApiTestHost { SessionPollMs = 50 };
        host.Client();
        var tracker = host.Services.GetRequiredService<StateTracker>();

        using var ws1 = await Connect(host);
        using var ws2 = await Connect(host);
        await WaitUntil(() => tracker.SessionPollingActive, "polling to start");

        // A session that appears in Windows reaches the client through the poll, without any REST call.
        host.Sessions.Set(host.Sessions.GetSessions().Append(Extra(3333)));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var seen = false;
        while (!seen)
        {
            Assert.True(DateTime.UtcNow < deadline, "No sessions.changed event.");
            var text = await NextText(ws1, TimeSpan.FromSeconds(5));
            seen = text.Contains("\"type\":\"sessions.changed\"") && text.Contains("3333");
        }

        // One client leaves: still polling. The last one leaves: polling stops.
        await ws1.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await Task.Delay(300);
        await WaitUntil(() => tracker.SessionPollingActive, "polling to start");
        await ws2.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await WaitUntil(() => !tracker.SessionPollingActive, "polling to stop");

        await Task.Delay(150); // let an in-flight tick finish
        var calls = host.Sessions.Calls;
        await Task.Delay(500);
        Assert.Equal(calls, host.Sessions.Calls);
    }

    [Fact]
    public async Task Polling_restarts_for_a_new_client()
    {
        using var host = new ApiTestHost { SessionPollMs = 50 };
        host.Client();
        var tracker = host.Services.GetRequiredService<StateTracker>();
        using (var first = await Connect(host))
        {
            await WaitUntil(() => tracker.SessionPollingActive, "polling to start");
            await first.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        }
        await WaitUntil(() => !tracker.SessionPollingActive, "polling to stop");
        using var second = await Connect(host);
        await WaitUntil(() => tracker.SessionPollingActive, "polling to start");
        var calls = host.Sessions.Calls;
        await WaitUntil(() => host.Sessions.Calls > calls + 2, "polling to resume");
    }

    [Fact]
    public async Task Rest_reads_that_need_fresh_sessions_do_a_one_off_refresh()
    {
        using var host = new ApiTestHost { SessionPollMs = 50 };
        var c = host.Client();
        var tracker = host.Services.GetRequiredService<StateTracker>();
        host.Sessions.Set(host.Sessions.GetSessions().Append(Extra(4444)));

        var sessions = await Read<List<AudioMixer.App.Api.AppSession>>(await c.GetAsync("/api/v1/sessions"));
        Assert.Contains(sessions, s => s.Pid == 4444);
        host.Sessions.Set(host.Sessions.GetSessions().Append(Extra(5555)));
        var state = await Read<State>(await c.GetAsync("/api/v1/state"));
        Assert.Contains(state.Sessions, s => s.Pid == 5555);
        Assert.Equal(200, (int)(await c.GetAsync("/api/v1/sessions/5555")).StatusCode);

        Assert.False(tracker.SessionPollingActive); // none of that started the poll
    }

    [Fact]
    public async Task Websocket_snapshot_has_fresh_sessions_even_before_the_first_poll()
    {
        using var host = new ApiTestHost { SessionPollMs = 60_000 };
        host.Client();
        host.Sessions.Set(host.Sessions.GetSessions().Append(Extra(6666)));
        using var ws = await Connect(host);
        var snapshot = await NextText(ws, TimeSpan.FromSeconds(5));
        Assert.Contains("\"type\":\"snapshot\"", snapshot);
        Assert.Contains("6666", snapshot);
    }
}
