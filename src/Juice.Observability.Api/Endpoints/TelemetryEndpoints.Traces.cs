using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Scope = Juice.Observability.Api.Modules.CoreServices.QueryScope;
using static Juice.Observability.Discovery.ClickHouseTelemetrySource;

namespace Juice.Observability.Api.Endpoints
{
    public static partial class TelemetryEndpoints
    {
        // ─── traces ───

        /// <summary>A span's HTTP status code: the current key, else the one instrumentations used before semantic conventions 1.23 (ADR-033).</summary>
        private const string HttpStatusCode = "if(SpanAttributes['http.response.status_code'] != '', SpanAttributes['http.response.status_code'], SpanAttributes['http.status_code'])";

        /// <summary>
        /// Traces with at least one span meeting every filter in the window, newest first. <c>status=error</c> keeps traces
        /// with a failed span, <c>status=ok</c> traces without one; the duration bounds apply to the matching span. Traces are
        /// ordered by their latest matching span; to page back, pass <c>nextCursor</c> as <c>cursor</c> with the same window.
        /// <c>httpStatus=4xx</c> (2xx to 5xx) keeps traces whose root span answered with an HTTP status of that class, whichever span the
        /// other filters match (#263). <c>entry=true</c> keeps only matching spans that are entry spans, so <c>operation</c> names where the trace entered the service.
        /// </summary>
        private static Task<IResult> SearchTracesAsync(HttpContext http, PlatformDbContext db, ClickHouseTelemetrySource clickHouse,
            TimeProvider clock, [AsParameters] Filter filter, string? status, string? httpStatus, double? minDurationMs, double? maxDurationMs, int? limit,
            string? cursor, bool? entry, CancellationToken ct) => Run(async () =>
        {
            if (Limit(limit, out var take) is { } invalid) return invalid;
            if (!Position.TryParse(cursor, out var after) || after is { Key: var key } && !TraceIdPattern.IsMatch(key)) return BadCursor();
            if (status is not (null or "error" or "ok")) return Bad("Invalid status", "status is error or ok.");
            if (httpStatus is not (null or "2xx" or "3xx" or "4xx" or "5xx")) return Bad("Invalid HTTP status", "httpStatus is 2xx, 3xx, 4xx or 5xx.");
            if (minDurationMs is < 0 || maxDurationMs is < 0) return Bad("Invalid duration", "Durations are zero or more.");
            var scope = await ScopeAsync(http, db, clock, filter, take + 1, MaxSearchRange, ct);
            if (status == "error") scope.SpanConditions.Add("StatusCode = 'Error'");
            if (entry == true) scope.SpanConditions.Add(EntrySpan(scope, $" AND Timestamp >= {SliceFrom}"));
            if (httpStatus is not null)
            {
                scope.SpanConditions.Add($"""
                    TraceId IN (SELECT TraceId FROM otel.otel_traces
                        WHERE {Tenant} AND Timestamp >= {From} - INTERVAL 1 HOUR AND Timestamp < {To} + INTERVAL 1 HOUR
                          AND ParentSpanId = '' AND match({HttpStatusCode}, {scope.Add("String", $"^{httpStatus[0]}[0-9][0-9]$")}))
                    """);
            }
            if (minDurationMs is { } min) scope.SpanConditions.Add($"Duration >= {scope.Add("UInt64", (ulong)(min * 1_000_000))}");
            if (maxDurationMs is { } max) scope.SpanConditions.Add($"Duration <= {scope.Add("UInt64", (ulong)(max * 1_000_000))}");
            var afterCondition = after is { } a
                ? $"HAVING (toUnixTimestamp64Nano(last), TraceId) < ({scope.Add("Int64", a.Nanos)}, {scope.Add("String", a.Key)})"
                : "";
            // The matching traces in a stable order (latest matching span, then trace id), then every span of those traces
            // near the window (a trace may start before it). status=ok is applied after paging, so the cursor still moves on.
            // The matching is read newest slice first (QueryNewestFirstAsync); the spans are still read around the whole window.
            const string Root = "ParentSpanId = ''";
            var sql = $"""
                WITH matched AS (
                    SELECT TraceId, max(Timestamp) AS last FROM otel.otel_traces
                    WHERE {scope.Where("Timestamp", spans: true)} AND Timestamp >= {SliceFrom}
                    GROUP BY TraceId {afterCondition}
                    ORDER BY last DESC, TraceId DESC LIMIT {ClickHouseTelemetrySource.Limit}
                )
                SELECT s.*, toUnixTimestamp64Nano(m.last) FROM (
                SELECT TraceId, min(Timestamp) AS started,
                       max(toUnixTimestamp64Nano(Timestamp) + Duration) - min(toUnixTimestamp64Nano(Timestamp)) AS duration,
                       if(countIf({Root}) > 0, argMinIf(ServiceName, Timestamp, {Root}), argMin(ServiceName, Timestamp)),
                       if(countIf({Root}) > 0, argMinIf(SpanName, Timestamp, {Root}), argMin(SpanName, Timestamp)),
                       if(countIf({Root}) > 0, argMinIf({Environment}, Timestamp, {Root}), argMin({Environment}, Timestamp)),
                       if(countIf({Root}) > 0, argMinIf({Instance}, Timestamp, {Root}), argMin({Instance}, Timestamp)),
                       if(countIf({Root}) > 0, argMinIf({Host}, Timestamp, {Root}), argMin({Host}, Timestamp)),
                       count() AS spans, countIf(StatusCode = 'Error') AS errors, groupUniqArray(20)(toString(ServiceName))
                FROM otel.otel_traces
                WHERE {Tenant} AND Timestamp >= {From} - INTERVAL 1 HOUR AND Timestamp < {To} + INTERVAL 1 HOUR
                  AND TraceId IN (SELECT TraceId FROM matched)
                GROUP BY TraceId
                ) AS s INNER JOIN matched AS m ON s.TraceId = m.TraceId
                ORDER BY m.last DESC, s.TraceId DESC
                """;
            var rows = await clickHouse.QueryNewestFirstAsync(sql, scope.Window, r => (Trace: new TraceSummaryDto(r.GetString(0), Utc(r.GetValue(1)),
                Ms(r.GetValue(2)), r.GetString(3), r.GetString(4), NonEmpty(r.GetString(5)), NonEmpty(r.GetString(6)), NonEmpty(r.GetString(7)),
                Convert.ToInt64(r.GetValue(8)), Convert.ToInt64(r.GetValue(9)), ((string[])r.GetValue(10)).Order(StringComparer.Ordinal).ToList()),
                Position: new Position(Convert.ToInt64(r.GetValue(11)), r.GetString(0))), scope.Window.Limit, ct, scope.Parameters, after?.Time,
                sliced: filter.TraceId is not { Length: > 0 } && filter.SpanId is not { Length: > 0 });
            var page = rows.Take(take).ToList();
            var next = rows.Count > take ? page[^1].Position.Encode() : null;
            var traces = page.Select(r => r.Trace).Where(t => status != "ok" || t.ErrorCount == 0).ToList();
            // The roots' paths and HTTP status codes are read apart from the summaries: inside the GROUP BY they'd read the whole attributes column of every span.
            var roots = traces.Count == 0 ? [] : await clickHouse.QueryAsync($"""
                SELECT TraceId, SpanAttributes['url.path'], {HttpStatusCode} FROM otel.otel_traces
                WHERE {Tenant} AND Timestamp >= {From} - INTERVAL 1 HOUR AND Timestamp < {To} + INTERVAL 1 HOUR
                  AND TraceId IN {"{ids:Array(String)}"} AND ParentSpanId = ''
                  AND (SpanAttributes['url.path'] != '' OR {HttpStatusCode} != '')
                """, scope.Window, r => (TraceId: r.GetString(0), Path: NonEmpty(r.GetString(1)),
                    Code: int.TryParse(r.GetString(2), out var code) && code is >= 100 and <= 599 ? code : (int?)null), ct,
                new Dictionary<string, object> { ["ids"] = traces.Select(t => t.TraceId).ToArray() });
            var rootOf = roots.GroupBy(p => p.TraceId).ToDictionary(g => g.Key, g => g.First());
            return Results.Ok(new TelemetryPage<TraceSummaryDto>(
                traces.Select(t => rootOf.TryGetValue(t.TraceId, out var root) ? t with { RootPath = root.Path, RootStatusCode = root.Code } : t).ToList(),
                next is not null, next));
        });

        /// <summary>
        /// Every span of one trace (at most <see cref="MaxSpans"/>), in start order, with the platform id of its service and,
        /// for a call, its target: the service running the child span, or the database or destination discovery recorded.
        /// </summary>
        private static Task<IResult> GetTraceAsync(HttpContext http, PlatformDbContext db, ClickHouseTelemetrySource clickHouse,
            IOptions<DiscoveryOptions> discovery, string traceId, CancellationToken ct)
            => Run(async () =>
        {
            traceId = TraceIdOf(traceId);
            var tenantKey = (string)http.Items[TenantKeyItem]!;
            var parameters = new Dictionary<string, object> { ["trace"] = traceId };
            var bounds = await TraceBoundsAsync(clickHouse, tenantKey, parameters, ct) ?? throw Missing("Trace");
            var window = new TelemetryWindow(tenantKey, bounds.Start.AddMinutes(-1), bounds.End.AddMinutes(1), MaxSpans + 1);
            var spans = await clickHouse.QueryAsync($"""
                SELECT SpanId, ParentSpanId, ServiceName, {Environment}, {Instance}, {Host}, SpanName, SpanKind, Timestamp, Duration,
                       StatusCode, StatusMessage, ScopeName, ScopeVersion, SpanAttributes, Events.Name, Events.Timestamp,
                       Events.Attributes, Links.TraceId, Links.SpanId, JuiceServiceNamespace,
                       SpanAttributes['messaging.system'], SpanAttributes['messaging.destination.name'],
                       if(SpanAttributes['db.system.name'] != '', SpanAttributes['db.system.name'], SpanAttributes['db.system']),
                       SpanAttributes['db.namespace'], SpanAttributes['server.address']
                FROM otel.otel_traces
                WHERE {Tenant} AND Timestamp >= {From} AND Timestamp < {To} AND TraceId = {"{trace:String}"}
                ORDER BY Timestamp
                LIMIT {ClickHouseTelemetrySource.Limit}
                """, window, r => (Span: new SpanDto(r.GetString(0), NonEmpty(r.GetString(1)), null, r.GetString(2), NonEmpty(r.GetString(3)),
                    NonEmpty(r.GetString(4)), NonEmpty(r.GetString(5)), r.GetString(6), r.GetString(7), Utc(r.GetValue(8)), Ms(r.GetValue(9)),
                    r.GetString(10), NonEmpty(r.GetString(11)), NonEmpty(r.GetString(12)), NonEmpty(r.GetString(13)), Bounded(r.GetValue(14)),
                    ((string[])r.GetValue(15)).Select((name, i) => new SpanEventDto(name, Utc(((Array)r.GetValue(16)).GetValue(i)!),
                        Bounded(((Array)r.GetValue(17)).GetValue(i)!))).Take(MaxAttributes).ToList(),
                    ((string[])r.GetValue(18)).Zip((string[])r.GetValue(19)).Take(MaxAttributes).Select(l => new SpanLinkDto(l.First, l.Second)).ToList(),
                    null),
                    Use: new ResourceUseObservation
                    {
                        ServiceNamespace = r.GetString(20), ServiceName = r.GetString(2), SpanKind = r.GetString(7),
                        MessagingSystem = r.GetString(21), MessagingDestination = r.GetString(22), DbSystem = r.GetString(23),
                        DbNamespace = r.GetString(24), ServerAddress = r.GetString(25),
                    }),
                ct, parameters);
            // Another tenant's trace and an unknown one look the same.
            if (spans.Count == 0) throw Missing("Trace");

            // Platform ids, by the same normalization discovery uses.
            var normalizer = new Normalizer(discovery.Value.Aliases);
            var tenantId = await db.Tenants.AsNoTracking().Where(t => t.Key == tenantKey).Select(t => t.Id).SingleAsync(ct);
            var services = (await db.Services.AsNoTracking().Where(s => s.TenantId == tenantId).Select(s => new { s.Id, s.Namespace, s.Name }).ToListAsync(ct))
                .ToDictionary(s => (s.Namespace, s.Name), s => s.Id);
            Guid? ServiceIdOf(ResourceUseObservation o)
                => normalizer.Service(o.ServiceNamespace, o.ServiceName) is { } key && services.TryGetValue(key, out var id) ? id : null;
            var resourceKeys = spans.Select(s => normalizer.UsedResource(s.Use)).OfType<ResourceKey>().Select(k => k.Key).Distinct().ToList();
            var resources = (await db.Resources.AsNoTracking().Where(r => r.TenantId == tenantId && resourceKeys.Contains(r.Key))
                .Select(r => new { r.Id, r.Type, r.Key, r.DisplayName }).ToListAsync(ct)).ToDictionary(r => (r.Type, r.Key));
            // An instance whose key discovery derived (no service.instance.id) has no name on its spans to match.
            var instanceKeys = spans.Select(s => s.Span.Instance).OfType<string>().Distinct().ToList();
            var instances = (await (
                from i in db.Instances.AsNoTracking()
                join e in db.Environments.AsNoTracking() on i.EnvironmentId equals e.Id
                where i.TenantId == tenantId && i.KeySource == InstanceKeySource.Observed && instanceKeys.Contains(i.InstanceKey)
                select new { i.Id, i.ServiceId, Environment = e.Key, i.InstanceKey }).ToListAsync(ct))
                .ToDictionary(i => (i.ServiceId, i.Environment, i.InstanceKey), i => i.Id);
            Guid? InstanceIdOf((SpanDto Span, ResourceUseObservation Use) s)
            {
                var environment = s.Span.Environment?.Trim().ToLowerInvariant();
                return s.Span.Instance is { } key && ServiceIdOf(s.Use) is { } serviceId
                    && instances.TryGetValue((serviceId, string.IsNullOrEmpty(environment) ? Normalizer.UnspecifiedEnvironment : environment, key), out var id)
                    ? id : null;
            }
            var children = spans.Where(s => s.Span.ParentSpanId is not null).ToLookup(s => s.Span.ParentSpanId!, StringComparer.Ordinal);

            SpanTargetDto? TargetOf((SpanDto Span, ResourceUseObservation Use) s)
            {
                if (s.Span.Kind is not ("Client" or "Producer" or "Consumer")) return null;
                var callee = children[s.Span.SpanId].FirstOrDefault(c => c.Span.Service != s.Span.Service && c.Span.Kind is "Server" or "Consumer");
                if (callee.Span is not null && ServiceIdOf(callee.Use) is { } calleeId)
                    return new SpanTargetDto("service", calleeId, callee.Span.Service);
                return normalizer.UsedResource(s.Use) is { } key && resources.TryGetValue((key.Type, key.Key), out var resource)
                    ? new SpanTargetDto("resource", resource.Id, resource.DisplayName)
                    : null;
            }
            var result = spans.Take(MaxSpans).Select(s => s.Span with { ServiceId = ServiceIdOf(s.Use), Target = TargetOf(s), InstanceId = InstanceIdOf(s) }).ToList();
            return Results.Ok(new TraceDto(traceId, result, spans.Count > MaxSpans));
        });

        // ─── operations ───

        // Cost (W-86): ScopeName is a plain String, and read for every span of a service it tripled the operations query's read_bytes;
        // the attributes map read for every consumer span took 45 times its memory. So only the subqueries read them, where kind and
        // name prune the granules, and the outer queries match on columns they read anyway: the service, the name, and the start time.

        /// <summary>
        /// A message's processing: a consumer span, or a Juice outbox delivery (an internal <c>deliver</c> span, W-86). <paramref name="slice"/>
        /// narrows the subquery further, as a newest-first search's slice.
        /// </summary>
        private static string MessageSpan(Scope scope, string slice = "") => $"""
            (SpanKind = 'Consumer' OR (SpanKind = 'Internal' AND startsWith(SpanName, 'deliver ') AND (ServiceName, JuiceServiceNamespace, SpanName) IN (
                SELECT ServiceName, JuiceServiceNamespace, SpanName FROM otel.otel_traces
                WHERE {scope.Where("Timestamp")}{slice} AND SpanKind = 'Internal' AND startsWith(SpanName, 'deliver ') AND ScopeName = 'Juice')))
            """;

        /// <summary>Where a trace enters a service: a request, a message, or a root (background work such as a poll).</summary>
        private static string EntrySpan(Scope scope, string slice = "") => $"(SpanKind = 'Server' OR {MessageSpan(scope, slice)} OR ParentSpanId = '')";

        private static string Group(Scope scope) => $"multiIf(SpanKind = 'Server', 'request', {MessageSpan(scope)}, 'message', 'background')";


        /// <summary>
        /// A service's operations: its entry spans by name and kind, in groups (request, message, background), requests and messages
        /// first, then busiest first, with throughput, error rate and latency percentiles over the window. The count is of processing
        /// spans: a retried message counts once per attempt, a folded transport span not at all.
        /// </summary>
        private static Task<IResult> ListOperationsAsync(HttpContext http, PlatformDbContext db, ClickHouseTelemetrySource clickHouse,
            TimeProvider clock, Guid? serviceId, string? environment, Guid? instanceId, DateTimeOffset? from, DateTimeOffset? to, int? limit,
            CancellationToken ct) => Run(async () =>
        {
            if (serviceId is null) return Bad("Invalid serviceId", "serviceId is required.");
            if (Limit(limit, out var take) is { } invalid) return invalid;
            var scope = await ScopeAsync(http, db, clock, new Filter
            {
                ServiceId = serviceId, Environment = environment, InstanceId = instanceId, From = from, To = to,
            }, take + 1, MaxSeriesRange, ct);
            var seconds = Math.Max(1, (scope.Window.To - scope.Window.From).TotalSeconds);
            var rows = await clickHouse.QueryAsync($"""
                SELECT SpanName, toString(SpanKind), count() AS n, countIf(StatusCode = 'Error') / n,
                       quantiles(0.5, 0.95, 0.99)(Duration), max(Timestamp), {Group(scope)} AS grp
                FROM otel.otel_traces
                WHERE {scope.Where("Timestamp")} AND {EntrySpan(scope)} AND {Folded(scope.Where("Timestamp"))}
                GROUP BY SpanName, SpanKind, grp
                ORDER BY grp = 'background', n DESC
                LIMIT {ClickHouseTelemetrySource.Limit}
                """, scope.Window, r =>
                {
                    var q = ((Array)r.GetValue(4)).Cast<object>().Select(Ms).ToArray();
                    var count = Convert.ToInt64(r.GetValue(2));
                    return new OperationDto(r.GetString(0), r.GetString(1), count, count / seconds, Convert.ToDouble(r.GetValue(3)),
                        q[0], q[1], q[2], Utc(r.GetValue(5)), r.GetString(6));
                }, ct, scope.Parameters);
            return Results.Ok(new TelemetryPage<OperationDto>(rows.Take(take).ToList(), rows.Count > take));
        });

        // ─── dependencies ───

        /// <summary>Beyond this many edges a graph can't be read anyway, and each one adds to the query.</summary>
        private const int MaxDependencyStats = 200;
        /// <summary>Edges counted by one query, which keeps its parameters to a size every server accepts.</summary>
        private const int DependencyStatsBatch = 25;

        /// <summary>
        /// Calls, error rate and p95 of each edge in the window, for colouring and labelling the graph: the same spans as an edge's evidence.
        /// Edges with no calls in the window are returned with a count of 0 and no p95.
        /// </summary>
        private static Task<IResult> ListDependencyStatsAsync(HttpContext http, PlatformDbContext db, ClickHouseTelemetrySource clickHouse,
            TimeProvider clock, string? environment, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) => Run(async () =>
        {
            var filter = new Filter { Environment = environment, From = from, To = to };
            // Validates the window, and serves the first batch's query.
            Scope? next = await ScopeAsync(http, db, clock, filter, 1, MaxSeriesRange, ct);
            var tenantId = await db.Tenants.AsNoTracking().Where(t => t.Key == next.Window.TenantKey).Select(t => t.Id).SingleAsync(ct);
            var dependencies = await db.Dependencies.AsNoTracking().Where(d => d.TenantId == tenantId)
                .OrderByDescending(d => d.LastSeen).ThenBy(d => d.Id).Take(MaxDependencyStats + 1).ToListAsync(ct);
            var counted = dependencies.Take(MaxDependencyStats).ToList();
            // Every edge's ends in two queries, not one or two per edge.
            var serviceIds = counted.Select(d => d.SourceServiceId).Concat(counted.Select(d => d.TargetServiceId).OfType<Guid>()).Distinct().ToList();
            var resourceIds = counted.Where(d => d.TargetServiceId is null).Select(d => d.TargetResourceId).OfType<Guid>().Distinct().ToList();
            var services = await db.Services.AsNoTracking().Where(s => s.TenantId == tenantId && serviceIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
            var resources = await db.Resources.AsNoTracking().Where(r => r.TenantId == tenantId && resourceIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
            var items = new List<DependencyStatsDto>();
            foreach (var batch in counted.Chunk(DependencyStatsBatch))
            {
                // Each query has its own parameters.
                var scope = next ?? await ScopeAsync(http, db, clock, filter, 1, MaxSeriesRange, ct);
                next = null;
                var conditions = batch.Select(d => DependencyCondition(scope, services[d.SourceServiceId],
                    d.TargetServiceId is { } target ? services[target] : null,
                    d.TargetServiceId is null ? resources[d.TargetResourceId!.Value] : null)).ToList();
                var columns = string.Join(", ", conditions.Select(c => $"countIf({c}), countIf(StatusCode = 'Error' AND ({c})), quantileIf(0.95)(Duration, {c})"));
                var rows = await clickHouse.QueryAsync($"""
                    SELECT {columns} FROM otel.otel_traces WHERE {scope.Where("Timestamp", spans: true)}
                    """, scope.Window, r => batch.Select((dependency, i) =>
                    {
                        var (count, errors) = (Convert.ToInt64(r.GetValue(i * 3)), Convert.ToInt64(r.GetValue(i * 3 + 1)));
                        return new DependencyStatsDto(dependency.Id, count, count > 0 ? (double)errors / count : 0, count > 0 ? Ms(r.GetValue(i * 3 + 2)) : null);
                    }).ToList(), ct, scope.Parameters);
                items.AddRange(rows[0]);
            }
            return Results.Ok(new DependencyStatsPageDto(items, dependencies.Count > MaxDependencyStats));
        });

        /// <summary>
        /// Evidence for one dependency edge from the caller's spans: call count, error rate, p95, last seen, and the slowest
        /// and most recent failed traces as representatives.
        /// </summary>
        private static Task<IResult> GetDependencyEvidenceAsync(HttpContext http, PlatformDbContext db, ClickHouseTelemetrySource clickHouse,
            TimeProvider clock, Guid dependencyId, string? environment, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) => Run(async () =>
        {
            var scope = await ScopeAsync(http, db, clock, new Filter { DependencyId = dependencyId, Environment = environment, From = from, To = to },
                5, MaxSeriesRange, ct);
            var dependency = await db.Dependencies.AsNoTracking().SingleAsync(d => d.Id == dependencyId, ct);
            var rows = await clickHouse.QueryAsync($"""
                SELECT count() AS n, if(n > 0, countIf(StatusCode = 'Error') / n, 0), if(n > 0, quantile(0.95)(Duration), NULL),
                       if(n > 0, max(Timestamp), NULL),
                       arrayMap(x -> x.2, arraySlice(arrayReverseSort(x -> x.1, groupArray((Duration, TraceId))), 1, {ClickHouseTelemetrySource.Limit})),
                       arrayMap(x -> x.2, arraySlice(arrayReverseSort(x -> x.1, groupArrayIf((Timestamp, TraceId), StatusCode = 'Error')), 1, {ClickHouseTelemetrySource.Limit}))
                FROM otel.otel_traces
                WHERE {scope.Where("Timestamp", spans: true)}
                """, scope.Window, r => new DependencyEvidenceDto(dependencyId, dependency.Relation.ToString(), dependency.Confidence.ToString(),
                    Convert.ToInt64(r.GetValue(0)), Convert.ToDouble(r.GetValue(1)), r.IsDBNull(2) ? null : Ms(r.GetValue(2)),
                    r.IsDBNull(3) ? null : Utc(r.GetValue(3)), ((string[])r.GetValue(4)).Distinct().ToList(), ((string[])r.GetValue(5)).Distinct().ToList()),
                ct, scope.Parameters);
            return Results.Ok(rows[0]);
        });
    }
}
