using System.Text.RegularExpressions;

namespace Juice.Observability.RumGateway;

/// <summary>A user agent reduced to coarse dimensions (W-80); the raw string goes no further than this.</summary>
internal sealed partial record Agent(string Family, string Major, string Os, string Device)
{
    // First match wins: Edge, Opera and Samsung also say Chrome and Safari, Chrome also says Safari.
    private static readonly (string Family, Regex Pattern)[] Browsers =
    [
        ("edge", new(@"Edg(?:e|A|iOS)?/(\d{1,4})", RegexOptions.CultureInvariant)),
        ("opera", new(@"OPR/(\d{1,4})", RegexOptions.CultureInvariant)),
        ("samsung", new(@"SamsungBrowser/(\d{1,4})", RegexOptions.CultureInvariant)),
        ("firefox", new(@"(?:Firefox|FxiOS)/(\d{1,4})", RegexOptions.CultureInvariant)),
        ("chrome", new(@"(?:Chrome|CriOS)/(\d{1,4})", RegexOptions.CultureInvariant)),
        ("safari", new(@"Version/(\d{1,4})[^ ]* (?:Mobile/[^ ]+ )?Safari/", RegexOptions.CultureInvariant)),
    ];

    public static Agent Of(string? userAgent)
    {
        // Long enough for any real one; bounds the matching.
        var ua = (userAgent ?? "").Length > 512 ? userAgent![..512] : userAgent ?? "";
        var (family, major) = ("other", "");
        foreach (var (name, pattern) in Browsers)
        {
            if (pattern.Match(ua) is { Success: true } m)
            {
                (family, major) = (name, m.Groups[1].Value);
                break;
            }
        }
        var os = ua.Contains("Windows") ? "windows"
            : Has(ua, "iPhone", "iPad", "iPod") ? "ios"
            : ua.Contains("Android") ? "android"
            : ua.Contains("CrOS") ? "chromeos"
            : Has(ua, "Mac OS X", "Macintosh") ? "macos"
            : ua.Contains("Linux") ? "linux"
            : "other";
        var device = Has(ua, "iPad", "Tablet") || (os == "android" && !ua.Contains("Mobile")) ? "tablet"
            : Has(ua, "Mobi", "iPhone", "iPod") ? "mobile"
            : os is "windows" or "macos" or "linux" or "chromeos" ? "desktop"
            : "other";
        return new(family, major, os, device);
    }

    /// <summary>Crawlers and headless browsers: accepted with 202 and dropped (W-84).</summary>
    public static bool IsBot(string? userAgent) => userAgent is not null && Bot().IsMatch(userAgent);

    private static bool Has(string ua, params string[] parts) => parts.Any(ua.Contains);

    [GeneratedRegex("bot|crawl|spider|HeadlessChrome|Lighthouse", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Bot();
}
