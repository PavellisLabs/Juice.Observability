using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using static Juice.Observability.Discovery.ClickHouseTelemetrySource;
using Scope = Juice.Observability.Api.Modules.CoreServices.QueryScope;

namespace Juice.Observability.Api.Releases.Comparison
{
    /// <summary>
    /// The comparison of one release (see docs/releases.md): at most three ClickHouse queries, all through a <see cref="Scope"/> so the tenant key applies. The caller names the
    /// tenant and has already found the release in it.
    /// </summary>
    internal sealed class ComparisonReader(PlatformDbContext db, IReleases releases, ClickHouseTelemetrySource clickHouse, TimeProvider clock)
    {
        public const int MaxDependencies = 25;
        private const int MaxRolloutRows = 10_000;
        private const string EntrySpans = "SpanKind IN ('Server', 'Consumer')";
        private static readonly TimeSpan NeighbourLookback = TimeSpan.FromHours(24);

        private sealed record Stats(long Requests, long Errors, double P95Ms, long Minutes);

        internal sealed record Edge(Dependency Dependency, Service Source, Service? Target, Resource? Resource);

        public async Task<ReleaseComparison?> ReadAsync(string tenantKey, Guid tenantId, Release release, TimeSpan window, CancellationToken ct)
        {
            var service = await db.Services.AsNoTracking().SingleOrDefaultAsync(s => s.TenantId == tenantId && s.Id == release.ServiceId, ct);
            if (service is null)
            {
                return null;
            }
            var now = clock.GetUtcNow();
            var started = Floor(release.StartedAt);
            var neighbours = await releases.ListAsync(tenantId, release.ServiceId, release.Environment, started - NeighbourLookback, now, ct);
            var (from, to) = ComparisonPlanner.RolloutRange(release, neighbours, now);
            var rollout = to > from ? await RolloutAsync(tenantKey, service, release.Environment, from, to, ct) : [];
            var plan = ComparisonPlanner.Plan(release, neighbours, rollout, window, now);

            var (edges, truncated) = await EdgesAsync(tenantId, service, release.Environment, plan.BeforeFrom, ct);
            var before = await StatsAsync(tenantKey, service, release.Environment, edges, plan.BeforeFrom, plan.BeforeTo, null, ct);
            ComparisonSpan? afterSpan = null;
            Stats[]? after = null;
            if (plan is { AfterFrom: { } afterFrom, AfterTo: { } afterTo })
            {
                // An open window is measured to now, and never to less than a second.
                var end = Floor(afterTo < now ? afterTo : now);
                afterSpan = new ComparisonSpan(afterFrom, end > afterFrom ? end : afterFrom.AddSeconds(1));
                after = await StatsAsync(tenantKey, service, release.Environment, edges, afterSpan.From, afterSpan.To, plan.AfterScope == "new-version" ? plan.NewVersionRaw : null, ct);
            }

            var subjects = new[] { new ComparisonSubject("service", service.Id, service.Name) }
                .Concat(edges.Select(e => new ComparisonSubject("dependency", e.Dependency.Id, e.Target?.Name ?? e.Resource!.DisplayName))).ToList();
            var beforeSpan = new ComparisonSpan(plan.BeforeFrom, plan.BeforeTo);
            var rows = new List<ComparisonRow>();
            for (var i = 0; i < subjects.Count; i++)
            {
                foreach (var signal in Signals)
                {
                    var b = Measure(signal, subjects[i], beforeSpan, before[i], "all", window, plan.BeforeTo - plan.BeforeFrom);
                    var a = afterSpan is null ? null : Measure(signal, subjects[i], afterSpan, after![i], plan.AfterScope == "new-version" ? "new-version" : "all", window, afterSpan.To - afterSpan.From);
                    var minimum = ComparisonPlanner.MinimumSamples(signal.Name, window);
                    rows.Add(new ComparisonRow(signal.Name, subjects[i], signal.Unit, b, a, minimum,
                        ComparisonPlanner.RowState(plan.State, b is null ? null : (b.Value, b.Samples), a is null ? null : (a.Value, a.Samples), minimum)));
                }
            }
            return new ReleaseComparison(EvidenceRef.Of("release", release.Id), Label(window), plan.State, plan.HalfAt, plan.AfterScope, beforeSpan, afterSpan, plan.FinalAt,
                plan.Overlaps.Select(o => new ComparisonOverlapDto(o.Window, o.ReleaseId, o.ToVersion, o.StartedAt, o.CompletedAt)).ToList(), rows, truncated);
        }

        private sealed record Signal(string Name, string Unit);

        private static readonly Signal[] Signals = [new("errorRate", "ratio"), new("latencyP95", "ms"), new("throughput", "{request}/min")];

        private static ComparisonMeasure? Measure(Signal signal, ComparisonSubject subject, ComparisonSpan span, Stats stats, string scope, TimeSpan window, TimeSpan measured)
        {
            if (stats.Requests == 0)
            {
                return null;
            }
            var (value, samples) = signal.Name switch
            {
                "errorRate" => ((double)stats.Errors / stats.Requests, stats.Requests),
                "latencyP95" => (stats.P95Ms, stats.Requests),
                _ => (stats.Requests / measured.TotalMinutes, stats.Minutes),
            };
            return new ComparisonMeasure(value, samples, EvidenceRef.MetricWindow($"comparison.{signal.Name}.{scope}", subject.Id, span.From, span.To, (int)window.TotalSeconds));
        }

        private static string Label(TimeSpan window) => window.TotalMinutes switch { 15 => "15m", 30 => "30m", 60 => "1h", _ => "6h" };

        private static DateTimeOffset Floor(DateTimeOffset time) => ComparisonPlanner.FloorTo(time, TimeSpan.TicksPerSecond);

        /// <summary>Query 1: the service's entry spans, instances per minute and raw version, over the rollout range.</summary>
        private async Task<IReadOnlyList<VersionMinute>> RolloutAsync(string tenantKey, Service service, string environment, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        {
            var scope = ServiceScope(tenantKey, service, environment, from, to, MaxRolloutRows);
            return await clickHouse.QueryAsync($"""
                SELECT toStartOfMinute(Timestamp) AS m, JuiceServiceVersion AS v,
                       uniqExact(if(JuiceServiceInstance != '', JuiceServiceInstance, concat(lowerUTF8(JuiceHostName), ':', JuiceProcessPid))) AS n
                FROM otel.otel_traces
                WHERE {scope.Where("Timestamp")} AND {EntrySpans}
                GROUP BY m, v ORDER BY m LIMIT {Limit}
                """, scope.Window, r => new VersionMinute(Utc(r.GetValue(0)), r.GetString(1), (int)Convert.ToInt64(r.GetValue(2))), ct, scope.Parameters);
        }

        private static Scope ServiceScope(string tenantKey, Service service, string environment, DateTimeOffset from, DateTimeOffset to, int limit)
        {
            var scope = new Scope(new TelemetryWindow(tenantKey, from, to, limit));
            scope.Conditions.Add(scope.ServiceCondition(service));
            scope.Conditions.Add(scope.EnvironmentCondition(environment));
            return scope;
        }

        /// <summary>The service's edges in the environment seen since <paramref name="since"/>, newest first, at most <see cref="MaxDependencies"/>, with their ends (all in the tenant).</summary>
        private async Task<(List<Edge> Edges, bool Truncated)> EdgesAsync(Guid tenantId, Service service, string environment, DateTimeOffset since, CancellationToken ct)
        {
            var found = await db.Dependencies.AsNoTracking()
                .Where(d => d.TenantId == tenantId && d.SourceServiceId == service.Id && d.LastSeen >= since
                    && db.Environments.Any(e => e.TenantId == tenantId && e.Id == d.EnvironmentId && e.Key == environment))
                .OrderByDescending(d => d.LastSeen).ThenBy(d => d.Id).Take(MaxDependencies + 1).ToListAsync(ct);
            var kept = found.Take(MaxDependencies).ToList();
            var targetIds = kept.Select(d => d.TargetServiceId).OfType<Guid>().ToList();
            var resourceIds = kept.Select(d => d.TargetResourceId).OfType<Guid>().ToList();
            var targets = await db.Services.AsNoTracking().Where(s => s.TenantId == tenantId && targetIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
            var resources = await db.Resources.AsNoTracking().Where(r => r.TenantId == tenantId && resourceIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
            return (Ends(kept, service, targets, resources), found.Count > MaxDependencies);
        }

        /// <summary>
        /// Each dependency with its ends. One whose target was retired after the dependencies were read (the reads share no transaction, and
        /// its row goes with the target by cascade) is left out rather than failing the comparison (#337).
        /// </summary>
        internal static List<Edge> Ends(IEnumerable<Dependency> dependencies, Service source, IReadOnlyDictionary<Guid, Service> targets, IReadOnlyDictionary<Guid, Resource> resources) =>
            dependencies.Select(d => d.TargetServiceId is { } t
                    ? targets.TryGetValue(t, out var target) ? new Edge(d, source, target, null) : null
                    : resources.TryGetValue(d.TargetResourceId!.Value, out var resource) ? new Edge(d, source, null, resource) : null)
                .OfType<Edge>().ToList();

        /// <summary>Queries 2 and 3: the service's entry spans and each edge's calling spans in one window, in one query. <paramref name="versions"/> keeps only those raw versions.</summary>
        private async Task<Stats[]> StatsAsync(string tenantKey, Service service, string environment, List<Edge> edges, DateTimeOffset from, DateTimeOffset to,
            IReadOnlyList<string>? versions, CancellationToken ct)
        {
            var scope = ServiceScope(tenantKey, service, environment, from, to, 1);
            if (versions is not null)
            {
                scope.Conditions.Add($"JuiceServiceVersion IN {scope.Add("Array(String)", versions.ToArray())}");
            }
            // Each subject's condition is written once, as d0 (the entry spans), d1 ... (the edges).
            var flags = new[] { $"{EntrySpans} AND {Folded(scope.Where("Timestamp"))}" }.Concat(edges.Select(e => TelemetryEndpoints.DependencyCondition(scope, e.Source, e.Target, e.Resource))).ToList();
            var aliases = string.Join(", ", flags.Select((f, i) => $"({f}) AS d{i}"));
            var columns = string.Join(", ", flags.Select((_, i) => $"countIf(d{i}), countIf(StatusCode = 'Error' AND d{i}), quantileDeterministicIf(0.95)(Duration, cityHash64(SpanId), d{i}), uniqExactIf(toStartOfMinute(Timestamp), d{i})"));
            var rows = await clickHouse.QueryAsync($"""
                WITH {aliases} SELECT {columns} FROM otel.otel_traces WHERE {scope.Where("Timestamp")}
                """, scope.Window, r => flags.Select((_, i) =>
                {
                    var requests = Convert.ToInt64(r.GetValue(i * 4));
                    return new Stats(requests, Convert.ToInt64(r.GetValue(i * 4 + 1)), requests == 0 ? 0 : Convert.ToDouble(r.GetValue(i * 4 + 2)) / 1e6, Convert.ToInt64(r.GetValue(i * 4 + 3)));
                }).ToArray(), ct, scope.Parameters);
            return rows[0];
        }
    }

    /// <summary>
    /// Comparisons by (tenant, release, window), per replica: one computation per key at a time, shared by the reads that arrive meanwhile. Only a closed comparison (now past
    /// its final time) is kept, for an hour; any other, and a failed computation, is dropped when it lands. A key starts with the tenant, and a read asks only after the route
    /// tenant's lookup.
    /// </summary>
    internal sealed class ComparisonCache(TimeProvider clock)
    {
        public static readonly TimeSpan ClosedFor = TimeSpan.FromHours(1);

        private sealed class Entry(Lazy<Task<ReleaseComparison?>> task)
        {
            public Lazy<Task<ReleaseComparison?>> Task { get; } = task;
            public DateTimeOffset Expires { get; set; } = DateTimeOffset.MaxValue;
        }

        private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 2000 });
        private readonly object _gate = new();

        /// <summary>
        /// The shared computation runs on its first caller's token. A waiter that sees it cancelled by that caller (not by itself) computes once on its own token,
        /// as a fresh entry.
        /// </summary>
        public async Task<ReleaseComparison?> GetAsync(Guid tenantId, Guid releaseId, TimeSpan window, Func<Task<ReleaseComparison?>> compute, CancellationToken ct = default)
        {
            try
            {
                return await SharedAsync(tenantId, releaseId, window, compute);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return await SharedAsync(tenantId, releaseId, window, compute);
            }
        }

        private async Task<ReleaseComparison?> SharedAsync(Guid tenantId, Guid releaseId, TimeSpan window, Func<Task<ReleaseComparison?>> compute)
        {
            var key = (tenantId, releaseId, window);
            Entry entry;
            lock (_gate)
            {
                var now = clock.GetUtcNow();
                if (!_cache.TryGetValue(key, out Entry? found) || found!.Expires <= now)
                {
                    found = new Entry(new Lazy<Task<ReleaseComparison?>>(compute));
                    // At SizeLimit the cache refuses the entry: only sharing is lost (a duplicate computation), and memory stays bounded.
                    _cache.Set(key, found, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = ClosedFor });
                }
                entry = found;
            }
            try
            {
                var result = await entry.Task.Value;
                Land(key, entry, result?.State == "closed");
                return result;
            }
            catch
            {
                Land(key, entry, false);
                throw;
            }
        }

        /// <summary>The computation is done: a closed result is kept (from the first read that sees it land), anything else is dropped.</summary>
        private void Land(object key, Entry entry, bool keep)
        {
            lock (_gate)
            {
                if (keep && entry.Expires == DateTimeOffset.MaxValue)
                {
                    entry.Expires = clock.GetUtcNow() + ClosedFor;
                }
                else if (!keep && _cache.TryGetValue(key, out Entry? current) && current == entry)
                {
                    _cache.Remove(key);
                }
            }
        }
    }
}
