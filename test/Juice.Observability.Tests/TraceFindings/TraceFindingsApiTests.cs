using System.Net;
using System.Text.Json;
using static Juice.Observability.Tests.ApiTests;

namespace Juice.Observability.Tests.TraceFindings
{
    /// <summary>GET …/telemetry/traces/{traceId}/findings (core #267) on telemetry sent through the Collector: the findings, masking, tenant isolation.</summary>
    public sealed class TraceFindingsApiTests
    {
        private readonly string _run = Guid.NewGuid().ToString("N")[..8];

        private const string Jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ0ZXN0In0.c2lnbmF0dXJlLXRlc3Q";

        [Fact]
        public async Task A_failure_behind_a_200_is_found_and_the_token_stays_masked_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"tf-{_run}-shop";
            var at = DateTimeOffset.UtcNow.AddMinutes(-2);
            var (trace, root, call) = (Otlp.TraceId(), Otlp.SpanId(), Otlp.SpanId());
            (string, string)[] resource = [("service.name", service), ("service.instance.id", "web-1"), ("deployment.environment.name", "production")];
            await LocalStack.SendAsync("traces", Otlp.Traces(resource,
                Otlp.Lasting(Otlp.Span(trace, root, null, "POST /tasks/{id}/state", Otlp.Server, at, ("url.path", "/tasks/7/state"), ("http.response.status_code", "200")),
                    TimeSpan.FromMilliseconds(950)),
                Otlp.Failed(Otlp.Lasting(Otlp.Span(trace, call, root, "POST", Otlp.Client, at.AddMilliseconds(100), ("http.response.status_code", "503"),
                    ("server.address", "iam.example.test"), ("url.full", "https://iam.example.test/scopes?tenant=7")), TimeSpan.FromMilliseconds(600)))));
            await LocalStack.SendAsync("logs", Otlp.Logs(resource, (at.AddMilliseconds(760), 17, $"Command failed with Bearer {Jwt}", trace, root)));
            await LocalStack.WaitForSpansAsync(service, 2);
            for (var i = 0; i < 50 && int.Parse(await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_logs WHERE ServiceName = '{service}'")) < 1; i++)
                await Task.Delay(200, Ct);

            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            var response = await Get(client, $"/api/v1/tenants/{tenant}/telemetry/traces/{trace}/findings", token);
            var text = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var body = JsonDocument.Parse(text).RootElement;
            var summary = body.GetProperty("summary");
            Assert.Equal((service, "200", 950.0), (summary.GetProperty("rootService").GetString(), summary.GetProperty("status").GetString(),
                summary.GetProperty("durationMs").GetDouble()));
            var findings = body.GetProperty("findings").EnumerateArray().Select(f => (Kind: f.GetProperty("kind").GetString(), Severity: f.GetProperty("severity").GetString(),
                Evidence: f.GetProperty("evidence").EnumerateArray().Select(e => e.TryGetProperty("span", out var s) ? s.GetString() : null).ToList())).ToList();
            Assert.Contains(findings, f => f is { Kind: "error-origin", Severity: "error" } && f.Evidence.Contains(call));
            Assert.Contains(findings, f => f is { Kind: "hidden-failure", Severity: "error" });
            Assert.Contains(findings, f => f is { Kind: "opaque", Severity: "warning" });
            Assert.Contains(findings, f => f is { Kind: "secret", Severity: "warning" });
            Assert.Equal("error", findings[0].Severity);
            Assert.DoesNotContain(Jwt[..20], text);
            Assert.DoesNotContain("tenant=7", text);
        }

        [Fact]
        public async Task A_502_trace_names_its_deepest_error_span_as_the_origin_Async()
        {
            // The demo's error trace shape (the Console journey opens it; the names carry the run, as other tests on the stack filter by these): checkout 502 → client call → payments POST /charge fails → its database call.
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (shop, payments) = ($"tf-{_run}-shop", $"tf-{_run}-payments");
            var at = DateTimeOffset.UtcNow.AddMinutes(-2);
            var (trace, root, call, charge) = (Otlp.TraceId(), Otlp.SpanId(), Otlp.SpanId(), Otlp.SpanId());
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", shop)],
                Otlp.Failed(Otlp.Lasting(Otlp.Span(trace, root, null, $"POST /checkout-{_run}", Otlp.Server, at, ("url.path", "/checkout/cart"), ("http.response.status_code", "502")),
                    TimeSpan.FromMilliseconds(120))),
                Otlp.Failed(Otlp.Lasting(Otlp.Span(trace, call, root, $"POST payments/charge-{_run}", Otlp.Client, at.AddMilliseconds(5), ("http.request.method", "POST")),
                    TimeSpan.FromMilliseconds(100)))));
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", payments)],
                Otlp.Failed(Otlp.Lasting(Otlp.Span(trace, charge, call, $"POST /charge-{_run}", Otlp.Server, at.AddMilliseconds(10)), TimeSpan.FromMilliseconds(90))),
                Otlp.Lasting(Otlp.Span(trace, Otlp.SpanId(), charge, $"INSERT charges-{_run}", Otlp.Client, at.AddMilliseconds(20), ("db.system.name", "postgresql")),
                    TimeSpan.FromMilliseconds(5))));
            await LocalStack.WaitForSpansAsync(payments, 2);
            await LocalStack.WaitForSpansAsync(shop, 2);

            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            var body = await JsonAsync(await Get(client, $"/api/v1/tenants/{tenant}/telemetry/traces/{trace}/findings", token));
            var origin = Assert.Single(body.GetProperty("findings").EnumerateArray(), f => f.GetProperty("kind").GetString() == "error-origin");
            Assert.Equal("error", origin.GetProperty("severity").GetString());
            Assert.Equal(charge, Assert.Single(origin.GetProperty("evidence").EnumerateArray()).GetProperty("span").GetString());
            Assert.Equal("502", body.GetProperty("summary").GetProperty("status").GetString());
        }

        [Fact]
        public async Task Another_tenants_trace_and_an_unknown_one_are_404_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (trace, span, foreign) = (Otlp.TraceId(), Otlp.SpanId(), $"tf-{_run}-foreign");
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
            Assert.Equal(HttpStatusCode.NotFound, (await Get(client, $"/api/v1/tenants/{tenant}/telemetry/traces/{trace}/findings", token)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Get(client, $"/api/v1/tenants/{tenant}/telemetry/traces/{Otlp.TraceId()}/findings", token)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Get(client, $"/api/v1/tenants/{tenant}/telemetry/traces/not-a-trace/findings", token)).StatusCode);
        }

        [Fact]
        public async Task A_trace_with_only_logs_and_no_sampling_flags_says_spans_may_be_missing_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"tf-{_run}-logs";
            var (trace, at) = (Otlp.TraceId(), DateTimeOffset.UtcNow.AddMinutes(-2));
            await LocalStack.SendAsync("logs", Otlp.Logs([("service.name", service)], (at, 9, "Request starting", trace, Otlp.SpanId()), (at, 9, "Request finished", trace, Otlp.SpanId())));
            for (var i = 0; i < 50 && int.Parse(await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_logs WHERE ServiceName = '{service}'")) < 2; i++)
                await Task.Delay(200, Ct);

            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            var body = await JsonAsync(await Get(client, $"/api/v1/tenants/{tenant}/telemetry/traces/{trace}/findings", token));
            var finding = Assert.Single(body.GetProperty("findings").EnumerateArray());
            Assert.Equal(("spans-missing", "warning"), (finding.GetProperty("kind").GetString(), finding.GetProperty("severity").GetString()));
            Assert.Equal(2, body.GetProperty("summary").GetProperty("logs").GetInt32());
        }
    }
}
