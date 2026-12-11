using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.EntityFrameworkCore;
using static Juice.Observability.Discovery.ClickHouseTelemetrySource;

namespace Juice.Observability.Api.Endpoints
{
    public static partial class TelemetryEndpoints
    {
        // ─── logs ───

        /// <summary>
        /// Log records newest first. <c>minSeverity</c> is an OpenTelemetry severity number (9 info, 13 warn, 17 error); <c>q</c>
        /// is a case-insensitive substring of the body. <c>traceId</c> and <c>spanId</c> give a trace's or a span's logs. To
        /// page back, pass <c>nextCursor</c> as <c>cursor</c> with the same window.
        /// </summary>
        private static Task<IResult> SearchLogsAsync(HttpContext http, PlatformDbContext db, ClickHouseTelemetrySource clickHouse,
            TimeProvider clock, Guid? serviceId, string? environment, Guid? instanceId, Guid? resourceId, string? traceId, string? spanId,
            DateTimeOffset? from, DateTimeOffset? to, int? minSeverity, string? q, int? limit, string? cursor, CancellationToken ct) => Run(async () =>
        {
            if (Limit(limit, out var take) is { } invalid) return invalid;
            if (!Position.TryParse(cursor, out var after) || after is { Key: var key } && !ulong.TryParse(key, out _)) return BadCursor();
            if (minSeverity is < 0 or > 24) return Bad("Invalid minSeverity", "minSeverity is a severity number from 0 to 24.");
            if (q is { Length: > MaxText }) return Bad("Invalid q", $"q is at most {MaxText} characters.");
            var resource = resourceId is { } r ? await db.Resources.AsNoTracking().SingleOrDefaultAsync(x => x.Id == r, ct) : null;
            if (resource is { Type: ResourceType.Database or ResourceType.MessagingDestination })
            {
                return Bad("Invalid resourceId", "Logs are filtered by host, container or pod; a database or destination has no logs.");
            }
            var scope = await ScopeAsync(http, db, clock, new Filter
            {
                ServiceId = serviceId, Environment = environment, InstanceId = instanceId, ResourceId = resourceId, TraceId = traceId, From = from, To = to,
            }, take + 1, MaxSearchRange, ct);
            if (spanId is { Length: > 0 })
            {
                if (!SpanIdPattern.IsMatch(spanId.ToLowerInvariant())) return Bad("Invalid span id", "A span id is 16 hexadecimal characters.");
                scope.Conditions.Add($"SpanId = {scope.Add("String", spanId.ToLowerInvariant())}");
            }
            if (minSeverity is { } severity) scope.Conditions.Add($"SeverityNumber >= {scope.Add("UInt8", (byte)severity)}");
            if (q is { Length: > 0 }) scope.Conditions.Add($"positionCaseInsensitiveUTF8(Body, {scope.Add("String", q)}) > 0");
            // Records have no id: a hash of their content breaks ties between records with the same timestamp.
            const string Tie = "cityHash64(TraceId, SpanId, ServiceName, SeverityNumber, Body, toString(LogAttributes), toString(ResourceAttributes))";
            if (after is { } a)
            {
                var (nanos, tie) = (scope.Add("Int64", a.Nanos), scope.Add("UInt64", ulong.Parse(a.Key)));
                scope.Conditions.Add($"Timestamp <= fromUnixTimestamp64Nano({nanos}) AND (toUnixTimestamp64Nano(Timestamp), {Tie}) < ({nanos}, {tie})");
            }
            // The exporter's logs table is ordered by (toStartOfFiveMinutes(Timestamp), ServiceName, Timestamp), and ClickHouse
            // doesn't derive the first column's bound from Timestamp's: without it, a slice inside a large merged part reads most of
            // the part (Phase 11 R12). On a table ordered otherwise the bound is still true, and only prunes less.
            var rows = await clickHouse.QueryNewestFirstAsync($"""
                SELECT Timestamp, SeverityText, SeverityNumber, ServiceName, {Environment}, {Instance},
                       substringUTF8(Body, 1, {MaxBody}), lengthUTF8(Body) > {MaxBody}, TraceId, SpanId, LogAttributes,
                       toUnixTimestamp64Nano(Timestamp), {Tie} AS tie, TraceFlags
                FROM otel.otel_logs
                WHERE {scope.Where("Timestamp")} AND Timestamp >= {SliceFrom} AND toStartOfFiveMinutes(Timestamp) >= toStartOfFiveMinutes({SliceFrom})
                ORDER BY Timestamp DESC, tie DESC
                LIMIT {ClickHouseTelemetrySource.Limit}
                """, scope.Window, x => (Log: new LogDto(Utc(x.GetValue(0)), x.GetString(1), Convert.ToInt32(x.GetValue(2)), x.GetString(3),
                    NonEmpty(x.GetString(4)), NonEmpty(x.GetString(5)), x.GetString(6), Convert.ToBoolean(x.GetValue(7)),
                    NonEmpty(x.GetString(8)), NonEmpty(x.GetString(9)), Bounded(x.GetValue(10)), Sampled(x.GetString(8), Convert.ToInt32(x.GetValue(13)))),
                    Position: new Position(Convert.ToInt64(x.GetValue(11)), Convert.ToUInt64(x.GetValue(12)).ToString())),
                scope.Window.Limit, ct, scope.Parameters, after?.Time,
                sliced: traceId is not { Length: > 0 } && spanId is not { Length: > 0 });
            var page = rows.Take(take).ToList();
            var next = rows.Count > take ? page[^1].Position.Encode() : null;
            return Results.Ok(new TelemetryPage<LogDto>(page.Select(r => r.Log).ToList(), next is not null, next));
        });
    }
}
