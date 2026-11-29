using System.Text.RegularExpressions;

namespace Juice.Observability.Extensibility;

/// <summary>
/// The core's one text masking (core 2.0 M5, W-29): what it applies to change summaries, incident and merge notes and any text derived from telemetry. A module that stores or sends
/// such text calls this instead of copying the patterns, so a pattern added here protects the module too. It catches common secret shapes (URL credentials, JWTs, bearer and basic
/// tokens, the tokens of common services, <c>password=x</c> style assignments and command flags), not every secret, so text should still be written as text.
/// </summary>
public static partial class TextMasking
{
    /// <summary>What replaces a masked secret.</summary>
    public const string Mask = "[redacted]";

    /// <summary>
    /// Trims <paramref name="value"/>, turns control characters into spaces, masks secrets and cuts it to at most <paramref name="maxLength"/> characters (never inside a surrogate pair);
    /// null and empty text give an empty string.
    /// </summary>
    public static string Text(string? value, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        var text = (value ?? "").Trim();
        text = Control().Replace(text, " ");
        text = UrlCredentials().Replace(text, m => $"{m.Groups[1].Value}{Mask}@");
        text = Jwt().Replace(text, Mask);
        text = Bearer().Replace(text, m => $"{m.Groups[1].Value} {Mask}");
        text = KnownTokens().Replace(text, Mask);
        text = SecretAssignment().Replace(text, m => $"{m.Groups[1].Value}{m.Groups[2].Value}{Mask}");
        text = SecretFlag().Replace(text, m => $"{m.Groups[1].Value}{m.Groups[2].Value}{Mask}");
        return text.Length <= maxLength ? text : Cut(text, maxLength);
    }

    /// <summary>Cuts to at most <paramref name="maxLength"/> characters without splitting a surrogate pair: a lone high surrogate is not valid text and the database refuses it.</summary>
    private static string Cut(string text, int maxLength)
    {
        var end = maxLength > 0 && char.IsHighSurrogate(text[maxLength - 1]) && char.IsLowSurrogate(text[maxLength]) ? maxLength - 1 : maxLength;
        return text[..end];
    }

    [GeneratedRegex(@"[\p{Cc}]+")]
    private static partial Regex Control();

    [GeneratedRegex(@"\b([a-z][a-z0-9+.-]*://)[^\s/@]+@", RegexOptions.IgnoreCase)]
    private static partial Regex UrlCredentials();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}(\.[A-Za-z0-9_-]+)?")]
    private static partial Regex Jwt();

    [GeneratedRegex(@"\b(bearer|basic)\s+[A-Za-z0-9._~+/=-]{6,}", RegexOptions.IgnoreCase)]
    private static partial Regex Bearer();

    /// <summary>Prefixes of tokens from common services: GitHub, GitLab, Slack, AWS access keys, and private key headers.</summary>
    [GeneratedRegex(@"\b(gh[pousr]_[A-Za-z0-9]{10,}|github_pat_[A-Za-z0-9_]{10,}|glpat-[A-Za-z0-9_-]{10,}|xox[abprs]-[A-Za-z0-9-]{10,}|AKIA[0-9A-Z]{12,})\b|-----BEGIN [A-Z ]*PRIVATE KEY-----")]
    private static partial Regex KnownTokens();

    /// <summary><c>password=x</c>, <c>"api_key": "x"</c>, or a connection string's <c>Pwd=x;</c>. A quoted value may hold spaces.</summary>
    [GeneratedRegex(@"([\w.-]*(?:password|passwd|pwd|secret|token|api[-_ ]?key|access[-_ ]?key|private[-_ ]?key|credential|authorization)[\w.-]*[""']?)(\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^\s;,&]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretAssignment();

    /// <summary>A command line's <c>--password x</c>.</summary>
    [GeneratedRegex(@"(--?[\w-]*(?:password|passwd|pwd|secret|token|api[-_]?key)[\w-]*)(\s+)(?!-)(?:""[^""]*""|'[^']*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretFlag();
}
