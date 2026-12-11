using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Scope = Juice.Observability.Api.Modules.CoreServices.QueryScope;
using static Juice.Observability.Discovery.ClickHouseTelemetrySource;

namespace Juice.Observability.Api.Endpoints
{
    public static partial class TelemetryEndpoints
    {
        // ─── metrics ───

        private static readonly (string Type, string Table)[] MetricTables =
            [("gauge", "otel_metrics_gauge"), ("sum", "otel_metrics_sum"), ("histogram", "otel_metrics_histogram")];

        /// <summary>The metrics reported in the window, by name.</summary>
        private static Task<IResult> ListMetricsAsync(HttpContext http, PlatformDbContext db, ClickHouseTelemetrySource clickHouse,
            TimeProvider clock, Guid? serviceId, string? environment, Guid? instanceId, Guid? resourceId, DateTimeOffset? from,
            DateTimeOffset? to, CancellationToken ct) => Run(async () =>
        {
            var scope = await MetricScopeAsync(http, db, clock, serviceId, environment, instanceId, resourceId, from, to, Cursor.MaxLimit + 1, ct);
            var where = scope.Where("TimeUnix");
            var rows = await clickHouse.QueryAsync($"""
                SELECT MetricName, any(type), any(MetricUnit), any(MetricDescription), max(mono) FROM (
                {string.Join("\nUNION ALL\n", MetricTables.Select(t =>
                    $"SELECT MetricName, '{t.Type}' AS type, MetricUnit, MetricDescription, {(t.Type == "sum" ? "toUInt8(if(IsMonotonic, 1, 2))" : "toUInt8(0)")} AS mono FROM otel.{t.Table} WHERE {where} LIMIT 1 BY MetricName"))}
                )
                GROUP BY MetricName ORDER BY MetricName
                LIMIT {ClickHouseTelemetrySource.Limit}
                """, scope.Window, r => new MetricInfoDto(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetString(1) == "sum" ? Convert.ToInt32(r.GetValue(4)) switch { 1 => true, 2 => false, _ => null } : null), ct, scope.Parameters);
            return Results.Ok(new TelemetryPage<MetricInfoDto>(rows.Take(Cursor.MaxLimit).ToList(), rows.Count > Cursor.MaxLimit));
        });

        private static async Task<Scope> MetricScopeAsync(HttpContext http, PlatformDbContext db, TimeProvider clock, Guid? serviceId,
            string? environment, Guid? instanceId, Guid? resourceId, DateTimeOffset? from, DateTimeOffset? to, int limit, CancellationToken ct)
        {
            var scope = await ScopeAsync(http, db, clock, new Filter
            {
                ServiceId = serviceId, Environment = environment, InstanceId = instanceId, ResourceId = resourceId, From = from, To = to,
            }, limit, MaxSeriesRange, ct);
            return scope.SpanConditions.Count > 0
                ? throw Invalid("Invalid resourceId", "Metrics are filtered by host, container or pod; a database or destination has no metrics of its own.")
                : scope;
        }

        /// <summary>
        /// One metric as a series over the window, summed across its series: a gauge as the average of each bucket; a
        /// monotonic sum as a rate per second (a counter reset counts from zero); another sum as its average; a histogram
        /// as the average observed value (delta of Sum over delta of Count). A bucket without data has no point: no data
        /// is not zero. <c>level</c> reads a sum as its average even if it says it is monotonic: .NET reports its thread pool's
        /// queue length and thread count that way.
        /// </summary>
        private static Task<IResult> GetSeriesAsync(HttpContext http, PlatformDbContext db, ClickHouseTelemetrySource clickHouse,
            TimeProvider clock, string? name, Guid? serviceId, string? environment, Guid? instanceId, Guid? resourceId,
            DateTimeOffset? from, DateTimeOffset? to, int? stepSeconds, bool? level, CancellationToken ct) => Run(async () =>
        {
            if (name is null || !MetricNamePattern.IsMatch(name)) return Bad("Invalid name", "name is a metric name.");
            var scope = await MetricScopeAsync(http, db, clock, serviceId, environment, instanceId, resourceId, from, to, MaxPoints, ct);
            var step = Step(scope.Window, stepSeconds);
            var stepParameter = scope.Add("UInt32", (uint)step);
            var where = $"{scope.Where("TimeUnix")} AND MetricName = {scope.Add("String", name)}";

            var info = await clickHouse.QueryAsync($"""
                SELECT type, unit, monotonic FROM (
                    SELECT 'gauge' AS type, any(MetricUnit) AS unit, false AS monotonic, count() AS n FROM otel.otel_metrics_gauge WHERE {where}
                    UNION ALL SELECT 'sum', any(MetricUnit), toBool(max(IsMonotonic)), count() FROM otel.otel_metrics_sum WHERE {where}
                    UNION ALL SELECT 'histogram', any(MetricUnit), false, count() FROM otel.otel_metrics_histogram WHERE {where}
                ) WHERE n > 0 ORDER BY n DESC LIMIT 1
                """, scope.Window, r => (Type: r.GetString(0), Unit: r.GetString(1), Monotonic: Convert.ToBoolean(r.GetValue(2))), ct, scope.Parameters);
            if (info.Count == 0) return Results.Ok(new SeriesDto(name, "unknown", "", "none", step, []));
            var (type, unit, monotonic) = info[0];

            var bucket = $"toStartOfInterval(TimeUnix, toIntervalSecond({stepParameter}))";
            const string Series = "cityHash64(ResourceAttributes, Attributes)";
            const string Window = "OVER (PARTITION BY series ORDER BY b ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING)";
            var limitRows = ClickHouseTelemetrySource.Limit;
            var (aggregation, sql) = type switch
            {
                "gauge" => ("avg", $"SELECT {bucket} AS b, avg(Value) FROM otel.otel_metrics_gauge WHERE {where} GROUP BY b ORDER BY b LIMIT {limitRows}"),
                "sum" when !monotonic || level == true => ("avg", $"SELECT {bucket} AS b, avg(Value) FROM otel.otel_metrics_sum WHERE {where} GROUP BY b ORDER BY b LIMIT {limitRows}"),
                // A series' first bucket has no previous value: no delta (NULL), never a rate of zero.
                "sum" => ("rate", $"""
                    SELECT b, if(count(d) = 0, NULL, sum(d) / {stepParameter}) FROM (
                        SELECT b, if(n = 1, NULL, if(v >= prev, v - prev, v)) AS d FROM (
                            SELECT series, b, v, lagInFrame(v, 1, v) {Window} AS prev, row_number() {Window.Replace(" ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING", "")} AS n FROM (
                                SELECT {Series} AS series, {bucket} AS b, max(Value) AS v FROM otel.otel_metrics_sum WHERE {where} GROUP BY series, b)))
                    GROUP BY b ORDER BY b LIMIT {limitRows}
                    """),
                _ => ("avg", $"""
                    SELECT b, if(sum(dc) > 0, sum(ds) / sum(dc), NULL) FROM (
                        SELECT b, if(c >= pc, c - pc, c) AS dc, if(c >= pc, s - ps, s) AS ds FROM (
                            SELECT series, b, c, s, lagInFrame(c, 1, c) {Window} AS pc, lagInFrame(s, 1, s) {Window} AS ps FROM (
                                -- Count is UInt64 and c - pc is Int64: if() would make them a Variant, which sum() refuses.
                                SELECT {Series} AS series, {bucket} AS b, toInt64(max(Count)) AS c, max(Sum) AS s FROM otel.otel_metrics_histogram WHERE {where} GROUP BY series, b)))
                    GROUP BY b ORDER BY b LIMIT {limitRows}
                    """),
            };
            var points = await clickHouse.QueryAsync(sql, scope.Window,
                r => new PointDto(Utc(r.GetValue(0)), r.IsDBNull(1) ? null : Convert.ToDouble(r.GetValue(1))), ct, scope.Parameters);
            return Results.Ok(new SeriesDto(name, type, unit, aggregation, step, points));
        });

        /// <summary>
        /// Throughput, error rate and p95 latency of a service's entry spans, per bucket; empty buckets have no point. A rate is
        /// spans divided by the length of the period: here a bucket, in the operations list the whole window, so a burst shows
        /// higher here. Message spans are counted per processing attempt, the other entry spans as requests: a request and the
        /// message it causes are not one rate. Without <c>operation</c>, background roots (polls, jobs) are left out.
        /// </summary>
        private static Task<IResult> GetServiceStatsAsync(HttpContext http, PlatformDbContext db, ClickHouseTelemetrySource clickHouse,
            TimeProvider clock, Guid? serviceId, string? environment, Guid? instanceId, string? operation, DateTimeOffset? from,
            DateTimeOffset? to, int? stepSeconds, CancellationToken ct) => Run(async () =>
        {
            if (serviceId is null) return Bad("Invalid serviceId", "serviceId is required.");
            var scope = await ScopeAsync(http, db, clock, new Filter
            {
                ServiceId = serviceId, Environment = environment, InstanceId = instanceId, Operation = operation, From = from, To = to,
            }, MaxPoints, MaxSeriesRange, ct);
            var step = scope.Add("UInt32", (uint)Step(scope.Window, stepSeconds));
            var group = Group(scope);
            var points = await clickHouse.QueryAsync($"""
                SELECT toStartOfInterval(Timestamp, toIntervalSecond({step})) AS b, countIf({group} != 'message') / {step}, countIf({group} = 'message') / {step},
                       countIf(StatusCode = 'Error') / count(), quantile(0.95)(Duration) / 1e6
                FROM otel.otel_traces
                WHERE {scope.Where("Timestamp", spans: true)} AND {(operation is { Length: > 0 } ? EntrySpan(scope) : $"{group} != 'background'")} AND {Folded(scope.Where("Timestamp"))}
                GROUP BY b ORDER BY b
                LIMIT {ClickHouseTelemetrySource.Limit}
                """, scope.Window, r => new ServiceStatsPointDto(Utc(r.GetValue(0)), Convert.ToDouble(r.GetValue(1)), Convert.ToDouble(r.GetValue(2)),
                    Convert.ToDouble(r.GetValue(3)), r.IsDBNull(4) ? null : Convert.ToDouble(r.GetValue(4))), ct, scope.Parameters);
            return Results.Ok(new ServiceStatsDto(Step(scope.Window, stepSeconds), points));
        });

        /// <summary>The bucket size: given, or the window over about 60 points; never more than <see cref="MaxPoints"/> points.</summary>
        private static int Step(TelemetryWindow window, int? stepSeconds)
        {
            var range = (window.To - window.From).TotalSeconds;
            var step = stepSeconds ?? Math.Max(10, (int)Math.Ceiling(range / 60 / 10) * 10);
            return step < 10 || range / step > MaxPoints
                ? throw Invalid("Invalid stepSeconds", $"stepSeconds is at least 10 and gives at most {MaxPoints} points.")
                : step;
        }
    }
}
