using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace AudioMixer.App.Api;

/// <summary>
/// The per-launch API token: 256 random bits from the OS crypto RNG, base64url (43 characters), generated at startup and
/// kept only in memory. A dev override (<c>--token</c> / <c>AUDIOMIXER_TOKEN</c>) is accepted if it is 16 to 200 characters
/// from the base64url alphabet. Comparison is constant-time (SHA-256 of both sides, then <see cref="CryptographicOperations.FixedTimeEquals"/>),
/// so neither the content nor the length of the real token leaks through timing.
/// </summary>
public sealed partial class ApiToken
{
    /// <summary>Marker subprotocol for the WebSocket: <c>Sec-WebSocket-Protocol: audiomixer.bearer, &lt;token&gt;</c>.</summary>
    public const string WebSocketProtocol = "audiomixer.bearer";

    private readonly byte[] _hash;

    public ApiToken(IOptions<MixerHostOptions> options) : this(options.Value.Token) { }

    public ApiToken(string? overrideValue)
    {
        if (string.IsNullOrEmpty(overrideValue))
        {
            Value = Generate();
        }
        else
        {
            if (!Valid().IsMatch(overrideValue))
                throw new ArgumentException(OverrideRule);
            Value = overrideValue;
        }
        _hash = SHA256.HashData(Encoding.UTF8.GetBytes(Value));
        IsOverride = !string.IsNullOrEmpty(overrideValue);
    }

    public string Value { get; }

    /// <summary>True when <paramref name="value"/> is an acceptable --token / AUDIOMIXER_TOKEN override.</summary>
    public static bool IsValidOverride(string value) => Valid().IsMatch(value);

    public const string OverrideRule = "The API token must be 16 to 200 characters from A-Z a-z 0-9 - _ (base64url).";

    public bool IsOverride { get; }

    /// <summary>Safe to log: first 4 characters and the length. Never log <see cref="Value"/>.</summary>
    public string Masked => Value[..4] + "... (" + Value.Length + " chars)";

    public static string Generate() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public bool Verify(string? candidate)
    {
        // Hash first so the comparison is fixed-length whatever the caller sent.
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(candidate ?? string.Empty));
        return CryptographicOperations.FixedTimeEquals(h, _hash) && !string.IsNullOrEmpty(candidate);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [GeneratedRegex("^[A-Za-z0-9_-]{16,200}$")]
    private static partial Regex Valid();
}

/// <summary>
/// Requires the API token on every <c>/api/v1</c> request except <c>GET /version</c> and <c>GET /health</c>.
/// REST: <c>Authorization: Bearer &lt;token&gt;</c>. WebSocket (<c>/api/v1/events</c>): the same header, or, for browsers (which cannot set
/// headers), the <c>Sec-WebSocket-Protocol</c> subprotocol pair <c>audiomixer.bearer, &lt;token&gt;</c>. No query-string token, because URLs end up in logs.
/// Runs after <see cref="SameOriginMiddleware"/>.
/// </summary>
public sealed class ApiTokenMiddleware
{
    private static readonly string[] Exempt = [ApiEndpoints.Prefix + "/version", ApiEndpoints.Prefix + "/health"];

    private readonly RequestDelegate _next;
    private readonly ApiToken _token;

    public ApiTokenMiddleware(RequestDelegate next, ApiToken token)
    {
        _next = next;
        _token = token;
    }

    public static bool IsProtected(PathString path, string method)
    {
        if (!path.StartsWithSegments(ApiEndpoints.Prefix, out _)) return false;
        var p = path.Value!.TrimEnd('/');
        return !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) || !Exempt.Contains(p, StringComparer.OrdinalIgnoreCase);
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (!IsProtected(ctx.Request.Path, ctx.Request.Method))
        {
            await _next(ctx);
            return;
        }
        var presented = FromAuthorization(ctx.Request.Headers.Authorization.ToString());
        if (presented is null) // browsers cannot set headers on a WebSocket, so the token may ride in the subprotocol list
            presented = FromSubprotocol(ctx.Request.Headers.SecWebSocketProtocol.ToString());
        if (!_token.Verify(presented))
        {
            await ProblemWriter.WriteAsync(ctx, StatusCodes.Status401Unauthorized, ProblemCodes.Unauthorized,
                presented is null ? "The API token is missing. Send 'Authorization: Bearer <token>'." : "The API token is not valid.");
            return;
        }
        await _next(ctx);
    }

    internal static string? FromAuthorization(string header)
    {
        const string scheme = "Bearer ";
        return header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : null;
    }

    internal static string? FromSubprotocol(string header)
    {
        var parts = header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var i = Array.FindIndex(parts, p => p.Equals(ApiToken.WebSocketProtocol, StringComparison.Ordinal));
        return i >= 0 && i + 1 < parts.Length ? parts[i + 1] : null;
    }
}

/// <summary>
/// Serves <c>/</c> and <c>/index.html</c> with the API token written into <c>&lt;meta name="audiomixer-token"&gt;</c>.
/// The token is injected per request, only for same-origin page loads, with <c>Cache-Control: no-store</c> and framing denied.
/// A page that a browser flags as cross-site (<c>Sec-Fetch-Site: cross-site</c> or <c>same-site</c>) gets the page without a token.
/// There is deliberately no cookie: cookies are not port-isolated and are sent automatically, so another local web server
/// could ride on them; a token the page must read and send itself has no ambient authority.
/// </summary>
public sealed class IndexPageMiddleware
{
    public const string Placeholder = "__AUDIOMIXER_TOKEN__";

    private readonly RequestDelegate _next;
    private readonly ApiToken _token;
    private readonly IWebHostEnvironment _env;

    public IndexPageMiddleware(RequestDelegate next, ApiToken token, IWebHostEnvironment env)
    {
        _next = next;
        _token = token;
        _env = env;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value;
        var isIndex = path is "/" or "/index.html";
        if (!isIndex || !(HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)))
        {
            await _next(ctx);
            return;
        }
        var file = _env.WebRootFileProvider.GetFileInfo("index.html");
        if (!file.Exists)
        {
            await _next(ctx);
            return;
        }
        string html;
        using (var r = new StreamReader(file.CreateReadStream(), Encoding.UTF8)) html = await r.ReadToEndAsync();
        var site = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
        var sameOrigin = site is "" or "same-origin" or "none"; // empty = not a browser (no fetch metadata)
        html = html.Replace(Placeholder, sameOrigin ? _token.Value : string.Empty);
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        ctx.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (HttpMethods.IsHead(ctx.Request.Method)) return;
        await ctx.Response.WriteAsync(html);
    }
}
