using System.Globalization;

namespace Juice.Observability.Extensibility;

/// <summary>
/// A stable reference to one record of the platform. Kinds: <c>alert</c>, <c>change</c>, <c>incident</c>, <c>health-transition</c>, <c>release</c>, <c>metric-window</c>.
/// A metric-window id is <c>&lt;metric&gt;|&lt;subject&gt;|&lt;from&gt;|&lt;to&gt;|&lt;step&gt;</c> in whole seconds UTC (<c>yyyy-MM-ddTHH:mm:ssZ</c>), with <c>to - from</c> in (0, 7 d] and a step of 1..86400.
/// </summary>
public sealed record EvidenceRef(string Kind, string Id)
{
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>The id is the lower-case <c>D</c> form of the Guid.</summary>
    public static EvidenceRef Of(string kind, Guid id) => new(kind, id.ToString("D"));

    public static EvidenceRef MetricWindow(string metric, Guid subjectId, DateTimeOffset from, DateTimeOffset to, int stepSeconds)
    {
        ArgumentException.ThrowIfNullOrEmpty(metric);
        var span = to - from;
        if (span <= TimeSpan.Zero || span > TimeSpan.FromDays(7))
        {
            throw new ArgumentOutOfRangeException(nameof(to), "A metric window is longer than 0 and at most 7 days.");
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(stepSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(stepSeconds, 86400);
        var id = string.Join('|', metric, subjectId.ToString("D"), Format(from), Format(to), stepSeconds.ToString(CultureInfo.InvariantCulture));
        return new EvidenceRef("metric-window", id);
    }

    private static string Format(DateTimeOffset t) => t.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);
}
