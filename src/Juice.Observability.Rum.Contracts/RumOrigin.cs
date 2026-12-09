using System.Diagnostics.CodeAnalysis;

namespace Juice.Observability.Rum.Contracts;

/// <summary>
/// The canonical form of a browser origin: the API stores allowed origins in it and the Gateway compares a request's <c>Origin</c> with it.
/// Shared cases: <c>Vectors/origins.json</c>, which the browser SDK's tests run too.
/// </summary>
public static class RumOrigin
{
    /// <summary>
    /// <c>http</c> or <c>https</c>, lower-case scheme and host, an IDN host in punycode, no default port, no userinfo, path, query or fragment (one
    /// trailing <c>/</c> is dropped). <c>null</c>, wildcards, whitespace, control characters and anything over <see cref="RumLimits.MaxOriginChars"/> are refused.
    /// </summary>
    public static bool TryNormalize(string? raw, [NotNullWhen(true)] out string? origin)
    {
        origin = null;
        if (string.IsNullOrEmpty(raw) || raw.Length > RumLimits.MaxOriginChars
            || raw.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '*' or '@' or '?' or '#' or '\\' or '%'))
        {
            return false;
        }
        var start = raw.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }
        // Checked on the text, not the parsed Uri: Uri turns "/." and "/x/.." into "/".
        var slash = raw.IndexOf('/', start + 3);
        if (slash >= 0 && slash != raw.Length - 1)
        {
            return false;
        }
        if (!Uri.TryCreate(slash < 0 ? raw : raw[..slash], UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
        {
            return false;
        }
        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        origin = $"{uri.Scheme}://{host}{(uri.IsDefaultPort ? "" : $":{uri.Port}")}";
        return true;
    }
}
