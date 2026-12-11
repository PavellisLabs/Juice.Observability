using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.EntityFrameworkCore;
using static Juice.Observability.Discovery.ClickHouseTelemetrySource;

namespace Juice.Observability.Api.Endpoints
{
    public static partial class TelemetryEndpoints
    {
        // ─── search ───

        /// <summary>
        /// The time span of a trace (parameter <c>trace</c>), from the exporter's per-trace index, or null if it isn't there. The index
        /// carries no tenant (and so has no Grafana row policy): use it only to narrow time, then read <c>otel_traces</c> under the
        /// tenant condition. Never answer from the index alone.
        /// </summary>
        private static async Task<(DateTimeOffset Start, DateTimeOffset End)?> TraceBoundsAsync(ClickHouseTelemetrySource clickHouse, string tenantKey,
            Dictionary<string, object> parameters, CancellationToken ct)
        {
            var bounds = await clickHouse.QueryAsync(
                "SELECT min(Start), max(End) FROM otel.otel_traces_trace_id_ts WHERE TraceId = {trace:String} HAVING count() > 0",
                new TelemetryWindow(tenantKey, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1),
                r => (Start: Utc(r.GetValue(0)), End: Utc(r.GetValue(1))), ct, parameters);
            return bounds.Count == 0 ? null : bounds[0];
        }

        /// <summary>
        /// Direct lookup (Console requirements §13): a trace id (or a W3C traceparent), a span id (last 24 hours), or services by
        /// name. Ids that are not found return no hit rather than an error.
        /// </summary>
        private static Task<IResult> SearchAsync(HttpContext http, PlatformDbContext db, ClickHouseTelemetrySource clickHouse,
            TimeProvider clock, string? q, CancellationToken ct) => Run(async () =>
        {
            q = q?.Trim();
            if (string.IsNullOrEmpty(q) || q.Length > MaxText) return Bad("Invalid q", $"q is 1 to {MaxText} characters.");
            var hits = new List<SearchHitDto>();
            var tenantKey = (string)http.Items[TenantKeyItem]!;
            var lower = q.ToLowerInvariant();
            if (PlainTraceId(lower) is { } traceId)
            {
                // The trace-id index only narrows time (it carries no tenant): the trace is a hit only if this tenant has a span of it,
                // so another tenant's trace and an unknown one look the same, as on the trace page.
                var parameters = new Dictionary<string, object> { ["trace"] = traceId };
                if (await TraceBoundsAsync(clickHouse, tenantKey, parameters, ct) is { } bounds)
                {
                    var mine = await clickHouse.QueryAsync($"""
                        SELECT count() FROM otel.otel_traces
                        WHERE {Tenant} AND Timestamp >= {From} AND Timestamp < {To} AND TraceId = {"{trace:String}"}
                        """, new TelemetryWindow(tenantKey, bounds.Start.AddMinutes(-1), bounds.End.AddMinutes(1), 1), r => Convert.ToInt64(r.GetValue(0)),
                        ct, parameters);
                    if (mine[0] > 0) hits.Add(new SearchHitDto("trace", traceId, $"Trace {traceId}", traceId));
                }
            }
            else if (SpanIdPattern.IsMatch(lower))
            {
                var now = clock.GetUtcNow();
                var spans = await clickHouse.QueryAsync($"""
                    SELECT TraceId, ServiceName, SpanName FROM otel.otel_traces
                    WHERE {Tenant} AND Timestamp >= {From} AND Timestamp < {To} AND SpanId = {"{span:String}"}
                    LIMIT {ClickHouseTelemetrySource.Limit}
                    """, new TelemetryWindow(tenantKey, now - MaxSearchRange, now, 1), r => (r.GetString(0), r.GetString(1), r.GetString(2)), ct,
                    new Dictionary<string, object> { ["span"] = lower });
                hits.AddRange(spans.Select(s => new SearchHitDto("span", lower, $"{s.Item2}: {s.Item3}", s.Item1)));
            }
            var tenantId = await db.Tenants.AsNoTracking().Where(t => t.Key == tenantKey).Select(t => t.Id).SingleAsync(ct);
            var pattern = $"%{q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
            var services = await db.Services.AsNoTracking()
                .Where(s => s.TenantId == tenantId && (Microsoft.EntityFrameworkCore.EF.Functions.ILike(s.Name, pattern, "\\") || Microsoft.EntityFrameworkCore.EF.Functions.ILike(s.Namespace, pattern, "\\")))
                .OrderBy(s => s.Name).Take(20).ToListAsync(ct);
            hits.AddRange(services.Select(s => new SearchHitDto("service", s.Id.ToString(), Health.HealthRunner.Name(s), null)));
            return Results.Ok(new TelemetryPage<SearchHitDto>(hits, false));
        });
    }
}
