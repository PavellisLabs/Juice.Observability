using Juice.Observability.Api.Traces;
using Juice.Observability.Discovery;
using static Juice.Observability.Discovery.ClickHouseTelemetrySource;

namespace Juice.Observability.Api.Endpoints
{
    public static partial class TelemetryEndpoints
    {
        /// <summary>The most spans and logs the findings read of one trace; above them, a <c>telemetry</c> finding says so.</summary>
        public const int MaxFindingSpans = 5000, MaxFindingLogs = 500;

        /// <summary>How far back the baselines look, how many of those traces they read, and how long they may take before they're dropped.</summary>
        private static readonly TimeSpan BaselineLookBack = TimeSpan.FromHours(24), BaselineBudget = TimeSpan.FromMilliseconds(1500);
        private const int BaselineTraces = 5000, BaselineRows = 50_000, MinBaselineTraces = 5;

        /// <summary>
        /// The Findings of one trace (core #267, Layer 1): read like <see cref="GetTraceAsync"/> (the same tenant scope, the trace-id index to
        /// narrow time), then the rules of <see cref="TraceFindings"/>. A trace with no spans is looked up by its logs in <paramref name="from"/>
        /// to <paramref name="to"/> (the last 24 hours by default, at most 24 hours), as the index only holds spans; none of either is a 404.
        /// </summary>
        private static Task<IResult> GetTraceFindingsAsync(HttpContext http, ClickHouseTelemetrySource clickHouse, TimeProvider clock, string traceId,
            DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) => Run(async () =>
        {
            traceId = TraceIdOf(traceId);
            var tenantKey = (string)http.Items[TenantKeyItem]!;
            var parameters = new Dictionary<string, object> { ["trace"] = traceId };
            DateTimeOffset start, end;
            if (await TraceBoundsAsync(clickHouse, tenantKey, parameters, ct) is { } bounds) (start, end) = (bounds.Start.AddMinutes(-1), bounds.End.AddMinutes(1));
            else
            {
                end = to ?? clock.GetUtcNow();
                start = from ?? end - BaselineLookBack;
                if (start >= end || end - start > BaselineLookBack) return Bad("Invalid window", "from must be before to, at most 24 hours apart.");
            }

            var spans = await clickHouse.QueryAsync($"""
                SELECT SpanId, ParentSpanId, ServiceName, SpanName, toString(SpanKind), Timestamp, Duration, toString(StatusCode), StatusMessage,
                       SpanAttributes, {Instance}
                FROM otel.otel_traces
                WHERE {Tenant} AND Timestamp >= {From} AND Timestamp < {To} AND TraceId = {"{trace:String}"}
                ORDER BY Timestamp
                LIMIT {ClickHouseTelemetrySource.Limit}
                """, new TelemetryWindow(tenantKey, start, end, MaxFindingSpans + 1),
                r => new FindingSpan(r.GetString(0), NonEmpty(r.GetString(1)), r.GetString(2), r.GetString(3), r.GetString(4), Utc(r.GetValue(5)),
                    Ms(r.GetValue(6)), r.GetString(7), NonEmpty(r.GetString(8)), Bounded(r.GetValue(9)), NonEmpty(r.GetString(10))), ct, parameters);
            var logs = await clickHouse.QueryAsync($"""
                SELECT Timestamp, SpanId, ServiceName, SeverityText, SeverityNumber, substringUTF8(Body, 1, {MaxBody}), LogAttributes, TraceFlags
                FROM otel.otel_logs
                WHERE {Tenant} AND Timestamp >= {From} AND Timestamp < {To} AND TraceId = {"{trace:String}"}
                ORDER BY Timestamp
                LIMIT {ClickHouseTelemetrySource.Limit}
                """, new TelemetryWindow(tenantKey, start, end, MaxFindingLogs + 1),
                r => new FindingLog(Utc(r.GetValue(0)), NonEmpty(r.GetString(1)), r.GetString(2), r.GetString(3), Convert.ToInt32(r.GetValue(4)), r.GetString(5),
                    Bounded(r.GetValue(6)), Convert.ToUInt32(r.GetValue(7)) is var flags && flags == 0 ? null : (flags & 1) == 1), ct, parameters);
            // Another tenant's trace and an unknown one look the same.
            if (spans.Count == 0 && logs.Count == 0) throw Missing("Trace");

            var keptSpans = spans.Take(MaxFindingSpans).ToList();
            var baselines = await BaselinesAsync(clickHouse, tenantKey, keptSpans, ct);
            return Results.Ok(TraceFindings.Analyze(traceId, keptSpans, [.. logs.Take(MaxFindingLogs)], baselines,
                spans.Count > MaxFindingSpans, logs.Count > MaxFindingLogs));
        });

        /// <summary>
        /// The usual times from the 24 hours before the trace, within <see cref="BaselineBudget"/> (else none, and the findings say so): the p50
        /// per (service, span name) in at most 5,000 traces with the same root, the p50 of the trace's client calls over all routes, and when the
        /// root's instance sent its first span. Optional: past the budget, or with no query slot free, the findings go on without them.
        /// </summary>
        internal static async Task<FindingBaselines> BaselinesAsync(ClickHouseTelemetrySource clickHouse, string tenantKey, IReadOnlyList<FindingSpan> spans,
            CancellationToken ct)
        {
            if (spans.Count == 0) return FindingBaselines.None;
            var root = spans.FirstOrDefault(s => s.ParentSpanId is null) ?? spans.OrderBy(s => s.Start).ThenByDescending(s => s.DurationMs).First();
            var window = new TelemetryWindow(tenantKey, root.Start - BaselineLookBack, root.Start, BaselineRows);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(BaselineBudget);
            try
            {
                var route = await clickHouse.QueryAsync($"""
                    SELECT ServiceName, SpanName, quantile(0.5)(Duration) FROM otel.otel_traces
                    WHERE {Tenant} AND Timestamp >= {From} AND Timestamp < {To} AND ServiceName IN {"{services:Array(String)}"}
                      AND TraceId IN (SELECT TraceId FROM otel.otel_traces
                                      WHERE {Tenant} AND Timestamp >= {From} AND Timestamp < {To} AND ParentSpanId = ''
                                        AND ServiceName = {"{root_service:String}"} AND SpanName = {"{root_name:String}"}
                                      LIMIT {BaselineTraces})
                    GROUP BY ServiceName, SpanName
                    HAVING uniqExact(TraceId) >= {MinBaselineTraces}
                    LIMIT {ClickHouseTelemetrySource.Limit}
                    """, window, r => (Key: (r.GetString(0), r.GetString(1)), Ms: Ms(r.GetValue(2))), budget.Token, new Dictionary<string, object>
                    {
                        ["services"] = spans.Select(s => s.Service).Distinct().ToArray(), ["root_service"] = root.Service, ["root_name"] = root.Name,
                    });
                var clients = spans.Where(s => s.Kind == "Client").ToList();
                var allRoutes = clients.Count == 0 ? [] : await clickHouse.QueryAsync($"""
                    SELECT ServiceName, SpanName, quantile(0.5)(Duration) FROM (
                        SELECT TraceId, ServiceName, SpanName, Duration FROM otel.otel_traces
                        WHERE {Tenant} AND Timestamp >= {From} AND Timestamp < {To} AND SpanKind = 'Client'
                          AND ServiceName IN {"{services:Array(String)}"} AND SpanName IN {"{names:Array(String)}"}
                        LIMIT {ClickHouseTelemetrySource.Limit})
                    GROUP BY ServiceName, SpanName
                    HAVING uniqExact(TraceId) >= {MinBaselineTraces}
                    """, window, r => (Key: (r.GetString(0), r.GetString(1)), Ms: Ms(r.GetValue(2))), budget.Token, new Dictionary<string, object>
                    {
                        ["services"] = clients.Select(s => s.Service).Distinct().ToArray(), ["names"] = clients.Select(s => s.Name).Distinct().ToArray(),
                    });
                var firstSeen = root.Instance is not { } instance ? [] : await clickHouse.QueryAsync($"""
                    SELECT min(Timestamp) FROM otel.otel_traces
                    WHERE {Tenant} AND Timestamp >= {From} AND Timestamp <= {To} AND {Instance} = {"{instance:String}"}
                    HAVING count() > 0
                    """, window, r => (DateTimeOffset?)Utc(r.GetValue(0)), budget.Token, new Dictionary<string, object> { ["instance"] = instance });
                return new FindingBaselines(route.ToDictionary(r => r.Key, r => r.Ms), allRoutes.ToDictionary(r => r.Key, r => r.Ms),
                    firstSeen.FirstOrDefault());
            }
            // Past the budget a query may surface as other than a cancellation (cut while its answer was being read).
            catch (Exception e) when (!ct.IsCancellationRequested && (budget.IsCancellationRequested || e is TelemetryBusyException))
            {
                return FindingBaselines.None with { Skipped = true };
            }
        }
    }
}
