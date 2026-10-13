using Microsoft.AspNetCore.TestHost;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using AudioMixer.App.Api;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests.Api;

/// <summary>Per-launch API token: REST bearer header, WebSocket subprotocol, exemptions, and the page injection.</summary>
public class AuthTests
{
    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<WebSocket> Connect(ApiTestHost host, Action<WebSocketClient>? configure = null)
    {
        var client = host.Server.CreateWebSocketClient();
        configure?.Invoke(client);
        return await client.ConnectAsync(new Uri($"ws://127.0.0.1:{ApiTestHost.Port}/api/v1/events?meters=false"), CancellationToken.None);
    }

    // ---------- REST ----------

    [Theory]
    [InlineData("GET", "/api/v1/state")]
    [InlineData("GET", "/api/v1/channels")]
    [InlineData("GET", "/api/v1/channels/game")]
    [InlineData("GET", "/api/v1/sessions")]
    [InlineData("GET", "/api/v1/settings")]
    [InlineData("GET", "/api/v1/openapi.json")]
    [InlineData("GET", "/api/v1/events.schema.json")]
    [InlineData("GET", "/api/v1/events")]
    [InlineData("PATCH", "/api/v1/channels/game")]
    [InlineData("PUT", "/api/v1/chatmix")]
    [InlineData("POST", "/api/v1/sessions/reset-routes")]
    [InlineData("DELETE", "/api/v1/sessions/1111/route")]
    [InlineData("GET", "/api/v1/does-not-exist")]
    public async Task Rest_without_token_is_401(string method, string url)
    {
        using var host = new ApiTestHost();
        var req = new HttpRequestMessage(new HttpMethod(method), url);
        if (method is "PATCH" or "PUT") req.Content = JsonBody("{}");
        var r = await host.AnonymousClient().SendAsync(req);
        await Problem(r, 401, "unauthorized");
        Assert.Equal("Bearer", r.Headers.WwwAuthenticate.Single().Scheme);
    }

    [Fact]
    public async Task Missing_token_does_not_change_state()
    {
        using var host = new ApiTestHost();
        var before = await host.Client().GetStringAsync("/api/v1/channels/game");
        await Problem(await host.AnonymousClient().PatchAsync("/api/v1/channels/game", JsonBody("""{"monitoring":{"volume":1}}""")), 401, "unauthorized");
        Assert.Equal(before, await host.Client().GetStringAsync("/api/v1/channels/game"));
    }

    [Theory]
    [InlineData("Bearer wrong-token-wrong-token-wrong-token-123")]
    [InlineData("Bearer ")]
    [InlineData("Bearer " + ApiTestHost.Token + "x")]
    [InlineData("Bearer " + "TEST-TOKEN-0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ")]
    [InlineData("Basic " + ApiTestHost.Token)]
    [InlineData(ApiTestHost.Token)]
    public async Task Rest_with_wrong_token_is_401(string authorization)
    {
        using var host = new ApiTestHost();
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/state");
        req.Headers.TryAddWithoutValidation("Authorization", authorization);
        await Problem(await host.AnonymousClient().SendAsync(req), 401, "unauthorized");
    }

    [Fact]
    public async Task Token_in_query_string_is_not_accepted()
    {
        using var host = new ApiTestHost();
        await Problem(await host.AnonymousClient().GetAsync("/api/v1/state?token=" + ApiTestHost.Token), 401, "unauthorized");
    }

    [Fact]
    public async Task Rest_with_token_succeeds()
    {
        using var host = new ApiTestHost();
        var c = host.Client();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/state")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.PatchAsync("/api/v1/channels/game", JsonBody("""{"monitoring":{"volume":70}}"""))).StatusCode);
        // The scheme name is case-insensitive.
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/state");
        req.Headers.TryAddWithoutValidation("Authorization", "bearer " + ApiTestHost.Token);
        Assert.Equal(HttpStatusCode.OK, (await host.AnonymousClient().SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Version_and_health_need_no_token()
    {
        using var host = new ApiTestHost();
        var c = host.AnonymousClient();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/version")).StatusCode);
        var h = await c.GetAsync("/api/v1/health");
        Assert.Equal(HttpStatusCode.OK, h.StatusCode);
        Assert.Equal(HealthStatus.Ok, (await Read<Health>(h)).Status);
        // The exemption is for reads only.
        await Problem(await c.PostAsync("/api/v1/health", null), 401, "unauthorized");
        await Problem(await c.GetAsync("/api/v1/health/extra"), 401, "unauthorized");
    }

    [Fact]
    public async Task Host_and_origin_checks_still_come_first()
    {
        using var host = new ApiTestHost();
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/state");
        req.Headers.Add("Origin", "http://evil.example");
        await Problem(await host.Client().SendAsync(req), 403, "forbidden");
    }

    // ---------- health ----------

    [Fact]
    public async Task Health_is_200_with_status_down_when_the_engine_is_down()
    {
        using var host = new ApiTestHost { EngineDown = true };
        var r = await host.AnonymousClient().GetAsync("/api/v1/health");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var h = await Read<Health>(r);
        Assert.Equal(HealthStatus.Down, h.Status);
        Assert.Equal(0, h.StreamsRunning);
        var json = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        Assert.Equal("down", json["status"]!.GetValue<string>());
        // The authenticated engine endpoint agrees.
        Assert.Equal(HealthStatus.Down, (await Read<EngineStatus>(await host.Client().GetAsync("/api/v1/engine"))).Status);
    }

    // ---------- WebSocket ----------

    [Fact]
    public async Task Websocket_without_token_is_rejected()
    {
        using var host = new ApiTestHost();
        await Assert.ThrowsAnyAsync<Exception>(() => Connect(host));
    }

    [Theory]
    [InlineData("wrong-token-wrong-token-wrong-token-123")]
    [InlineData("")]
    public async Task Websocket_with_wrong_token_is_rejected(string token)
    {
        using var host = new ApiTestHost();
        await Assert.ThrowsAnyAsync<Exception>(() => Connect(host, c =>
        {
            c.SubProtocols.Add("audiomixer.bearer");
            if (token.Length > 0) c.SubProtocols.Add(token);
        }));
    }

    [Fact]
    public async Task Websocket_token_without_the_marker_protocol_is_rejected()
    {
        using var host = new ApiTestHost();
        await Assert.ThrowsAnyAsync<Exception>(() => Connect(host, c => c.SubProtocols.Add(ApiTestHost.Token)));
    }

    [Fact]
    public async Task Websocket_token_in_query_is_rejected()
    {
        using var host = new ApiTestHost();
        var client = host.Server.CreateWebSocketClient();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            client.ConnectAsync(new Uri($"ws://127.0.0.1:{ApiTestHost.Port}/api/v1/events?token={ApiTestHost.Token}"), CancellationToken.None));
    }

    [Fact]
    public async Task Websocket_with_subprotocol_token_connects_and_does_not_echo_the_token()
    {
        using var host = new ApiTestHost();
        using var ws = await Connect(host, c =>
        {
            c.SubProtocols.Add("audiomixer.bearer");
            c.SubProtocols.Add(ApiTestHost.Token);
        });
        Assert.Equal("audiomixer.bearer", ws.SubProtocol);
        var buf = new byte[64 * 1024];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var r = await ws.ReceiveAsync(buf, cts.Token);
        Assert.Contains("\"type\":\"snapshot\"", Encoding.UTF8.GetString(buf, 0, r.Count));
    }

    [Fact]
    public async Task Websocket_with_authorization_header_connects()
    {
        using var host = new ApiTestHost();
        using var ws = await Connect(host, c => c.ConfigureRequest = r => r.Headers.Authorization = "Bearer " + ApiTestHost.Token);
        Assert.Equal(WebSocketState.Open, ws.State);
    }

    // ---------- the page ----------

    [Fact]
    public async Task Index_page_gets_the_token_injected_for_same_origin_loads()
    {
        using var host = new ApiTestHost();
        foreach (var url in new[] { "/", "/index.html" })
        {
            var r = await host.AnonymousClient().GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var html = await r.Content.ReadAsStringAsync();
            Assert.Contains($"<meta name=\"audiomixer-token\" content=\"{ApiTestHost.Token}\">", html);
            Assert.DoesNotContain(IndexPageMiddleware.Placeholder, html);
            Assert.Equal("no-store", r.Headers.CacheControl?.ToString());
            Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
        }
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    public async Task Index_page_has_no_token_for_cross_site_loads(string site)
    {
        using var host = new ApiTestHost();
        var req = new HttpRequestMessage(HttpMethod.Get, "/");
        req.Headers.Add("Sec-Fetch-Site", site);
        var html = await (await host.AnonymousClient().SendAsync(req)).Content.ReadAsStringAsync();
        Assert.DoesNotContain(ApiTestHost.Token, html);
        Assert.Contains("name=\"audiomixer-token\" content=\"\"", html);
    }

    [Fact]
    public async Task Other_static_files_never_contain_the_token()
    {
        using var host = new ApiTestHost();
        var c = host.AnonymousClient();
        // The UI build names its assets by content hash, so read them from the page instead of hardcoding them.
        var html = await c.GetStringAsync("/");
        var assets = System.Text.RegularExpressions.Regex.Matches(html, "(?:src|href)=\"(/assets/[^\"]+\\.(?:js|css))\"")
            .Select(m => m.Groups[1].Value)
            .ToList();
        Assert.NotEmpty(assets);
        foreach (var url in assets)
            Assert.DoesNotContain(ApiTestHost.Token, await c.GetStringAsync(url));
    }

    // ---------- the token itself ----------

    [Fact]
    public void Generated_token_is_256_bit_base64url_and_unique()
    {
        var a = new ApiToken((string?)null);
        var b = new ApiToken((string?)null);
        Assert.Equal(43, a.Value.Length); // 32 bytes, unpadded base64url
        Assert.Matches("^[A-Za-z0-9_-]{43}$", a.Value);
        Assert.NotEqual(a.Value, b.Value);
        Assert.True(a.Verify(a.Value));
        Assert.False(a.Verify(b.Value));
        Assert.False(a.Verify(null));
        Assert.False(a.Verify(""));
        Assert.DoesNotContain(a.Value, a.Masked);
        Assert.False(a.IsOverride);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("has spaces in it 1234567890")]
    [InlineData("has+plus/and=equals1234567890")]
    public void Weak_or_malformed_override_is_refused(string value) =>
        Assert.Throws<ArgumentException>(() => new ApiToken(value));

    [Fact]
    public void Override_is_used_and_masked_in_logs()
    {
        var t = new ApiToken("dev-token-1234567890");
        Assert.True(t.IsOverride);
        Assert.True(t.Verify("dev-token-1234567890"));
        Assert.False(t.Verify("dev-token-1234567891"));
        Assert.DoesNotContain("1234567890", t.Masked);
    }

    // ---------- the spec ----------

    [Fact]
    public async Task Openapi_declares_the_bearer_scheme_and_exempts_only_version_and_health()
    {
        using var host = new ApiTestHost();
        var doc = JsonNode.Parse(await host.Client().GetStringAsync("/api/v1/openapi.json"))!;
        var scheme = doc["components"]!["securitySchemes"]!["bearerAuth"]!;
        Assert.Equal("http", scheme["type"]!.GetValue<string>());
        Assert.Equal("bearer", scheme["scheme"]!.GetValue<string>());
        foreach (var (path, item) in doc["paths"]!.AsObject())
            foreach (var (method, op) in item!.AsObject())
            {
                var exempt = method == "get" && path is "/api/v1/version" or "/api/v1/health";
                if (exempt)
                {
                    Assert.Null(op!["security"]);
                    Assert.Null(op["responses"]!["401"]);
                }
                else
                {
                    Assert.NotNull(op!["security"]);
                    Assert.NotNull(op["responses"]!["401"]!["content"]!["application/problem+json"]);
                }
            }
    }
}
