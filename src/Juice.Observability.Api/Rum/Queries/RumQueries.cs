using System.Data.Common;
using ClickHouse.Driver;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Discovery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Rum.Queries
{
    /// <summary>
    /// The Browser views' reads (RUM-4), under <c>/api/v1/tenants/{id}/rum</c>. A browser application is its browser service: <c>namespace</c> and <c>service</c>
    /// as the Gateway stamps them. Aggregates read the rollup <c>rum.rum_rollup_1m</c> (§3.5); the error list and the drills to URL templates read the raw tables,
    /// over at most <see cref="RawMaxRange"/>, with a row cap (past it: "narrow the range", <see cref="RawPage{T}.Narrow"/>) and a time cap (past it: busy, 503).
    /// Environments are keyed as rules and SLOs key them: trimmed, lower case, <c>unspecified</c> when blank.
    /// </summary>
    internal static class RumQueries
    {
        public static readonly TimeSpan MaxRange = TimeSpan.FromDays(30);
        public static readonly TimeSpan RawMaxRange = TimeSpan.FromHours(24);
        public static readonly TimeSpan DefaultRange = TimeSpan.FromHours(1);
        public const int RowLimit = 500;

        /// <summary>The most seconds a raw read may take, lowered to <c>ClickHouse:Api:MaxExecutionSeconds</c> when that is less.</summary>
        public const int RawMaxSeconds = 10;
        private const int MaxText = 256;
        // TOO_MANY_ROWS: past max_rows_to_read.
        private const int TooManyRows = 158;
        // The error kinds the rollup counts as js_error; resource failures are resource_failed.
        private const string ScriptErrors = "LogAttributes['juice.rum.error.kind'] IN ('error', 'unhandledrejection')";

        private const string Rollup = "rum.rum_rollup_1m";
        private const string RollupWhere = "JuiceTenant = {tenant:String} AND Minute >= {from:DateTime64(9)} AND Minute < {to:DateTime64(9)}";
        private const string RawWhere = "JuiceTenant = {tenant:String} AND Timestamp >= {from:DateTime64(9)} AND Timestamp < {to:DateTime64(9)}";
        private static string EnvKey(string column) => $"if(trim(BOTH ' ' FROM {column}) = '', 'unspecified', lower(trim(BOTH ' ' FROM {column})))";
        private static readonly string RollupEnv = EnvKey("Environment");

        private static string P75(string metric) => $"quantileTDigestMergeIf(0.75)(Value, Metric = '{metric}')";
        private static string Sum(string column, string metric) => $"sumIf({column}, Metric = '{metric}')";

        public static void Map(RouteGroupBuilder rum)
        {
            rum.MapGet("/apps", AppsAsync);
            rum.MapGet("/pages", PagesAsync);
            rum.MapGet("/vitals", VitalsAsync);
            rum.MapGet("/api", ApiAsync);
            rum.MapGet("/api/templates", ApiTemplatesAsync);
            rum.MapGet("/pages/api", PageApiAsync);
            rum.MapGet("/errors", ErrorsAsync);
            rum.MapGet("/errors/{group}", ErrorAsync);
        }

        public sealed record App(string Namespace, string Service, string Environment, long PageViews, double? Lcp, double? Inp, double? Cls, long Errors, double? ApiP95);

        public sealed record Page(string Route, bool Overflow, long Views, double? Load, double? Lcp, double? Inp, double? Cls, long Errors);

        public sealed record VitalPoint(DateTime At, double? Lcp, double? Inp, double? Cls);

        public sealed record VitalSplit(string Vital, long Good, long NeedsImprovement, long Poor);

        public sealed record VitalBreakdown(string Dimension, string Value, long Count, double? Lcp, double? Inp, double? Cls);

        public sealed record Vitals(IReadOnlyList<VitalPoint> Series, IReadOnlyList<VitalSplit> Split, IReadOnlyList<VitalBreakdown> Breakdown);

        public sealed record ApiHost(string Host, long Count, long Errors, double? P50, double? P95);

        public sealed record ApiTemplate(string Host, string Method, string Template, long Count, long Errors, double? P50, double? P95);

        public sealed record ErrorGroup(string Group, string Type, string Message, string Kind, long Count, IReadOnlyList<string> Routes, DateTime LastSeen);

        public sealed record ErrorSample(string Group, string Type, string Message, string Kind, string Stack, string Route, string Browser, string Device, DateTime At);

        /// <summary>A raw read: its rows, or <see cref="Narrow"/> with nothing when it would read past its caps (ask again over a shorter range).</summary>
        public sealed record RawPage<T>(IReadOnlyList<T> Items, bool Narrow);

        internal sealed record Query(TelemetryWindow Window, Dictionary<string, object> Parameters, string Where, long MaxRowsToRead, int MaxSeconds);

        private static async Task<IResult> AppsAsync(HttpContext http, ClickHouseTelemetrySource clickHouse, TimeProvider clock, string? environment, DateTimeOffset? from,
            DateTimeOffset? to, CancellationToken ct)
        {
            if (!TryScope(http, clock, from, to, MaxRange, environment, null, null, out var q, out var problem)) return problem;
            var rows = await clickHouse.QueryAsync($$"""
                SELECT ServiceNamespace, ServiceName, {{RollupEnv}} AS env, {{Sum("Count", "page_view")}}, {{P75("lcp")}}, {{P75("inp")}}, {{P75("cls")}},
                       {{Sum("Count", "js_error")}}, quantileTDigestMergeIf(0.95)(Value, Metric = 'api_duration')
                FROM {{Rollup}} WHERE {{RollupWhere}}{{q.Where}}
                GROUP BY ServiceNamespace, ServiceName, env ORDER BY 4 DESC LIMIT {limit:UInt32}
                """, q.Window, r => new App(r.GetString(0), r.GetString(1), r.GetString(2), Long(r, 3), Num(r, 4), Num(r, 5), Num(r, 6), Long(r, 7), Num(r, 8)),
                ct, q.Parameters);
            return Results.Ok(new { items = rows });
        }

        private static async Task<IResult> PagesAsync(HttpContext http, ClickHouseTelemetrySource clickHouse, TimeProvider clock, string? @namespace, string? service,
            string? environment, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
        {
            if (!TryApp(http, clock, from, to, MaxRange, environment, @namespace, service, out var q, out var problem)) return problem;
            var rows = await clickHouse.QueryAsync($$"""
                SELECT RouteTemplate, max(RouteOverflow), {{Sum("Count", "page_view")}}, {{P75("page_load")}}, {{P75("lcp")}}, {{P75("inp")}}, {{P75("cls")}}, {{Sum("Count", "js_error")}}
                FROM {{Rollup}} WHERE {{RollupWhere}}{{q.Where}}
                GROUP BY RouteTemplate ORDER BY 3 DESC LIMIT {limit:UInt32}
                """, q.Window, r => new Page(r.GetString(0), Long(r, 1) > 0, Long(r, 2), Num(r, 3), Num(r, 4), Num(r, 5), Num(r, 6), Long(r, 7)), ct, q.Parameters);
            return Results.Ok(new { items = rows });
        }

        private static async Task<IResult> VitalsAsync(HttpContext http, ClickHouseTelemetrySource clickHouse, TimeProvider clock, string? @namespace, string? service,
            string? environment, string? route, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
        {
            if (!TryApp(http, clock, from, to, MaxRange, environment, @namespace, service, out var q, out var problem)) return problem;
            if (!TryText(route, "route", out var routeText, out problem)) return problem;
            var where = q.Where + (routeText is null ? "" : Add(q, "route", routeText, " AND RouteTemplate = {route:String}"));
            // About 60 points across the range, in whole minutes.
            q.Parameters["step"] = (uint)Math.Max(60, (q.Window.To - q.Window.From).TotalSeconds / 60);
            var series = await clickHouse.QueryAsync($$"""
                SELECT toStartOfInterval(Minute, toIntervalSecond({step:UInt32})) AS t, {{P75("lcp")}}, {{P75("inp")}}, {{P75("cls")}}
                FROM {{Rollup}} WHERE {{RollupWhere}}{{where}}
                GROUP BY t ORDER BY t LIMIT {limit:UInt32}
                """, q.Window, r => new VitalPoint(r.GetDateTime(0), Num(r, 1), Num(r, 2), Num(r, 3)), ct, q.Parameters);
            var split = await clickHouse.QueryAsync($$"""
                SELECT Metric, sum(Good), sum(NeedsImprovement), sum(Poor)
                FROM {{Rollup}} WHERE {{RollupWhere}}{{where}} AND Metric IN ('lcp', 'inp', 'cls')
                GROUP BY Metric ORDER BY Metric LIMIT {limit:UInt32}
                """, q.Window, r => new VitalSplit(r.GetString(0), Long(r, 1), Long(r, 2), Long(r, 3)), ct, q.Parameters);
            var breakdown = await clickHouse.QueryAsync($$"""
                SELECT d.1 AS dimension, d.2 AS value, {{Sum("Count", "page_view")}}, {{P75("lcp")}}, {{P75("inp")}}, {{P75("cls")}}
                FROM {{Rollup}} ARRAY JOIN [('browser', BrowserFamily), ('device', DeviceType), ('connection', ConnectionType)] AS d
                WHERE {{RollupWhere}}{{where}}
                GROUP BY dimension, value ORDER BY dimension, 3 DESC LIMIT 10 BY dimension LIMIT {limit:UInt32}
                """, q.Window, r => new VitalBreakdown(r.GetString(0), r.GetString(1), Long(r, 2), Num(r, 3), Num(r, 4), Num(r, 5)), ct, q.Parameters);
            return Results.Ok(new Vitals(series, split, breakdown));
        }

        private static async Task<IResult> ApiAsync(HttpContext http, ClickHouseTelemetrySource clickHouse, TimeProvider clock, string? @namespace, string? service,
            string? environment, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
        {
            if (!TryApp(http, clock, from, to, MaxRange, environment, @namespace, service, out var q, out var problem)) return problem;
            var rows = await clickHouse.QueryAsync($$"""
                SELECT Target, sum(Count), sum(Errors), quantileTDigestMerge(0.5)(Value), quantileTDigestMerge(0.95)(Value)
                FROM {{Rollup}} WHERE {{RollupWhere}}{{q.Where}} AND Metric = 'api_duration'
                GROUP BY Target ORDER BY 2 DESC LIMIT {limit:UInt32}
                """, q.Window, r => new ApiHost(r.GetString(0), Long(r, 1), Long(r, 2), Num(r, 3), Num(r, 4)), ct, q.Parameters);
            return Results.Ok(new { items = rows });
        }

        /// <summary>A host's URL templates (raw client spans).</summary>
        private static async Task<IResult> ApiTemplatesAsync(HttpContext http, ClickHouseTelemetrySource clickHouse, TimeProvider clock, string? @namespace, string? service,
            string? environment, string? host, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
        {
            if (!TryApp(http, clock, from, to, RawMaxRange, environment, @namespace, service, out var q, out var problem, raw: true)) return problem;
            if (!TryText(host, "host", out var hostText, out problem) || hostText is null) return problem ?? Bad("host is required.");
            return await RawAsync(clickHouse, ApiTemplateSql(q.Where + Add(q, "host", hostText, " AND SpanAttributes['server.address'] = {host:String}")), q, ReadTemplate, ct);
        }

        /// <summary>A page's API requests (raw client spans of the route): the drill from a slow page.</summary>
        private static async Task<IResult> PageApiAsync(HttpContext http, ClickHouseTelemetrySource clickHouse, TimeProvider clock, string? @namespace, string? service,
            string? environment, string? route, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
        {
            if (!TryApp(http, clock, from, to, RawMaxRange, environment, @namespace, service, out var q, out var problem, raw: true)) return problem;
            if (!TryText(route, "route", out var routeText, out problem) || routeText is null) return problem ?? Bad("route is required.");
            return await RawAsync(clickHouse, ApiTemplateSql(q.Where + Add(q, "route", routeText, " AND SpanAttributes['juice.rum.route'] = {route:String}")), q, ReadTemplate, ct);
        }

        private static string ApiTemplateSql(string where) => $$"""
            SELECT SpanAttributes['server.address'] AS host, SpanAttributes['http.request.method'] AS method, SpanAttributes['url.template'] AS template, count(),
                   countIf(StatusCode = 'Error' OR toUInt16OrZero(SpanAttributes['http.response.status_code']) >= 500),
                   quantile(0.5)(Duration) / 1e6, quantile(0.95)(Duration) / 1e6
            FROM rum.rum_traces WHERE {{RawWhere}}{{where}} AND SpanKind = 'Client'
            GROUP BY host, method, template ORDER BY 4 DESC LIMIT {limit:UInt32}
            """;

        private static ApiTemplate ReadTemplate(DbDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), Long(r, 3), Long(r, 4), Num(r, 5), Num(r, 6));

        private const string ErrorGroupOf = "lower(hex(cityHash64(LogAttributes['exception.type'], LogAttributes['exception.message'])))";

        private static async Task<IResult> ErrorsAsync(HttpContext http, ClickHouseTelemetrySource clickHouse, TimeProvider clock, string? @namespace, string? service,
            string? environment, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
        {
            if (!TryApp(http, clock, from, to, RawMaxRange, environment, @namespace, service, out var q, out var problem, raw: true)) return problem;
            return await RawAsync(clickHouse, $$"""
                SELECT {{ErrorGroupOf}} AS g, any(LogAttributes['exception.type']), any(LogAttributes['exception.message']), any(LogAttributes['juice.rum.error.kind']),
                       count(), groupUniqArray(5)(LogAttributes['juice.rum.route']), max(Timestamp)
                FROM rum.rum_logs WHERE {{RawWhere}}{{q.Where}} AND {{ScriptErrors}}
                GROUP BY g ORDER BY 5 DESC LIMIT {limit:UInt32}
                """, q, r => new ErrorGroup(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), Long(r, 4), (string[])r.GetValue(5), r.GetDateTime(6)), ct);
        }

        private static async Task<IResult> ErrorAsync(HttpContext http, ClickHouseTelemetrySource clickHouse, TimeProvider clock, string group, string? @namespace,
            string? service, string? environment, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
        {
            if (!TryApp(http, clock, from, to, RawMaxRange, environment, @namespace, service, out var q, out var problem, raw: true)) return problem;
            if (group is not { Length: > 0 and <= 16 } || !group.All(Uri.IsHexDigit)) return Bad("group is the id of an error group.");
            var page = await ReadRawAsync(clickHouse, $$"""
                SELECT {{ErrorGroupOf}}, LogAttributes['exception.type'], LogAttributes['exception.message'], LogAttributes['juice.rum.error.kind'],
                       LogAttributes['exception.stacktrace'], LogAttributes['juice.rum.route'], ResourceAttributes['browser.family'], ResourceAttributes['device.type'], Timestamp
                FROM rum.rum_logs WHERE {{RawWhere}}{{q.Where}} AND {{ScriptErrors}} AND {{ErrorGroupOf}} = {group:String}
                ORDER BY Timestamp DESC LIMIT 1
                """, q with { Parameters = new(q.Parameters) { ["group"] = group.ToLowerInvariant() } },
                r => new ErrorSample(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetDateTime(8)), ct);
            return page.Narrow ? Results.Ok(page) : page.Items.Count == 0
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Error group not found", detail: "No error of this group in the range.")
                : Results.Ok(new { item = page.Items[0], narrow = false });
        }

        private static async Task<IResult> RawAsync<T>(ClickHouseTelemetrySource clickHouse, string sql, Query q, Func<DbDataReader, T> map, CancellationToken ct)
            => Results.Ok(await ReadRawAsync(clickHouse, sql, q, map, ct));

        /// <summary>
        /// A raw read under its caps: past the rows, <see cref="RawPage{T}.Narrow"/> rather than a longer scan; past the time, the source's busy answer (503), as
        /// for any API query cut under load.
        /// </summary>
        internal static async Task<RawPage<T>> ReadRawAsync<T>(ClickHouseTelemetrySource clickHouse, string sql, Query q, Func<DbDataReader, T> map, CancellationToken ct)
        {
            try
            {
                return new(await clickHouse.QueryAsync($"{sql}\nSETTINGS max_execution_time = {q.MaxSeconds}, read_overflow_mode = 'throw', max_rows_to_read = {q.MaxRowsToRead}",
                    q.Window, map, ct, q.Parameters), false);
            }
            catch (ClickHouseServerException e) when (e.ErrorCode == TooManyRows)
            {
                return new([], true);
            }
        }

        private static bool TryApp(HttpContext http, TimeProvider clock, DateTimeOffset? from, DateTimeOffset? to, TimeSpan maxRange, string? environment,
            string? @namespace, string? service, out Query q, out IResult problem, bool raw = false)
        {
            if (!TryScope(http, clock, from, to, maxRange, environment, @namespace, service, out q, out problem, raw)) return false;
            if (service is null)
            {
                problem = Bad("service is required.");
                return false;
            }
            return true;
        }

        private static bool TryScope(HttpContext http, TimeProvider clock, DateTimeOffset? from, DateTimeOffset? to, TimeSpan maxRange, string? environment,
            string? @namespace, string? service, out Query q, out IResult problem, bool raw = false)
        {
            q = null!;
            var end = to ?? clock.GetUtcNow();
            var start = from ?? end - DefaultRange;
            if (start >= end || end - start > maxRange)
            {
                problem = Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid time range",
                    detail: $"from must be before to, at most {maxRange.TotalHours:0} hours apart.");
                return false;
            }
            if (!TryText(environment, "environment", out var env, out problem) || !TryText(@namespace, "namespace", out var ns, out problem)
                || !TryText(service, "service", out var svc, out problem))
            {
                return false;
            }
            q = new Query(new TelemetryWindow((string)http.Items[TelemetryEndpoints.TenantKeyItem]!, start, end, RowLimit), [], "",
                http.RequestServices.GetRequiredService<IOptions<RumOptions>>().Value.RawMaxRowsToRead,
                Math.Min(RawMaxSeconds, http.RequestServices.GetRequiredService<IOptions<ClickHouseOptions>>().Value.Api.MaxExecutionSeconds));
            // The rollup names its columns; the raw tables keep the resource attributes (and the materialized JuiceEnvironment).
            var where = (env is null ? "" : Add(q, "env", env.ToLowerInvariant(), $" AND {EnvKey(raw ? "JuiceEnvironment" : "Environment")} = {{env:String}}"))
                + (ns is null ? "" : Add(q, "ns", ns, raw ? " AND JuiceServiceNamespace = {ns:String}" : " AND ServiceNamespace = {ns:String}"))
                + (svc is null ? "" : Add(q, "svc", svc, raw ? " AND ServiceName = {svc:String}" : " AND ServiceName = {svc:String}"));
            q = q with { Where = where };
            problem = null!;
            return true;
        }

        private static string Add(Query q, string name, string value, string condition)
        {
            q.Parameters[name] = value;
            return condition;
        }

        private static bool TryText(string? value, string name, out string? text, out IResult problem)
        {
            text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            problem = null!;
            if (text is { Length: > MaxText })
            {
                problem = Bad($"{name} is at most {MaxText} characters.");
                return false;
            }
            return true;
        }

        private static IResult Bad(string detail) => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request", detail: detail);

        private static long Long(DbDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i));

        /// <summary>A quantile over no rows is NaN in ClickHouse: no value.</summary>
        private static double? Num(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i)) is var d && !double.IsNaN(d) ? d : null;
    }
}
