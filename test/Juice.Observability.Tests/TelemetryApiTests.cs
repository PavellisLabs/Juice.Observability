using System.Net;
using System.Text.Json;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Juice.Observability.Tests.ApiTests;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// Telemetry exploration for the Console (Console requirements §5–§13, §21): the investigation journey through the
    /// Juice API alone, on real telemetry sent through the Collector; tenant isolation; and input bounds.
    /// </summary>
    public class TelemetryApiTests
    {
        private readonly string _run = Guid.NewGuid().ToString("N")[..8];

        [Fact]
        public async Task Service_operation_trace_span_dependency_logs_and_metrics_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (shop, payments, legacy) = ($"tel-{_run}-shop", $"tel-{_run}-payments", $"tel-{_run}-legacy");
            var at = DateTimeOffset.UtcNow.AddMinutes(-2);
            // shop POST /checkout → client call → payments POST /charge (fails) → database client span.
            var (trace, root, call, charge) = (Otlp.TraceId(), Otlp.SpanId(), Otlp.SpanId(), Otlp.SpanId());
            (string, string)[] shopResource = [("service.name", shop), ("service.instance.id", "shop-1"), ("deployment.environment.name", "production")];
            (string, string)[] payResource = [("service.name", payments), ("service.instance.id", "pay-2"), ("deployment.environment.name", "production")];
            await LocalStack.SendAsync("traces", Otlp.Traces(shopResource,
                Otlp.Failed(Otlp.Span(trace, root, null, "POST /checkout", Otlp.Server, at, ("url.path", "/checkout/cart"), ("http.response.status_code", "502"))),
                Otlp.Failed(Otlp.Span(trace, call, root, "POST payments/charge", Otlp.Client, at, ("http.request.method", "POST")))));
            await LocalStack.SendAsync("traces", Otlp.Traces(payResource,
                [Otlp.Failed(Otlp.Lasting(Otlp.Span(trace, charge, call, "POST /charge", Otlp.Server, at), TimeSpan.FromMilliseconds(90))),
                 Otlp.Span(trace, Otlp.SpanId(), charge, "INSERT charges", Otlp.Client, at,
                     ("db.system.name", "postgresql"), ("server.address", "payments-db"), ("db.namespace", "payments")),
                 .. Otlp.Requests(5, 0, at)]));
            await LocalStack.SendAsync("logs", Otlp.Logs(payResource,
                (at, 17, "card declined by issuer", trace, charge), (at, 9, "charge started", null, null)));
            await LocalStack.SendAsync("metrics", Otlp.Sum(payResource, $"tel_{_run}_charges", at.AddMinutes(-1), [],
                (at.AddSeconds(-60), 10), (at.AddSeconds(-30), 40), (at, 70)));
            await LocalStack.SendAsync("metrics", Otlp.Histogram(payResource, $"tel_{_run}_latency", at.AddMinutes(-1),
                (at.AddSeconds(-60), 10, 100), (at.AddSeconds(-30), 40, 400), (at, 70, 700)));
            // An instrumentation from before semantic conventions 1.23: the status code under its old key (#263).
            var legacyTrace = Otlp.TraceId();
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", legacy), ("deployment.environment.name", "production")],
                Otlp.Span(legacyTrace, Otlp.SpanId(), null, "GET /old", Otlp.Server, at, ("http.status_code", "404"))));
            await LocalStack.WaitForSpansAsync(legacy, 1);
            await LocalStack.WaitForSpansAsync(payments, 7);
            await LocalStack.WaitForSpansAsync(shop, 2);
            for (var i = 0; i < 50 && int.Parse(await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_logs WHERE ServiceName = '{payments}'")) < 2; i++)
            {
                await Task.Delay(200, Ct);
            }
            await DiscoverAsync(database);

            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            async Task<JsonElement> Api(string path) => await JsonAsync(await Get(client, $"/api/v1/tenants/{tenant}{path}", token));
            Guid paymentsId, shopId, legacyId, callsId, databaseId;
            await using (var db = database.Context())
            {
                paymentsId = (await db.Services.SingleAsync(s => s.Name == payments)).Id;
                shopId = (await db.Services.SingleAsync(s => s.Name == shop)).Id;
                legacyId = (await db.Services.SingleAsync(s => s.Name == legacy)).Id;
                callsId = (await db.Dependencies.SingleAsync(d => d.SourceServiceId == shopId && d.Relation == DependencyRelation.Calls)).Id;
                databaseId = (await db.Dependencies.SingleAsync(d => d.SourceServiceId == paymentsId && d.Relation == DependencyRelation.UsesDatabase)).Id;
            }
            var window = $"from={Uri.EscapeDataString(at.AddMinutes(-5).ToString("O"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("O"))}";

            Assert.Contains((await Api("/environments")).GetProperty("items").EnumerateArray(),
                e => e.GetProperty("key").GetString() == "production" && e.GetProperty("type").GetString() == "Production");

            // 1–3. The service's operations, busiest first: GET /orders healthy, POST /charge failing.
            var operations = (await Api($"/telemetry/operations?serviceId={paymentsId}&{window}")).GetProperty("items").EnumerateArray().ToList();
            Assert.Equal([("GET /orders", 5L, 0.0), ("POST /charge", 1L, 1.0)], operations.Select(o =>
                (o.GetProperty("name").GetString(), o.GetProperty("count").GetInt64(), o.GetProperty("errorRate").GetDouble())));
            Assert.Equal(90, operations[1].GetProperty("p95Ms").GetDouble());

            // 4. A representative error trace for that operation.
            var traces = (await Api($"/telemetry/traces?serviceId={paymentsId}&operation={Uri.EscapeDataString("POST /charge")}&status=error&{window}")).GetProperty("items");
            var summary = Assert.Single(traces.EnumerateArray());
            Assert.Equal(trace, summary.GetProperty("traceId").GetString());
            Assert.Equal(shop, summary.GetProperty("rootService").GetString());
            Assert.Equal("POST /checkout", summary.GetProperty("rootOperation").GetString());
            Assert.Equal("shop-1", summary.GetProperty("rootInstance").GetString());
            Assert.Equal("/checkout/cart", summary.GetProperty("rootPath").GetString());
            Assert.Equal(4, summary.GetProperty("spanCount").GetInt64());
            // #263: the root's HTTP status, from the same root lookup, and the status-class filter on the root.
            Assert.Equal(502, summary.GetProperty("rootStatusCode").GetInt32());
            Assert.Equal([trace], (await Api($"/telemetry/traces?serviceId={shopId}&httpStatus=5xx&{window}")).GetProperty("items").EnumerateArray().Select(t => t.GetProperty("traceId").GetString()));
            Assert.Empty((await Api($"/telemetry/traces?serviceId={shopId}&httpStatus=2xx&{window}")).GetProperty("items").EnumerateArray());
            Assert.Equal(HttpStatusCode.BadRequest, (await Get(client, $"/api/v1/tenants/{tenant}/telemetry/traces?httpStatus=404&{window}", token)).StatusCode);
            // The class is the trace's root's, whichever span the operation names: here a child span in another service. Every query that
            // names an operation is scoped to this run's service: an earlier run's trace in the same window has the same names (#322).
            Assert.Equal([trace], (await Api($"/telemetry/traces?serviceId={paymentsId}&operation={Uri.EscapeDataString("POST /charge")}&httpStatus=5xx&{window}")).GetProperty("items").EnumerateArray().Select(t => t.GetProperty("traceId").GetString()));
            // The old key: shown and filtered alike.
            var old = Assert.Single((await Api($"/telemetry/traces?serviceId={legacyId}&operation={Uri.EscapeDataString("GET /old")}&httpStatus=4xx&{window}")).GetProperty("items").EnumerateArray());
            Assert.Equal((legacyTrace, 404), (old.GetProperty("traceId").GetString(), old.GetProperty("rootStatusCode").GetInt32()));
            // A root without an HTTP status shows none.
            var plain = (await Api($"/telemetry/traces?serviceId={paymentsId}&operation={Uri.EscapeDataString("GET /orders")}&{window}")).GetProperty("items").EnumerateArray().ToList();
            Assert.NotEmpty(plain);
            Assert.All(plain, t => Assert.Equal(JsonValueKind.Null, t.GetProperty("rootStatusCode").ValueKind));

            // 5–6. The waterfall: hierarchy, the failing downstream span with its instance.
            var spans = (await Api($"/telemetry/traces/{trace}")).GetProperty("spans").EnumerateArray().ToList();
            Assert.Equal(4, spans.Count);
            // A W3C traceparent, as Juice.Audit stored before 10.4, opens the same trace.
            var traceParent = $"00-{trace}-{charge}-01";
            Assert.Equal(trace, (await Api($"/telemetry/traces/{traceParent}")).GetProperty("traceId").GetString());
            var failing = spans.Single(s => s.GetProperty("spanId").GetString() == charge);
            Assert.Equal((call, payments, "pay-2", "Error", "production"), (failing.GetProperty("parentSpanId").GetString(),
                failing.GetProperty("service").GetString(), failing.GetProperty("instance").GetString(), failing.GetProperty("status").GetString(),
                failing.GetProperty("environment").GetString()));
            Assert.Equal(90, failing.GetProperty("durationMs").GetDouble());
            Assert.Equal(paymentsId, failing.GetProperty("serviceId").GetGuid());
            // The span names its instance, so the trace page can read that instance's metrics.
            var instanceId = failing.GetProperty("instanceId").GetGuid();
            Assert.NotEqual(Guid.Empty, instanceId);
            // From the span to the dependency: the call reaches payments, the INSERT the database discovery recorded.
            var callTarget = spans.Single(s => s.GetProperty("spanId").GetString() == call).GetProperty("target");
            Assert.Equal(("service", paymentsId), (callTarget.GetProperty("kind").GetString(), callTarget.GetProperty("id").GetGuid()));
            var dbTarget = spans.Single(s => s.GetProperty("name").GetString() == "INSERT charges").GetProperty("target");
            Assert.Equal(("resource", "payments-db/payments"), (dbTarget.GetProperty("kind").GetString(), dbTarget.GetProperty("name").GetString()));
            Assert.Equal(JsonValueKind.Null, failing.GetProperty("target").ValueKind);

            // 7. The dependency: evidence from the caller's spans, and its traces.
            var calls = await Api($"/telemetry/dependencies/{callsId}?{window}");
            Assert.Equal(("Calls", "Observed", 1L, 1.0), (calls.GetProperty("relation").GetString(), calls.GetProperty("confidence").GetString(),
                calls.GetProperty("count").GetInt64(), calls.GetProperty("errorRate").GetDouble()));
            Assert.Equal([trace], calls.GetProperty("errorTraces").EnumerateArray().Select(t => t.GetString()));
            var uses = await Api($"/telemetry/dependencies/{databaseId}?{window}");
            Assert.Equal(("Inferred", 1L), (uses.GetProperty("confidence").GetString(), uses.GetProperty("count").GetInt64()));
            // Every edge's figures at once, for the graph: the same as each edge's evidence, and 0 calls outside the window.
            var stats = (await Api($"/telemetry/dependencies?{window}")).GetProperty("items").EnumerateArray()
                .ToDictionary(s => s.GetProperty("dependencyId").GetGuid());
            Assert.Equal((1L, 1.0), (stats[callsId].GetProperty("count").GetInt64(), stats[callsId].GetProperty("errorRate").GetDouble()));
            Assert.Equal((1L, 0.0), (stats[databaseId].GetProperty("count").GetInt64(), stats[databaseId].GetProperty("errorRate").GetDouble()));
            // p95 as the edge's evidence gives it; none for an edge with no calls in the window.
            Assert.Equal(uses.GetProperty("p95Ms").GetDouble(), stats[databaseId].GetProperty("p95Ms").GetDouble(), 3);
            var before = $"from={Uri.EscapeDataString(at.AddHours(-2).ToString("O"))}&to={Uri.EscapeDataString(at.AddHours(-1).ToString("O"))}";
            var quiet = (await Api($"/telemetry/dependencies?{before}")).GetProperty("items").EnumerateArray().ToDictionary(s => s.GetProperty("dependencyId").GetGuid());
            Assert.Equal((0L, 0L), (quiet[callsId].GetProperty("count").GetInt64(), quiet[databaseId].GetProperty("count").GetInt64()));
            Assert.Equal(JsonValueKind.Null, quiet[callsId].GetProperty("p95Ms").ValueKind);
            Assert.Equal(trace, Assert.Single((await Api($"/telemetry/traces?dependencyId={callsId}&{window}")).GetProperty("items").EnumerateArray())
                .GetProperty("traceId").GetString());
            Assert.Single((await Api($"/telemetry/traces?attribute=db.system.name%3Dpostgresql&serviceId={paymentsId}&{window}")).GetProperty("items").EnumerateArray());

            // 8. Logs of the span, of the trace, and of the service by severity.
            var spanLogs = (await Api($"/telemetry/logs?spanId={charge}&{window}")).GetProperty("items");
            Assert.Equal("card declined by issuer", Assert.Single(spanLogs.EnumerateArray()).GetProperty("body").GetString());
            Assert.Single((await Api($"/telemetry/logs?traceId={trace}&{window}")).GetProperty("items").EnumerateArray());
            Assert.Equal(2, (await Api($"/telemetry/logs?serviceId={paymentsId}&{window}")).GetProperty("items").GetArrayLength());
            Assert.Single((await Api($"/telemetry/logs?serviceId={paymentsId}&minSeverity=17&q=DECLINED&{window}")).GetProperty("items").EnumerateArray());

            // 9. Metrics of the service: the counter as a rate (30 per 30 s), and the service's request stats.
            var metric = $"tel_{_run}_charges";
            Assert.Contains((await Api($"/telemetry/metrics?serviceId={paymentsId}&{window}")).GetProperty("items").EnumerateArray(),
                m => m.GetProperty("name").GetString() == metric && m.GetProperty("type").GetString() == "sum");
            var series = await Api($"/telemetry/metrics/series?name={metric}&serviceId={paymentsId}&stepSeconds=30&{window}");
            Assert.Equal("rate", series.GetProperty("aggregation").GetString());
            // A level that its host reports as a counter, as .NET does its thread pool queue length; and by the span's instance.
            var level = await Api($"/telemetry/metrics/series?name={metric}&instanceId={instanceId}&level=true&stepSeconds=30&{window}");
            Assert.Equal("avg", level.GetProperty("aggregation").GetString());
            Assert.NotEmpty(level.GetProperty("points").EnumerateArray());
            var points = series.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("value")).ToList();
            Assert.Contains(points, v => v.ValueKind == JsonValueKind.Number && Math.Abs(v.GetDouble() - 1.0) < 1e-9);
            // The first bucket has nothing to compare with: no data, never a rate of zero.
            Assert.Equal(JsonValueKind.Null, points[0].ValueKind);
            Assert.DoesNotContain(points, v => v.ValueKind == JsonValueKind.Number && v.GetDouble() == 0);
            // A histogram is the average observed value; its UInt64 counts must not reach sum() as a Variant (ClickHouse code 43).
            var latency = await Api($"/telemetry/metrics/series?name=tel_{_run}_latency&serviceId={paymentsId}&stepSeconds=30&{window}");
            Assert.Contains(latency.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("value")),
                v => v.ValueKind == JsonValueKind.Number && Math.Abs(v.GetDouble() - 10.0) < 1e-9);
            Assert.NotEmpty((await Api($"/telemetry/service-stats?serviceId={paymentsId}&{window}")).GetProperty("points").EnumerateArray());

            // 10. Back to the trace directly: global search by trace id, span id and service name.
            Assert.Equal("trace", Assert.Single((await Api($"/search?q={trace.ToUpperInvariant()}")).GetProperty("items").EnumerateArray()).GetProperty("kind").GetString());
            Assert.Equal(trace, Assert.Single((await Api($"/search?q=00-{trace}-{charge}-01")).GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
            Assert.Equal(trace, Assert.Single((await Api($"/search?q={charge}")).GetProperty("items").EnumerateArray()).GetProperty("traceId").GetString());
            Assert.Equal(paymentsId.ToString(), Assert.Single((await Api($"/search?q={Uri.EscapeDataString($"{_run}-pay")}")).GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        }

        [Fact]
        public async Task Another_tenants_telemetry_is_never_returned_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (trace, span, foreign) = (Otlp.TraceId(), Otlp.SpanId(), $"tel-{_run}-foreign");
            // Rows stored for another tenant, as a shared ClickHouse would hold them.
            await LocalStack.ClickHouseAsync($"""
                INSERT INTO otel.otel_traces (Timestamp, TraceId, SpanId, ServiceName, SpanName, SpanKind, StatusCode, ResourceAttributes)
                VALUES (now64(9) - INTERVAL 1 MINUTE, '{trace}', '{span}', '{foreign}', 'secret op', 'Server', 'Error',
                        map('juice.platform_tenant_id', 'other-tenant'))
                """);
            await LocalStack.ClickHouseAsync($"""
                INSERT INTO otel.otel_logs (Timestamp, TraceId, SpanId, ServiceName, Body, SeverityNumber, ResourceAttributes)
                VALUES (now64(9) - INTERVAL 1 MINUTE, '{trace}', '{span}', '{foreign}', 'secret body', 17, map('juice.platform_tenant_id', 'other-tenant'))
                """);
            await LocalStack.WaitForSpansAsync(foreign, 1);

            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            Task<HttpResponseMessage> Raw(string path) => Get(client, $"/api/v1/tenants/{tenant}{path}", token);

            Assert.Equal(HttpStatusCode.NotFound, (await Raw($"/telemetry/traces/{trace}")).StatusCode);
            Assert.Empty((await JsonAsync(await Raw($"/telemetry/traces?operation={Uri.EscapeDataString("secret op")}"))).GetProperty("items").EnumerateArray());
            Assert.Empty((await JsonAsync(await Raw($"/telemetry/logs?traceId={trace}"))).GetProperty("items").EnumerateArray());
            Assert.Empty((await JsonAsync(await Raw("/telemetry/logs?q=secret%20body"))).GetProperty("items").EnumerateArray());
            Assert.Empty((await JsonAsync(await Raw($"/search?q={span}"))).GetProperty("items").EnumerateArray());
            // By trace id too: the exporter's trace-id index carries no tenant, so a hit there alone would tell whether another
            // tenant's trace exists.
            Assert.Empty((await JsonAsync(await Raw($"/search?q={trace}"))).GetProperty("items").EnumerateArray());
            Assert.Empty((await JsonAsync(await Raw($"/search?q=00-{trace}-{span}-01"))).GetProperty("items").EnumerateArray());
        }

        [Fact]
        public async Task A_log_says_whether_its_trace_was_sampled_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (service, marker) = ($"tel-{_run}-sampling", $"sampling-{_run}");
            // Flags 3: sampled (and random). 2: the random bit only, so the app's sampler dropped the request (#312).
            // 0: also what a source without flags writes, so unknown. No trace: nothing to say.
            foreach (var (body, trace, flags) in new[] { ("sampled", Otlp.TraceId(), 3), ("dropped", Otlp.TraceId(), 2), ("unknown", Otlp.TraceId(), 0), ("none", "", 0) })
            {
                await LocalStack.ClickHouseAsync($"""
                    INSERT INTO otel.otel_logs (Timestamp, TraceId, SpanId, TraceFlags, ServiceName, Body, SeverityNumber, ResourceAttributes)
                    VALUES (now64(9) - INTERVAL 1 MINUTE, '{trace}', '', {flags}, '{service}', '{marker} {body}', 9, map('juice.platform_tenant_id', '{LocalStack.TenantKey}'))
                    """);
            }

            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            var items = (await JsonAsync(await Get(client, $"/api/v1/tenants/{tenant}/telemetry/logs?q={marker}", token))).GetProperty("items").EnumerateArray()
                .ToDictionary(l => l.GetProperty("body").GetString()!.Split(' ')[1], l => l.GetProperty("sampled") is { ValueKind: JsonValueKind.True or JsonValueKind.False } s ? s.GetBoolean() : (bool?)null);
            Assert.Equal(new Dictionary<string, bool?> { ["sampled"] = true, ["dropped"] = false, ["unknown"] = null, ["none"] = null }, items);
        }

        [Fact]
        public async Task Paging_returns_every_trace_and_log_once_even_with_equal_timestamps_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (service, operation, marker) = ($"tel-{_run}-paged", $"paged op {_run}", $"paged-{_run}");
            var traces = Enumerable.Range(0, 5).Select(_ => Otlp.TraceId()).ToList();
            // Same timestamp for every row: only the tie-breaker orders them.
            foreach (var trace in traces)
            {
                await LocalStack.ClickHouseAsync($"""
                    INSERT INTO otel.otel_traces (Timestamp, TraceId, SpanId, ServiceName, SpanName, SpanKind, StatusCode, ResourceAttributes)
                    VALUES (toDateTime64(now() - 60, 9), '{trace}', '{Otlp.SpanId()}', '{service}', '{operation}', 'Server', 'Ok',
                            map('juice.platform_tenant_id', '{LocalStack.TenantKey}'))
                    """);
                await LocalStack.ClickHouseAsync($"""
                    INSERT INTO otel.otel_logs (Timestamp, TraceId, SpanId, ServiceName, Body, SeverityNumber, ResourceAttributes)
                    VALUES (toDateTime64(now() - 60, 9), '{trace}', '', '{service}', '{marker} {trace}', 9,
                            map('juice.platform_tenant_id', '{LocalStack.TenantKey}'))
                    """);
            }
            await LocalStack.WaitForSpansAsync(service, 5);

            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            var window = $"from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-10).ToString("O"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("O"))}";
            async Task<List<string>> AllAsync(string path, Func<JsonElement, string> id)
            {
                var (seen, cursor, pages) = (new List<string>(), (string?)null, 0);
                do
                {
                    var page = await JsonAsync(await Get(client,
                        $"/api/v1/tenants/{tenant}{path}&{window}&limit=2{(cursor is null ? "" : $"&cursor={cursor}")}", token));
                    seen.AddRange(page.GetProperty("items").EnumerateArray().Select(id));
                    cursor = page.GetProperty("nextCursor").GetString();
                    Assert.Equal(cursor is not null, page.GetProperty("truncated").GetBoolean());
                }
                while (cursor is not null && ++pages < 10);
                return seen;
            }

            var pagedTraces = await AllAsync($"/telemetry/traces?operation={Uri.EscapeDataString(operation)}", t => t.GetProperty("traceId").GetString()!);
            Assert.Equal(traces.Order(), pagedTraces.Order());
            var pagedLogs = await AllAsync($"/telemetry/logs?q={marker}", l => l.GetProperty("traceId").GetString()!);
            Assert.Equal(traces.Order(), pagedLogs.Order());

            using var bad = await Get(client, $"/api/v1/tenants/{tenant}/telemetry/traces?cursor=not-a-cursor", token);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }

        [Fact]
        public async Task A_search_finds_matches_older_than_its_newest_slice_newest_first_and_once_Async()
        {
            // Searches read the newest 5 minutes first and widen (Phase 11 R12): matches 1 minute, 30 minutes and 3 hours old
            // sit in three slices, and pages of 2 cross them.
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (service, operation, marker) = ($"tel-{_run}-sliced", $"sliced op {_run}", $"sliced-{_run}");
            var ages = new[] { 60, 70, 80, 1800, 1810, 10800, 10810 };
            var traces = ages.Select(age => (Trace: Otlp.TraceId(), Age: age)).ToList();
            foreach (var (trace, age) in traces)
            {
                await LocalStack.ClickHouseAsync($"""
                    INSERT INTO otel.otel_traces (Timestamp, TraceId, SpanId, ServiceName, SpanName, SpanKind, StatusCode, ResourceAttributes)
                    VALUES (toDateTime64(now() - {age}, 9), '{trace}', '{Otlp.SpanId()}', '{service}', '{operation}', 'Server', 'Ok',
                            map('juice.platform_tenant_id', '{LocalStack.TenantKey}'))
                    """);
                await LocalStack.ClickHouseAsync($"""
                    INSERT INTO otel.otel_logs (Timestamp, TraceId, SpanId, ServiceName, Body, SeverityNumber, ResourceAttributes)
                    VALUES (toDateTime64(now() - {age}, 9), '{trace}', '', '{service}', '{marker} {trace}', 9,
                            map('juice.platform_tenant_id', '{LocalStack.TenantKey}'))
                    """);
            }
            await LocalStack.WaitForSpansAsync(service, ages.Length);

            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            var window = $"from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-4).ToString("O"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("O"))}";
            async Task<List<string>> AllAsync(string path, Func<JsonElement, string> id)
            {
                var (seen, cursor, pages) = (new List<string>(), (string?)null, 0);
                do
                {
                    var page = await JsonAsync(await Get(client,
                        $"/api/v1/tenants/{tenant}{path}&{window}&limit=2{(cursor is null ? "" : $"&cursor={cursor}")}", token));
                    seen.AddRange(page.GetProperty("items").EnumerateArray().Select(id));
                    cursor = page.GetProperty("nextCursor").GetString();
                }
                while (cursor is not null && ++pages < 10);
                return seen;
            }

            var newestFirst = traces.OrderBy(t => t.Age).Select(t => t.Trace).ToList();
            Assert.Equal(newestFirst, await AllAsync($"/telemetry/traces?operation={Uri.EscapeDataString(operation)}", t => t.GetProperty("traceId").GetString()!));
            Assert.Equal(newestFirst, await AllAsync($"/telemetry/logs?q={marker}", l => l.GetProperty("traceId").GetString()!));
        }

        [Theory]
        [InlineData("/telemetry/traces/not-a-trace", HttpStatusCode.BadRequest)]
        [InlineData("/telemetry/traces?spanId=xyz", HttpStatusCode.BadRequest)]
        [InlineData("/telemetry/traces?attribute=bad%20key%3Dx", HttpStatusCode.BadRequest)]
        [InlineData("/telemetry/traces?attribute=a%3D1&attribute=b%3D1&attribute=c%3D1&attribute=d%3D1&attribute=e%3D1&attribute=f%3D1", HttpStatusCode.BadRequest)]
        [InlineData("/telemetry/traces?from=2026-01-01T00:00:00Z&to=2026-01-03T00:00:00Z", HttpStatusCode.BadRequest)]
        [InlineData("/telemetry/traces?limit=201", HttpStatusCode.BadRequest)]
        [InlineData("/telemetry/traces?status=maybe", HttpStatusCode.BadRequest)]
        [InlineData("/telemetry/traces?serviceId=01a19643-0000-7000-8000-000000000000", HttpStatusCode.NotFound)]
        [InlineData("/telemetry/logs?minSeverity=99", HttpStatusCode.BadRequest)]
        [InlineData("/telemetry/metrics/series?name=drop%20table", HttpStatusCode.BadRequest)]
        [InlineData("/telemetry/metrics/series?name=x&stepSeconds=1", HttpStatusCode.BadRequest)]
        [InlineData("/telemetry/operations", HttpStatusCode.BadRequest)]
        [InlineData("/search?q=", HttpStatusCode.BadRequest)]
        public async Task Requests_outside_the_bounds_are_refused_Async(string path, HttpStatusCode expected)
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            using var response = await Get(client, $"/api/v1/tenants/{tenant}{path}", token);
            Assert.Equal(expected, response.StatusCode);
        }

        [Fact]
        public async Task Rates_are_spans_over_the_period_and_keep_requests_and_messages_apart_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"tel-{_run}-rates";
            var now = DateTimeOffset.UtcNow;
            var at = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute, TimeSpan.Zero).AddMinutes(-2).AddSeconds(30);
            var (from, to) = (at.AddSeconds(-30).AddMinutes(-8), at.AddSeconds(-30).AddMinutes(2));   // 600 s
            var messages = Enumerable.Range(0, 6).Select(_ => Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), Otlp.SpanId(), "process orders", Otlp.Consumer, at));
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", service)], [.. Otlp.Requests(30, 0, at), .. messages]));
            await LocalStack.WaitForSpansAsync(service, 36);
            await DiscoverAsync(database);

            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            Guid id;
            await using (var db = database.Context())
            {
                id = (await db.Services.SingleAsync(s => s.Name == service)).Id;
            }
            var query = $"serviceId={id}&from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";
            async Task<JsonElement> Api(string path) => await JsonAsync(await Get(client, $"/api/v1/tenants/{tenant}{path}", token));

            // The whole window: 30 requests and 6 messages over 600 s.
            var operations = (await Api($"/telemetry/operations?{query}")).GetProperty("items").EnumerateArray()
                .ToDictionary(o => o.GetProperty("kind").GetString()!, o => o.GetProperty("requestsPerSecond").GetDouble());
            Assert.Equal(0.05, operations["Server"], 6);
            Assert.Equal(0.01, operations["Consumer"], 6);

            // One bucket of 60 s holds the same spans, and neither kind is counted in the other's rate.
            var point = Assert.Single((await Api($"/telemetry/service-stats?{query}&stepSeconds=60")).GetProperty("points").EnumerateArray());
            Assert.Equal(0.5, point.GetProperty("requestsPerSecond").GetDouble(), 6);
            Assert.Equal(0.1, point.GetProperty("messagesPerSecond").GetDouble(), 6);
        }

        [Fact]
        public async Task A_background_poll_is_not_a_request_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"tel-{_run}-polls";
            var resource = new[] { ("service.name", service), ("service.instance.id", $"{service}-1") };
            var at = DateTimeOffset.UtcNow.AddMinutes(-2);
            await LocalStack.SendAsync("traces", Otlp.Traces(resource,
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "GET /orders", Otlp.Server, at),
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "SELECT outbox", Otlp.Client, at),
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "SELECT outbox", Otlp.Client, at),
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "nightly job", Otlp.Internal, at)));
            await LocalStack.WaitForSpansAsync(service, 4);
            await DiscoverAsync(database);

            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            Guid id;
            await using (var db = database.Context()) id = (await db.Services.SingleAsync(s => s.Name == service)).Id;
            var query = $"serviceId={id}&from={Uri.EscapeDataString(at.AddMinutes(-5).ToString("O"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("O"))}";

            var operations = (await JsonAsync(await Get(client, $"/api/v1/tenants/{tenant}/telemetry/operations?{query}", token))).GetProperty("items")
                .EnumerateArray().Select(o => o.GetProperty("name").GetString()).Order().ToList();
            Assert.Equal(["GET /orders", "nightly job", "SELECT outbox"], operations);
            // Polls and jobs are background (W-86): only the request is a request.
            var points = (await JsonAsync(await Get(client, $"/api/v1/tenants/{tenant}/telemetry/service-stats?{query}&stepSeconds=60", token))).GetProperty("points").EnumerateArray();
            Assert.Equal(1d / 60, points.Sum(p => p.GetProperty("requestsPerSecond").GetDouble()), 6);
        }

        [Fact]
        public void Attributes_keep_64_keys_and_cut_values_at_1024_but_the_stacktrace_at_MaxBody()
        {
            var attributes = Enumerable.Range(0, 70).ToDictionary(i => $"k{i:00}", _ => "v");
            attributes["exception.stacktrace"] = new string('s', 5000);
            attributes["k00"] = new string('x', 2000);
            var bounded = TelemetryEndpoints.Bounded(attributes);
            Assert.Equal(64, bounded.Count);
            Assert.Equal(TelemetryEndpoints.MaxBody, bounded["exception.stacktrace"].Length);
            Assert.Equal(1024, bounded["k00"].Length);
        }

        private static Task DiscoverAsync(ScratchDatabase database)
        {
            var services = new ServiceCollection()
                .AddDbContext<PlatformDbContext>(o => PlatformDbContext.Configure(o, database.ConnectionString))
                .BuildServiceProvider();
            return new DiscoveryRunner(services.GetRequiredService<IServiceScopeFactory>(),
                new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile })),
                Options.Create(new DiscoveryOptions { Lag = TimeSpan.Zero, InitialLookback = TimeSpan.FromMinutes(30) }),
                Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }), TimeProvider.System,
                NullLogger<DiscoveryRunner>.Instance).RunOnceAsync(Ct);
        }
    }
}
