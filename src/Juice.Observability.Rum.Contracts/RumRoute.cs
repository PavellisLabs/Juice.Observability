using System.Text;
using System.Text.RegularExpressions;

namespace Juice.Observability.Rum.Contracts;

/// <summary>
/// The low-cardinality route of a page or an API call: ids, tokens and personal data in a path become placeholders, so a route never carries them.
/// Shared cases: <c>Vectors/routes.json</c>, which the browser SDK's tests run too.
/// </summary>
public static partial class RumRoute
{
    /// <summary>The path only (scheme, host, query and fragment dropped), empty segments removed, each segment kept or replaced by a placeholder.</summary>
    public static string Normalize(string pathOrTemplate)
    {
        var path = pathOrTemplate ?? "";
        var scheme = path.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            var slash = path.IndexOf('/', scheme + 3);
            path = slash < 0 ? "" : path[slash..];
        }
        var end = path.IndexOfAny(['?', '#']);
        if (end >= 0) path = path[..end];

        var route = new StringBuilder();
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = "/" + Segment(segment);
            // Whole segments only: what doesn't fit becomes "/*".
            if (route.Length + part.Length > RumLimits.MaxRouteChars - 2)
            {
                route.Append("/*");
                break;
            }
            route.Append(part);
        }
        return route.Length == 0 ? "/" : route.ToString();
    }

    private static string Segment(string raw)
    {
        if (Name().IsMatch(raw)) return raw;
        string s;
        try { s = Uri.UnescapeDataString(raw); } catch (UriFormatException) { return ":x"; }
        if (s.All(char.IsAsciiDigit)) return ":id";
        if (Guid.TryParseExact(s, "D", out _)) return ":uuid";
        if (s.Length >= 8 && s.All(char.IsAsciiHexDigit)) return ":hex";
        if (s.Contains('@')) return ":email";
        if (s.Length > 32 || (s.Length >= 16 && s.Any(char.IsAsciiLetter) && s.Any(char.IsAsciiDigit))) return ":token";
        if (!Safe().IsMatch(s)) return ":x";
        return s;
    }

    [GeneratedRegex(@"^:[A-Za-z_][A-Za-z0-9_]{0,31}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();

    [GeneratedRegex(@"^[A-Za-z0-9._~-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Safe();
}

/// <summary>A session or page-view id: 32 lower-case hex digits, made in the browser.</summary>
public static partial class RumSession
{
    [GeneratedRegex(@"^[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    public static partial Regex Id();
}
