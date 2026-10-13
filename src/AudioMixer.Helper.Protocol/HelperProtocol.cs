using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
/// Windows device names the helper may write. The name is trimmed and NFC-normalized first; the length limit
/// (1..32 UTF-16 code units) applies to the normalized form. Allowed: letters, combining marks, digits, the ASCII space and a
/// small punctuation/symbol allowlist. Rejected: control and format characters, bidi controls and zero-width / invisible
/// characters (listed explicitly in <see cref="IsInvisibleOrBidi"/>, including ones whose Unicode category would otherwise be
/// allowed, such as variation selectors and Hangul fillers), separators other than U+0020, surrogates, private-use code points,
/// and path characters (\ / : * ? " &lt; &gt; |).
/// </summary>
/// <remarks>
/// Confusables: reserved driver labels ("Line 3") are matched on a <see cref="Skeleton"/> of the name, not on the name itself.
/// The skeleton is NFKD (fullwidth and other compatibility forms become ASCII, accents split off), combining marks removed,
/// common Cyrillic/Greek/Latin look-alikes mapped to their Latin letter, then lower-cased. So "L\u0456ne 3" (Cyrillic i),
/// "Line \uFF13" (fullwidth 3) and "L\u00EFne 3" are all treated as "line 3" and refused. Mixed-script names are otherwise
/// allowed (a user may want "Spiel \u03A9"); only the reserved-label check uses the skeleton.
/// </remarks>
public static class NameRules
{
    public const int MaxLength = 32;

    private const string AllowedPunctuation = "-_.,'&+!()[]#@~";

    private const RegexOptions Invariant = RegexOptions.CultureInvariant;

    /// <remarks>The reserved check treats any Unicode decimal digit (\p{Nd}, any script) as a digit; the backend parser (<see cref="DriverLabelGrammar"/>) accepts only ASCII, so everything it could read is also reserved.</remarks>
    private static readonly Regex DriverLabel = new(@"^(line|mic|s/pdif) *\p{Nd}+$", Invariant);

    private static readonly Regex DriverLabelLoose = new(@"^(line|mic|s/pdif)( *)([0-9oil\u0437]+)$", Invariant);


    public static bool TryNormalize(string? raw, out string normalized, out string error)
    {
        normalized = string.Empty;
        if (raw is null)
        {
            error = "A name is required.";
            return false;
        }
        var t = raw.Trim();
        // Explicit checks on the raw text first: normalization must never see (or be able to hide) these.
        foreach (var ch in t)
        {
            if (char.IsSurrogate(ch))
            {
                error = $"The name must not contain 'U+{(int)ch:X4}'.";
                return false;
            }
            if (IsInvisibleOrBidi(ch))
            {
                error = $"The name must not contain invisible or bidirectional control characters (U+{(int)ch:X4}).";
                return false;
            }
        }
        try
        {
            if (!t.IsNormalized(NormalizationForm.FormC)) t = t.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            error = "The name is not valid Unicode text.";
            return false;
        }
        // Length is checked on the normalized form: that is what gets written.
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
        var prevSpace = false;
        foreach (var ch in t)
        {
            if (!IsAllowed(ch) || IsInvisibleOrBidi(ch))
            {
                error = char.IsControl(ch) ? "The name must not contain control characters."
                    : $"The name must not contain '{(char.IsSurrogate(ch) || char.GetUnicodeCategory(ch) is UnicodeCategory.Format ? $"U+{(int)ch:X4}" : ch.ToString())}'.";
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
    /// True for the driver's own labels ("Line 3", "Mic 2", "S/PDIF 1") and for names that look like them
    /// (see <see cref="Skeleton"/>). The app maps channels by the "Line N" description, so renaming Line 1 to "Line 3"
    /// would mislead it; such names are only written back by restore.
    /// </summary>
    public static bool IsDriverLabel(string name) => DriverLabel.IsMatch(Skeleton(name));

    /// <summary>True for a VAC line endpoint's original description, "Line N" (ASCII digits only).</summary>
    public static bool IsLineLabel(string? name) => name is not null && DriverLabelGrammar.TryParseLineDescription(name, out _);

    /// <summary>
    /// Bidi controls, zero-width characters and other invisible code points. Most are category Cf (already outside the
    /// allowlist); the rest (combining grapheme joiner, variation selectors, Mongolian selectors, Khmer inherent vowels,
    /// Hangul fillers) are letters or marks by category and would otherwise pass.
    /// </summary>
    public static bool IsInvisibleOrBidi(char ch) => ch switch
    {
        '\u00AD' or '\u034F' or '\u061C' or '\u115F' or '\u1160' or '\u17B4' or '\u17B5' or '\u3164' or '\uFEFF' or '\uFFA0' => true,
        >= '\u180B' and <= '\u180F' => true, // Mongolian free variation selectors, vowel separator
        >= '\u200B' and <= '\u200F' => true, // zero-width space / non-joiner / joiner, LRM, RLM
        >= '\u2028' and <= '\u202E' => true, // line/paragraph separators, LRE, RLE, PDF, LRO, RLO
        >= '\u2060' and <= '\u206F' => true, // word joiner, invisible operators, LRI, RLI, FSI, PDI, deprecated format chars
        >= '\uFE00' and <= '\uFE0F' => true, // variation selectors
        _ => false,
    };

    /// <summary>
    /// Look-alike skeleton, used only for the reserved-label check: NFKD, combining marks and invisible characters removed,
    /// Cyrillic/Greek/Latin look-alikes mapped to Latin, lower-cased (invariant). After a label word, look-alikes of digits
    /// (o, i, l, Cyrillic Ze) count as digits ("Line O" reads as "Line 0").
    /// </summary>
    public static string Skeleton(string name)
    {
        string d;
        try { d = name.Trim().Normalize(NormalizationForm.FormKD); }
        catch (ArgumentException) { d = name.Trim(); }
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
        {
            var cat = char.GetUnicodeCategory(ch);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark || IsInvisibleOrBidi(ch)) continue;
            sb.Append(char.ToLowerInvariant(MapConfusable(ch)));
        }
        var s = sb.ToString();
        var m = DriverLabelLoose.Match(s);
        if (m.Success)
            s = m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value.Replace('o', '0').Replace('i', '1').Replace('l', '1').Replace('\u0437', '3');
        return s;
    }

    private static char MapConfusable(char ch) => ch switch
    {
        // Cyrillic
        '\u0410' => 'A', '\u0430' => 'a', '\u0412' => 'B', '\u0432' => 'b', '\u0415' => 'E', '\u0435' => 'e', '\u041A' => 'K', '\u043A' => 'k',
        '\u041C' => 'M', '\u043C' => 'm', '\u041D' => 'H', '\u043D' => 'h', '\u041E' => 'O', '\u043E' => 'o', '\u0420' => 'P', '\u0440' => 'p',
        '\u0421' => 'C', '\u0441' => 'c', '\u0422' => 'T', '\u0442' => 't', '\u0423' => 'Y', '\u0443' => 'y', '\u0425' => 'X', '\u0445' => 'x',
        '\u0406' => 'I', '\u0456' => 'i', '\u0408' => 'J', '\u0458' => 'j', '\u0405' => 'S', '\u0455' => 's', '\u0500' => 'D', '\u0501' => 'd',
        '\u04C0' => 'l', '\u04CF' => 'l', '\u051A' => 'Q', '\u051B' => 'q', '\u051C' => 'W', '\u051D' => 'w', '\u0417' => '\u0437',
        // Greek
        '\u0391' => 'A', '\u03B1' => 'a', '\u0392' => 'B', '\u0395' => 'E', '\u0396' => 'Z', '\u0397' => 'H', '\u0399' => 'I', '\u03B9' => 'i',
        '\u039A' => 'K', '\u03BA' => 'k', '\u039C' => 'M', '\u039D' => 'N', '\u03BD' => 'v', '\u039F' => 'O', '\u03BF' => 'o', '\u03A1' => 'P',
        '\u03C1' => 'p', '\u03A4' => 'T', '\u03C4' => 't', '\u03A5' => 'Y', '\u03C5' => 'u', '\u03A7' => 'X', '\u03C7' => 'x', '\u03F2' => 'c',
        '\u03F9' => 'C', '\u03F3' => 'j',
        // Latin and others
        '\u0131' => 'i', '\u01C0' => 'l', '\u0196' => 'l', '\u0269' => 'i', '\u0261' => 'g', '\uA4F2' => 'l',
        _ => ch,
    };

    private static bool IsAllowed(char ch)
    {
        if (ch == ' ') return true;
        if (AllowedPunctuation.Contains(ch)) return true;
        return char.GetUnicodeCategory(ch) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
                or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => true,
            _ => false,
        };
    }
}

