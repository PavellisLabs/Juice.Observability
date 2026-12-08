using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Releases.Comparison
{
    internal sealed record VersionMinute(DateTimeOffset Minute, string RawVersion, int Instances);

    internal sealed record ComparisonPlan(string State, DateTimeOffset? HalfAt, string AfterScope, DateTimeOffset BeforeFrom, DateTimeOffset BeforeTo,
        DateTimeOffset? AfterFrom, DateTimeOffset? AfterTo, DateTimeOffset? FinalAt, IReadOnlyList<ComparisonOverlap> Overlaps, IReadOnlyList<string> NewVersionRaw);

    internal sealed record ComparisonOverlap(string Window, Guid ReleaseId, string ToVersion, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt);

    /// <summary>
    /// The windows, half-way point, scope and state of a release comparison, from the release, its neighbours and the rollout counts. Pure.
    /// Windows are half-open [from, to) in whole seconds UTC.
    /// </summary>
    internal static class ComparisonPlanner
    {
        private const int MaxRawVersions = 16;
        private static readonly TimeSpan MaxHorizon = TimeSpan.FromHours(24);
        private static readonly TimeSpan LateDataGrace = TimeSpan.FromMinutes(5);

        public static bool TryParseWindow(string? token, out TimeSpan window)
        {
            var minutes = token switch
            {
                null or "30m" => 30,
                "15m" => 15,
                "1h" => 60,
                "6h" => 360,
                _ => 0,
            };
            window = TimeSpan.FromMinutes(minutes);
            return minutes > 0;
        }

        /// <summary>The span the rollout query reads: from the start's minute to the horizon.</summary>
        public static (DateTimeOffset From, DateTimeOffset To) RolloutRange(Release release, IReadOnlyList<Release> neighbours, DateTimeOffset now)
        {
            var s = FloorTo(release.StartedAt, TimeSpan.TicksPerSecond);
            var horizon = Min(now, s + MaxHorizon);
            var next = Next(release, neighbours);
            return (FloorTo(s, TimeSpan.TicksPerMinute), next is null ? horizon : Min(horizon, next.StartedAt));
        }

        public static ComparisonPlan Plan(Release release, IReadOnlyList<Release> neighbours, IReadOnlyList<VersionMinute> rollout, TimeSpan window, DateTimeOffset now)
        {
            var s = FloorTo(release.StartedAt, TimeSpan.TicksPerSecond);
            var next = Next(release, neighbours);

            // The Reconciler's normalisation, so a version matches here exactly when it matches there.
            var normalizer = new Normalizer([]);
            var versions = rollout.Select(r => (r.Minute, Raw: r.RawVersion, Normal: normalizer.Value(r.RawVersion), r.Instances)).ToList();
            var matched = versions.Where(v => v.Normal == release.ToVersion).GroupBy(v => v.Raw, StringComparer.Ordinal)
                .OrderByDescending(g => g.Sum(v => (long)v.Instances)).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Take(MaxRawVersions).Select(g => g.Key).ToList();

            DateTimeOffset? halfAt;
            string scope;
            if (versions.Count > 0 && versions.All(v => v.Normal.Length == 0))
            {
                scope = "all-instances";
                halfAt = s;
            }
            else
            {
                scope = "new-version";
                halfAt = versions.GroupBy(v => v.Minute).OrderBy(g => g.Key)
                    .Where(g => g.Where(v => v.Normal == release.ToVersion).Sum(v => (long)v.Instances) * 2 >= g.Sum(v => (long)v.Instances))
                    .Select(g => (DateTimeOffset?)Max(s, g.Key)).FirstOrDefault();
            }

            DateTimeOffset? afterFrom = halfAt, afterTo = halfAt + window, finalAt = afterTo + LateDataGrace;
            var state = halfAt is not null ? (now >= finalAt ? "closed" : "open")
                : next is not null ? (next.ToVersion == release.FromVersion ? "rolled-back" : "superseded")
                : release.State == "stalled" || now >= s + MaxHorizon ? "stalled"
                : "waiting-half";

            var before = (From: s - window, To: s);
            (DateTimeOffset From, DateTimeOffset To)? after = afterFrom is { } f ? (f, afterTo!.Value) : null;
            return new ComparisonPlan(state, halfAt, scope, before.From, before.To, afterFrom, afterTo, finalAt,
                Overlaps(release, neighbours, before, after, now), scope == "all-instances" ? [] : matched);
        }

        public static int MinimumSamples(string signal, TimeSpan window) => signal switch
        {
            "errorRate" => 500,
            "latencyP95" => 200,
            "throughput" => (int)Math.Ceiling(window.TotalMinutes / 2),
            _ => throw new ArgumentOutOfRangeException(nameof(signal), signal, null),
        };

        public static string RowState(string planState, (double Value, long Samples)? before, (double Value, long Samples)? after, int minimum)
            => before is null && after is null ? "no-data"
            : planState is "waiting-half" or "stalled" or "open" ? "pending"
            : before is not { } b || after is not { } a || b.Samples < minimum || a.Samples < minimum ? "insufficient"
            : "ready";

        private static Release? Next(Release release, IReadOnlyList<Release> neighbours)
            => neighbours.Where(n => n.Id != release.Id && (n.StartedAt, n.Id).CompareTo((release.StartedAt, release.Id)) > 0)
                .OrderBy(n => n.StartedAt).ThenBy(n => n.Id).FirstOrDefault();

        // Another release's rollout runs from its start to its completion, else to the start of the release after it, else to now.
        private static List<ComparisonOverlap> Overlaps(Release release, IReadOnlyList<Release> neighbours,
            (DateTimeOffset From, DateTimeOffset To) before, (DateTimeOffset From, DateTimeOffset To)? after, DateTimeOffset now)
        {
            var ordered = neighbours.Where(n => n.Id != release.Id).Append(release).OrderBy(r => r.StartedAt).ThenBy(r => r.Id).ToList();
            var others = ordered.Select((r, i) => (Release: r, End: r.CompletedAt ?? (i + 1 < ordered.Count ? ordered[i + 1].StartedAt : now)))
                .Where(x => x.Release.Id != release.Id).ToList();

            IEnumerable<ComparisonOverlap> In(string name, (DateTimeOffset From, DateTimeOffset To)? span)
                => span is not { } w ? []
                : others.Where(x => x.Release.StartedAt < w.To && x.End > w.From)
                    .Select(x => new ComparisonOverlap(name, x.Release.Id, x.Release.ToVersion, x.Release.StartedAt, x.Release.CompletedAt));

            return [.. In("before", before), .. In("after", after)];
        }

        internal static DateTimeOffset FloorTo(DateTimeOffset value, long ticks)
            => new(value.UtcTicks - value.UtcTicks % ticks, TimeSpan.Zero);

        private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;

        private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;
    }
}
