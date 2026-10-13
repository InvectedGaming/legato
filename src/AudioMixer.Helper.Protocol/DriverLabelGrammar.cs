using System.Globalization;
using System.Text.RegularExpressions;

namespace AudioMixer.Helper.Protocol;

/// <summary>
/// Single definition of how the app reads VAC driver labels ("Line N", "Line N (Virtual Audio Cable)", "Mic N", "S/PDIF N",
/// and the "\waveN_r_rt" filter suffix). Digits are ASCII 0-9 only and parsing never throws: anything else is "not a line".
/// <see cref="NameRules.IsDriverLabel"/> is deliberately wider (any Unicode decimal digit) so no name the helper accepts can
/// ever be read here as a driver label.
/// </summary>
public static class DriverLabelGrammar
{
    private const RegexOptions Opt = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private static readonly Regex LineDesc = new(@"^[ \t\r\n]*Line[ \t]+([0-9]+)[ \t\r\n]*$", Opt, Timeout);
    private static readonly Regex LineFriendly = new(@"^[ \t\r\n]*Line[ \t]+([0-9]+)[ \t]*\(Virtual Audio Cable\)[ \t\r\n]*$", Opt, Timeout);
    private static readonly Regex OtherPort = new(@"^[ \t\r\n]*(Mic|S/PDIF)[ \t]*[0-9]+[ \t\r\n]*$", Opt, Timeout);
    private static readonly Regex WaveFilter = new(@"\\wave([0-9]+)_([rc])_rt$", Opt, Timeout);

    /// <summary>"Line N" description.</summary>
    public static bool TryParseLineDescription(string? s, out int line) => Parse(LineDesc, s, out line, out _);

    /// <summary>"Line N (Virtual Audio Cable)" friendly name.</summary>
    public static bool TryParseLineFriendlyName(string? s, out int line) => Parse(LineFriendly, s, out line, out _);

    /// <summary>"Mic N" / "S/PDIF N" description (ASCII digits).</summary>
    public static bool IsOtherPort(string? s) => s is not null && Safe(() => OtherPort.IsMatch(s));

    /// <summary>Device path ending in \waveN_r_rt or \waveN_c_rt.</summary>
    public static bool TryParseWaveFilter(string? path, out int line, out bool render)
    {
        render = false;
        if (!Parse(WaveFilter, path, out line, out var kind)) return false;
        render = string.Equals(kind, "r", StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private static bool Parse(Regex re, string? s, out int n, out string kind)
    {
        n = 0; kind = string.Empty;
        if (s is null) return false;
        try
        {
            var m = re.Match(s);
            if (!m.Success) return false;
            if (m.Groups.Count > 2) kind = m.Groups[2].Value;
            return int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out n);
        }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static bool Safe(Func<bool> f)
    {
        try { return f(); } catch (RegexMatchTimeoutException) { return false; }
    }
}
