using System.Text.RegularExpressions;

namespace Juice.Observability.RumGateway;

/// <summary>
/// What is masked in an error message, a stack and a log body (W-67 and W-80), in this order. The RUM Collector's <c>transform/redact_rum</c>
/// repeats exactly these (a test pins the two equal), and the browser SDK applies the same ones first; every pattern is written for .NET,
/// RE2 and JavaScript alike: no lookaround.
/// </summary>
internal static class RumMasks
{
    public static readonly IReadOnlyList<(string Pattern, string Replacement)> Patterns =
    [
        // A URL keeps its path: the query and fragment go (a ?token= in a stack frame).
        (@"(?i)(https?://[^\s?#""'<>)]*)[?#][^\s""'<>)]*", "$1"),
        // So does a path without a scheme.
        (@"(\/[^\s?#""'<>]*)[?#][^\s""'<>]*", "$1"),
        // W-67's two.
        (@"(?i)bearer\s+[A-Za-z0-9._~+/=-]{8,}", "Bearer ***"),
        (@"eyJ[A-Za-z0-9_-]+\.eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*", "***jwt***"),
        // A credential written as name=value or name: value.
        (@"(?i)\b(password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|authorization)\b\s*[:=]\s*[^\s&""',;]+", "$1=***"),
        (@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", "***email***"),
        // Card and account numbers: 13 to 19 digits, spaces or dashes between.
        (@"\b(?:\d[ -]?){12,18}\d\b", "***number***"),
        (@"\b[0-9]{1,3}(\.[0-9]{1,3}){3}\b", "***ip***"),
        // Keys, session ids and other long tokens.
        (@"[A-Za-z0-9_-]{24,}", "***token***"),
    ];

    // Linear time, as RE2 is: a 64 KB message without an @ would be quadratic for the e-mail pattern under backtracking.
    private static readonly (Regex Regex, string Replacement)[] Compiled =
        [.. Patterns.Select(p => (new Regex(p.Pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking), p.Replacement))];

    /// <summary><paramref name="text"/> masked, then cut to <paramref name="max"/> characters.</summary>
    public static string Apply(string text, int max)
    {
        foreach (var (regex, replacement) in Compiled) text = regex.Replace(text, replacement);
        return Cap(text, max);
    }

    /// <summary>At most <paramref name="max"/> characters, never half a surrogate pair.</summary>
    public static string Cap(string text, int max)
    {
        if (text.Length <= max) return text;
        return text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
    }
}
