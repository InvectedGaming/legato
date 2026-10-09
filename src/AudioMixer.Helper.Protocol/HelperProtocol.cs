using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioMixer.Helper.Protocol;

/// <summary>
/// The helper's named-pipe protocol. One request and one response per connection.
/// Frame = 4-byte little-endian length + UTF-8 JSON. Requests are capped at <see cref="MaxRequestBytes"/>.
/// The request schema is fixed: unknown properties are rejected, and only the ops in <see cref="HelperOps"/> exist.
/// </summary>
public static class HelperProtocol
{
    /// <summary>Pipe name (\\.\pipe\audiomixer.helper.v1).</summary>
    public const string PipeName = "audiomixer.helper.v1";

    /// <summary>Protocol version carried in every request (<c>v</c>).</summary>
    public const int Version = 1;

    /// <summary>Largest accepted request frame (JSON bytes). A rename request is about 150 bytes.</summary>
    public const int MaxRequestBytes = 1024;

    /// <summary>Largest accepted response frame (JSON bytes), checked by the client.</summary>
    public const int MaxResponseBytes = 64 * 1024;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
    };

    public static byte[] Encode<T>(T message)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, json.Length);
        json.CopyTo(frame, 4);
        return frame;
    }

    /// <summary>Reads one frame. Throws <see cref="ProtocolException"/> when the length is 0, negative or above <paramref name="maxBytes"/>.</summary>
    public static async Task<byte[]> ReadFrameAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var header = new byte[4];
        await ReadExactlyAsync(stream, header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0) throw new ProtocolException(HelperErrors.BadRequest, "Empty request.");
        if (length > maxBytes) throw new ProtocolException(HelperErrors.TooLarge, $"Message is {length} bytes; the limit is {maxBytes}.");
        var body = new byte[length];
        await ReadExactlyAsync(stream, body, ct).ConfigureAwait(false);
        return body;
    }

    public static async Task WriteFrameAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        var frame = Encode(message);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Parses and validates a request body. Throws <see cref="ProtocolException"/> with a stable code.</summary>
    public static HelperRequest ParseRequest(ReadOnlySpan<byte> json)
    {
        HelperRequest? r;
        try
        {
            r = JsonSerializer.Deserialize<HelperRequest>(json, Json);
        }
        catch (JsonException)
        {
            throw new ProtocolException(HelperErrors.BadRequest, "Malformed request.");
        }
        if (r is null) throw new ProtocolException(HelperErrors.BadRequest, "Malformed request.");
        if (r.V != Version) throw new ProtocolException(HelperErrors.BadVersion, $"Unsupported protocol version {r.V}; this helper speaks {Version}.");
        switch (r.Op)
        {
            case HelperOps.Ping:
            case HelperOps.RestoreAll:
                if (r.EndpointId is not null || r.Name is not null)
                    throw new ProtocolException(HelperErrors.BadRequest, $"'{r.Op}' takes no endpointId or name.");
                break;
            case HelperOps.Rename:
                RequireEndpoint(r.EndpointId);
                if (!NameRules.TryNormalize(r.Name, out _, out var why))
                    throw new ProtocolException(HelperErrors.InvalidName, why);
                break;
            case HelperOps.Restore:
                RequireEndpoint(r.EndpointId);
                if (r.Name is not null) throw new ProtocolException(HelperErrors.BadRequest, "'restore' takes no name.");
                break;
            default:
                throw new ProtocolException(HelperErrors.BadRequest, "Unknown op.");
        }
        return r;
    }

    private static void RequireEndpoint(string? id)
    {
        if (!EndpointIdRules.IsWellFormed(id))
            throw new ProtocolException(HelperErrors.InvalidEndpoint, "endpointId must be an MMDevice endpoint id like {0.0.0.00000000}.{guid}.");
    }

    private static async Task ReadExactlyAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) throw new ProtocolException(HelperErrors.BadRequest, "Connection closed mid-message.");
            read += n;
        }
    }
}

public static class HelperOps
{
    public const string Ping = "ping";
    public const string Rename = "rename";
    public const string Restore = "restore";
    public const string RestoreAll = "restoreAll";
}

/// <summary>Stable error codes in <see cref="HelperResponse.Code"/>.</summary>
public static class HelperErrors
{
    public const string BadRequest = "bad_request";
    public const string BadVersion = "bad_version";
    public const string TooLarge = "too_large";
    public const string InvalidName = "invalid_name";
    public const string InvalidEndpoint = "invalid_endpoint";
    /// <summary>The endpoint exists but is not a Virtual Audio Cable line endpoint.</summary>
    public const string NotVac = "not_vac";
    public const string NotFound = "not_found";
    /// <summary>Restore of an endpoint the helper never renamed.</summary>
    public const string NotRenamed = "not_renamed";
    public const string RateLimited = "rate_limited";
    public const string Forbidden = "forbidden";
    public const string Failed = "failed";
}

/// <param name="V">Protocol version, must equal <see cref="HelperProtocol.Version"/>.</param>
/// <param name="Op">One of <see cref="HelperOps"/>.</param>
/// <param name="EndpointId">Target endpoint (rename, restore).</param>
/// <param name="Name">New device description (rename only).</param>
public sealed record HelperRequest(int V, string Op, string? EndpointId = null, string? Name = null)
{
    public static HelperRequest Ping() => new(HelperProtocol.Version, HelperOps.Ping);
    public static HelperRequest Rename(string endpointId, string name) => new(HelperProtocol.Version, HelperOps.Rename, endpointId, name);
    public static HelperRequest Restore(string endpointId) => new(HelperProtocol.Version, HelperOps.Restore, endpointId);
    public static HelperRequest RestoreAll() => new(HelperProtocol.Version, HelperOps.RestoreAll);
}

/// <summary>One endpoint the helper changed.</summary>
/// <param name="EndpointId">Endpoint id.</param>
/// <param name="PreviousName">Device description before the call.</param>
/// <param name="Name">Device description after the call.</param>
/// <param name="OriginalName">The driver's own name, kept for restore (e.g. "Line 1").</param>
public sealed record EndpointNameChange(string EndpointId, string PreviousName, string Name, string OriginalName);

/// <param name="Ok">True on success.</param>
/// <param name="Code">Error code from <see cref="HelperErrors"/> when not ok.</param>
/// <param name="Message">Human-readable error.</param>
/// <param name="HelperVersion">Helper build version.</param>
/// <param name="Method">Rename method in use (e.g. "propertyStore").</param>
/// <param name="Changes">Endpoints changed by this call (empty for ping).</param>
public sealed record HelperResponse(bool Ok, string? Code, string? Message, string HelperVersion, string Method, IReadOnlyList<EndpointNameChange> Changes)
{
    public static HelperResponse Success(string version, string method, IReadOnlyList<EndpointNameChange>? changes = null) =>
        new(true, null, null, version, method, changes ?? Array.Empty<EndpointNameChange>());

    public static HelperResponse Error(string version, string method, string code, string message) =>
        new(false, code, message, version, method, Array.Empty<EndpointNameChange>());
}

public sealed class ProtocolException : Exception
{
    public ProtocolException(string code, string message) : base(message) => Code = code;

    public string Code { get; }
}

/// <summary>Endpoint id shape: {0.0.F.00000000}.{guid}, F = 0 render, 1 capture. Anything else is rejected before any lookup.</summary>
public static class EndpointIdRules
{
    public static bool IsWellFormed(string? id)
    {
        if (id is null || id.Length != 55) return false;
        if (!(id.StartsWith("{0.0.0.00000000}.{", StringComparison.Ordinal) || id.StartsWith("{0.0.1.00000000}.{", StringComparison.Ordinal))) return false;
        if (id[^1] != '}') return false;
        return Guid.TryParseExact(id.AsSpan(18, 36), "D", out _);
    }
}

/// <summary>
/// Windows device names the helper may write. 1..32 characters after trimming, built only from letters, combining marks,
/// digits, the ASCII space and a small punctuation/symbol allowlist. Rejected: control and format characters
/// (including bidi overrides and zero-width joiners), separators other than U+0020, surrogates and private-use code points,
/// and path characters (\ / : * ? " &lt; &gt; |).
/// </summary>
public static class NameRules
{
    public const int MaxLength = 32;

    private const string AllowedPunctuation = "-_.,'&+!()[]#@~";

    public static bool TryNormalize(string? raw, out string normalized, out string error)
    {
        normalized = string.Empty;
        if (raw is null)
        {
            error = "A name is required.";
            return false;
        }
        var t = raw.Trim();
        if (t.Length == 0)
        {
            error = "The name is empty.";
            return false;
        }
        if (t.Length > MaxLength)
        {
            error = $"The name must be at most {MaxLength} characters.";
            return false;
        }
        if (!t.IsNormalized(NormalizationForm.FormC)) t = t.Normalize(NormalizationForm.FormC);
        var prevSpace = false;
        foreach (var ch in t)
        {
            if (!IsAllowed(ch))
            {
                error = char.IsControl(ch) ? "The name must not contain control characters."
                    : $"The name must not contain '{(char.IsSurrogate(ch) || char.GetUnicodeCategory(ch) is System.Globalization.UnicodeCategory.Format ? $"U+{(int)ch:X4}" : ch.ToString())}'.";
                return false;
            }
            if (ch == ' ' && prevSpace)
            {
                error = "The name must not contain repeated spaces.";
                return false;
            }
            prevSpace = ch == ' ';
        }
        normalized = t;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// True for the driver's own labels ("Line 3", "Mic 2", "S/PDIF 1"). The app maps channels by the "Line N" description,
    /// so renaming Line 1 to "Line 3" would mislead it; such names are only written back by restore.
    /// </summary>
    public static bool IsDriverLabel(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name.Trim(), @"^(Line|Mic|S/PDIF)\s*\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>True for a VAC line endpoint's original description, "Line N".</summary>
    public static bool IsLineLabel(string? name) =>
        name is not null && System.Text.RegularExpressions.Regex.IsMatch(name.Trim(), @"^Line\s+\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static bool IsAllowed(char ch)
    {
        if (ch == ' ') return true;
        if (AllowedPunctuation.Contains(ch)) return true;
        return char.GetUnicodeCategory(ch) switch
        {
            System.Globalization.UnicodeCategory.UppercaseLetter or System.Globalization.UnicodeCategory.LowercaseLetter
                or System.Globalization.UnicodeCategory.TitlecaseLetter or System.Globalization.UnicodeCategory.ModifierLetter
                or System.Globalization.UnicodeCategory.OtherLetter
                or System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark
                or System.Globalization.UnicodeCategory.DecimalDigitNumber or System.Globalization.UnicodeCategory.LetterNumber
                or System.Globalization.UnicodeCategory.OtherNumber => true,
            _ => false,
        };
    }
}
