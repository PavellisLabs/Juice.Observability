using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules;

namespace Juice.Observability.Api.Evidence
{
    internal sealed record MetricWindowId(string Metric, Guid Subject, DateTimeOffset From, DateTimeOffset To, int Step);

    /// <summary>
    /// The one place a reference is read: a kind in lower case and an id in exactly one spelling. An upper-case GUID is answered with the canonical one;
    /// anything else that isn't the canonical form (another offset, fractional seconds, a stray control character) is no reference at all.
    /// </summary>
    internal static class EvidenceRefs
    {
        public const string MetricWindowKind = "metric-window";

        private static readonly HashSet<string> GuidKinds = new(StringComparer.Ordinal) { "alert", "change", "incident", "health-transition", "release" };

        // MetricSpec's name pattern, with \z for $ so a trailing newline is no name.
        private static readonly Regex MetricName = new(MetricSpec.NamePattern[..^1] + @"\z", RegexOptions.CultureInvariant);

        public static bool TryCanonical(string? kind, string? id, [NotNullWhen(true)] out EvidenceRef? canonical)
        {
            canonical = null;
            if (kind is null || id is null)
            {
                return false;
            }
            if (GuidKinds.Contains(kind))
            {
                // TryParseExact trims white space, so the length is checked too.
                if (id.Length == 36 && Guid.TryParseExact(id, "D", out var guid))
                {
                    canonical = EvidenceRef.Of(kind, guid);
                }
            }
            else if (kind == MetricWindowKind)
            {
                canonical = MetricWindow(id);
            }
            return canonical is not null;
        }

        /// <summary>The window of a metric-window reference; null unless the id is canonical, so each window has one spelling.</summary>
        public static MetricWindowId? ParseMetricWindow(string id)
        {
            var parts = id.Split('|');
            if (parts.Length != 5 || !MetricName.IsMatch(parts[0]) || !Guid.TryParseExact(parts[1], "D", out var subject)
                || !Time(parts[2], out var from) || !Time(parts[3], out var to)
                || !int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var step))
            {
                return null;
            }
            try
            {
                return EvidenceRef.MetricWindow(parts[0], subject, from, to, step).Id == id ? new MetricWindowId(parts[0], subject, from, to, step) : null;
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        private static EvidenceRef? MetricWindow(string id) => ParseMetricWindow(id) is not null ? new EvidenceRef(MetricWindowKind, id) : null;

        private static bool Time(string text, out DateTimeOffset time)
            => DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out time);
    }
}
