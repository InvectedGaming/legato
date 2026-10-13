using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace AudioMixer.App.Api;

/// <summary>An error with an RFC 7807 problem body. <see cref="Code"/> is a stable machine-readable string.</summary>
public sealed class ApiException : Exception
{
    public ApiException(int status, string code, string detail, IDictionary<string, string[]>? errors = null) : base(detail)
    {
        Status = status;
        Code = code;
        Errors = errors;
    }

    public int Status { get; }
    public string Code { get; }
    public IDictionary<string, string[]>? Errors { get; }

    public static ApiException NotFound(string detail) => new(StatusCodes.Status404NotFound, ProblemCodes.NotFound, detail);
    public static ApiException BadRequest(string detail) => new(StatusCodes.Status400BadRequest, ProblemCodes.BadRequest, detail);
}

public static class ProblemCodes
{
    public const string BadRequest = "bad_request";
    public const string ValidationFailed = "validation_failed";
    public const string NotFound = "not_found";
    public const string Conflict = "conflict";
    public const string MethodNotAllowed = "method_not_allowed";
    public const string UnsupportedMediaType = "unsupported_media_type";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string Unavailable = "unavailable";
    public const string Internal = "internal_error";
    /// <summary>The device-rename helper service is not installed or not running (503).</summary>
    public const string HelperUnavailable = "helper_unavailable";
    /// <summary>The device-rename helper failed to apply a change (502).</summary>
    public const string HelperFailed = "helper_failed";
    /// <summary>Too many requests (429).</summary>
    public const string RateLimited = "rate_limited";
}

/// <summary>Collects field errors and throws one 400 validation problem.</summary>
public sealed class Validator
{
    private readonly Dictionary<string, string[]> _errors = new();

    public void Range(string field, double? value, double min, double max)
    {
        if (value is { } v && (!double.IsFinite(v) || v < min || v > max))
            Add(field, $"Must be between {min} and {max}.");
    }

    public void Required(string field, object? value)
    {
        if (value is null) Add(field, "Required.");
    }

    public void Name(string field, string? value, int max)
    {
        if (value is null) return;
        var t = value.Trim();
        if (t.Length > max) Add(field, $"Must be at most {max} characters.");
        if (t.Any(char.IsControl)) Add(field, "Must not contain control characters.");
    }

    public void Add(string field, string message) => _errors[field] = _errors.TryGetValue(field, out var e) ? [.. e, message] : [message];

    public void ThrowIfAny()
    {
        if (_errors.Count > 0)
            throw new ApiException(StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed, "One or more fields are invalid.", _errors);
    }
}

public static class ProblemWriter
{
    private static readonly Dictionary<int, string> Titles = new()
    {
        [400] = "Bad Request",
        [401] = "Unauthorized",
        [403] = "Forbidden",
        [404] = "Not Found",
        [405] = "Method Not Allowed",
        [409] = "Conflict",
        [415] = "Unsupported Media Type",
        [500] = "Internal Server Error",
        [429] = "Too Many Requests",
        [502] = "Bad Gateway",
        [503] = "Service Unavailable",
    };

    public static string DefaultCode(int status) => status switch
    {
        400 => ProblemCodes.BadRequest,
        401 => ProblemCodes.Unauthorized,
        403 => ProblemCodes.Forbidden,
        404 => ProblemCodes.NotFound,
        405 => ProblemCodes.MethodNotAllowed,
        409 => ProblemCodes.Conflict,
        415 => ProblemCodes.UnsupportedMediaType,
        429 => ProblemCodes.RateLimited,
        503 => ProblemCodes.Unavailable,
        _ => status >= 500 ? ProblemCodes.Internal : ProblemCodes.BadRequest,
    };

    public static ProblemDetails Create(HttpContext ctx, int status, string code, string? detail, IDictionary<string, string[]>? errors = null)
    {
        ProblemDetails p = errors is null ? new ProblemDetails() : new HttpValidationProblemDetails(errors);
        p.Type = "about:blank";
        p.Status = status;
        p.Title = errors is null ? Titles.GetValueOrDefault(status, "Error") : "Validation failed";
        p.Detail = detail;
        p.Instance = ctx.Request.Path;
        p.Extensions["code"] = code;
        return p;
    }

    public static async Task WriteAsync(HttpContext ctx, int status, string code, string? detail, IDictionary<string, string[]>? errors = null)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.Clear();
        if (status == StatusCodes.Status401Unauthorized) ctx.Response.Headers.WWWAuthenticate = "Bearer"; // Clear() drops headers, so set it here
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/problem+json";
        var p = Create(ctx, status, code, detail, errors);
        await JsonSerializer.SerializeAsync(ctx.Response.Body, p, p.GetType(), ApiJson.Options);
    }
}

/// <summary>Maps exceptions to problem+json. Engine exceptions: KeyNotFound = 404, Argument = 400, InvalidOperation = 409, platform/COM = 503.</summary>
public sealed class ProblemMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ProblemMiddleware> _logger;

    public ProblemMiddleware(RequestDelegate next, ILogger<ProblemMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        try
        {
            await _next(ctx);
        }
        catch (ApiException ex)
        {
            await ProblemWriter.WriteAsync(ctx, ex.Status, ex.Code, ex.Message, ex.Errors);
        }
        catch (BadHttpRequestException ex)
        {
            // Body binding: malformed JSON, wrong types, unknown properties, wrong content type.
            var detail = ex.InnerException is JsonException je ? je.Message : ex.Message;
            await ProblemWriter.WriteAsync(ctx, ex.StatusCode, ProblemWriter.DefaultCode(ex.StatusCode), detail);
        }
        catch (Exception ex) when (DeviceRenameApi.TryMapProblem(ex, out var status, out var code))
        {
            await ProblemWriter.WriteAsync(ctx, status, code, ex.Message);
        }
        catch (KeyNotFoundException ex)
        {
            await ProblemWriter.WriteAsync(ctx, 404, ProblemCodes.NotFound, ex.Message);
        }
        catch (ArgumentException ex)
        {
            await ProblemWriter.WriteAsync(ctx, 400, ProblemCodes.BadRequest, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            await ProblemWriter.WriteAsync(ctx, 409, ProblemCodes.Conflict, ex.Message);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or COMException)
        {
            _logger.LogWarning(ex, "Windows call failed");
            await ProblemWriter.WriteAsync(ctx, 503, ProblemCodes.Unavailable, ex.Message);
        }
    }
}

/// <summary>
/// Rejects a JSON request body that repeats a property name in any object (400 bad_request), so every implementation reads a body
/// the same way (System.Text.Json would silently keep the last value; most other parsers reject it). Runs after the token check.
/// docs/BEHAVIOUR.md "Request bodies".
/// </summary>
public sealed class DuplicatePropertyMiddleware
{
    private const int MaxInspectedBytes = 1 << 20;
    private readonly RequestDelegate _next;

    public DuplicatePropertyMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        if (req.Path.StartsWithSegments(ApiEndpoints.Prefix) && req.HasJsonContentType() && req.ContentLength is null or > 0 and <= MaxInspectedBytes)
        {
            req.EnableBuffering();
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms, ctx.RequestAborted);
            req.Body.Position = 0;
            if (FindDuplicate(ms.GetBuffer().AsSpan(0, (int)ms.Length)) is { } name)
            {
                await ProblemWriter.WriteAsync(ctx, 400, ProblemCodes.BadRequest, $"Property '{name}' appears more than once in one object.");
                return;
            }
        }
        await _next(ctx);
    }

    /// <summary>The first property name repeated within one object, or null. Malformed JSON returns null (binding reports it).</summary>
    public static string? FindDuplicate(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
        var stack = new Stack<HashSet<string>?>();
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject: stack.Push(new HashSet<string>(StringComparer.Ordinal)); break;
                    case JsonTokenType.StartArray: stack.Push(null); break;
                    case JsonTokenType.EndObject or JsonTokenType.EndArray: stack.Pop(); break;
                    case JsonTokenType.PropertyName:
                        var name = reader.GetString()!;
                        if (stack.Peek() is { } seen && !seen.Add(name)) return name;
                        break;
                }
            }
        }
        catch (JsonException) { }
        return null;
    }
}
