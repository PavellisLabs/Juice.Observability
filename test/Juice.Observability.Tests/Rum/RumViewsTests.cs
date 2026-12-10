using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Observability.Api.Rum.Rules;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules;
using Microsoft.Extensions.Options;
using ApiFactory = Juice.Observability.Tests.ApiTests.ApiFactory;

namespace Juice.Observability.Tests.Rum
{
    /// <summary>
    /// The Browser views' reads and the RUM rule templates (RUM-4), on fixture rows in <c>rum.*</c>: a stack with the <c>rum</c> profile (RUM=1). Each test
    /// seeds its own service name, so runs on one stack don't see each other's rows.
    /// </summary>
    public sealed class RumViewsTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly Dictionary<string, string> On = new() { ["Rum:Enabled"] = "true" };
        private const string UrlTemplate = "/api/cart/{id}";

        private static async Task RequireRumTablesAsync()
        {
            LocalStack.RequireAvailable();
            var tables = long.Parse(await LocalStack.ClickHouseAsync(
                "SELECT count() FROM system.tables WHERE database = 'rum' AND name IN ('rum_traces', 'rum_logs', 'rum_rollup_1m')"));
            Assert.SkipUnless(tables == 3, "no rum tables: start the stack with the rum profile (RUM=1 deploy/local/e2e/run-all.sh)");
        }

        // The rollup keys on the source, not the service (a source is one service): each fixture app is its own source, or apps seeded in one minute merge.
        /// <summary>One app, <c>shop/&lt;service&gt;</c> in prod, ten minutes ago: rollup rows for every metric, two JS errors and two API spans in the raw tables.</summary>
        private static async Task SeedAsync(string service, string tenant)
        {
            static string Rollup(string tenant, string service, string metric, string target, int count, int errors, (int Good, int Ni, int Poor) split, string values) => $"""
                INSERT INTO rum.rum_rollup_1m SELECT toStartOfMinute(now() - 600), '{tenant}', '{service}', 'shop', '{service}', 'prod', '/cart/:id', 0, '{metric}', '{target}',
                    'Chrome', 'desktop', '4g', {count}, {errors}, {split.Good}, {split.Ni}, {split.Poor}, quantileTDigestState(toFloat64(arrayJoin([{values}])))
                """;
            await LocalStack.ClickHouseAsync(Rollup(tenant, service, "page_view", "", 4, 0, (0, 0, 0), "0"));
            await LocalStack.ClickHouseAsync(Rollup(tenant, service, "lcp", "", 3, 0, (1, 1, 1), "1000, 3000, 5000"));
            await LocalStack.ClickHouseAsync(Rollup(tenant, service, "inp", "", 1, 0, (1, 0, 0), "120"));
            await LocalStack.ClickHouseAsync(Rollup(tenant, service, "cls", "", 1, 0, (1, 0, 0), "0.05"));
            await LocalStack.ClickHouseAsync(Rollup(tenant, service, "js_error", "", 2, 2, (0, 0, 0), "0"));
            await LocalStack.ClickHouseAsync(Rollup(tenant, service, "api_duration", "api.shop", 2, 1, (0, 0, 0), "100, 300"));

            var resource = $"map('juice.platform_tenant_id', '{tenant}', 'service.namespace', 'shop', 'service.name', '{service}', 'deployment.environment.name', 'prod', 'browser.family', 'Chrome', 'device.type', 'desktop')";
            await LocalStack.ClickHouseAsync($"""
                INSERT INTO rum.rum_logs (Timestamp, ServiceName, Body, ResourceAttributes, LogAttributes) VALUES
                (now() - 600, '{service}', '', {resource}, map('juice.rum.error.kind', 'error', 'exception.type', 'TypeError', 'exception.message', 'x is undefined',
                    'exception.stacktrace', 'at cart.js:1:1', 'juice.rum.route', '/cart/:id')),
                (now() - 300, '{service}', '', {resource}, map('juice.rum.error.kind', 'error', 'exception.type', 'TypeError', 'exception.message', 'x is undefined',
                    'exception.stacktrace', 'at cart.js:1:1', 'juice.rum.route', '/cart/:id')),
                (now() - 200, '{service}', '', {resource}, map('juice.rum.error.kind', 'resource', 'exception.type', '', 'exception.message', 'https://cdn/app.css',
                    'juice.rum.route', '/cart/:id'))
                """);
            await LocalStack.ClickHouseAsync($"""
                INSERT INTO rum.rum_traces (Timestamp, TraceId, SpanId, ServiceName, SpanName, SpanKind, Duration, StatusCode, ResourceAttributes, SpanAttributes) VALUES
                (now() - 600, 'a1', 'b1', '{service}', 'GET', 'Client', 100000000, 'Unset', {resource},
                    map('server.address', 'api.shop', 'http.request.method', 'GET', 'url.template', '{UrlTemplate}', 'juice.rum.route', '/cart/:id', 'http.response.status_code', '200')),
                (now() - 300, 'a2', 'b2', '{service}', 'GET', 'Client', 300000000, 'Error', {resource},
                    map('server.address', 'api.shop', 'http.request.method', 'GET', 'url.template', '{UrlTemplate}', 'juice.rum.route', '/cart/:id', 'http.response.status_code', '503'))
                """);
        }

        private static string Window => $"from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("O"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"))}";

        private static async Task<JsonNode> GetAsync(Caller caller, string path)
        {
            using var response = await caller.GetAsync(path);
            var text = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {(int)response.StatusCode} {text}");
            return JsonNode.Parse(text)!;
        }

        [Fact]
        public async Task Views_read_the_rollup_and_raw_rows_of_their_own_tenant()
        {
            await RequireRumTablesAsync();
            var service = $"web-{Guid.NewGuid():N}"[..16];
            await SeedAsync(service, LocalStack.TenantKey);
            await SeedAsync(service, "another-tenant");
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiFactory(database, settings: On);
            using var client = factory.CreateClient();
            var (viewer, _, _, tenant) = await Caller.AllAsync(client, database);
            var app = $"namespace=shop&service={service}&{Window}";
            var rum = $"/api/v1/tenants/{tenant}/rum";

            var apps = (await GetAsync(viewer, $"{rum}/apps?{Window}"))["items"]!.AsArray().Single(a => (string)a!["service"]! == service)!;
            Assert.Equal(4, (long)apps["pageViews"]!);           // this tenant's rows only, not another's
            Assert.Equal(2, (long)apps["errors"]!);
            // The environment is keyed as rules key it: " Prod " is prod.
            Assert.Contains((await GetAsync(viewer, $"{rum}/apps?environment=%20Prod%20&{Window}"))["items"]!.AsArray(), a => (string)a!["service"]! == service && (string)a["environment"]! == "prod");
            Assert.InRange((double)apps["lcp"]!, 3000, 5000);     // the p75 of 1000, 3000, 5000

            var page = Assert.Single((await GetAsync(viewer, $"{rum}/pages?{app}"))["items"]!.AsArray())!;
            Assert.Equal(("/cart/:id", 4L), ((string)page["route"]!, (long)page["views"]!));

            var vitals = await GetAsync(viewer, $"{rum}/vitals?{app}");
            var lcp = vitals["split"]!.AsArray().Single(s => (string)s!["vital"]! == "lcp")!;
            Assert.Equal((1L, 1L, 1L), ((long)lcp["good"]!, (long)lcp["needsImprovement"]!, (long)lcp["poor"]!));
            Assert.Contains(vitals["breakdown"]!.AsArray(), b => (string)b!["dimension"]! == "browser" && (string)b["value"]! == "Chrome");

            var host = Assert.Single((await GetAsync(viewer, $"{rum}/api?{app}"))["items"]!.AsArray())!;
            Assert.Equal(("api.shop", 2L, 1L), ((string)host["host"]!, (long)host["count"]!, (long)host["errors"]!));

            var templates = await GetAsync(viewer, $"{rum}/api/templates?{app}&host=api.shop");
            Assert.False((bool)templates["narrow"]!);
            var template = Assert.Single(templates["items"]!.AsArray())!;
            Assert.Equal(("GET", "/api/cart/{id}", 2L, 1L), ((string)template["method"]!, (string)template["template"]!, (long)template["count"]!, (long)template["errors"]!));
            Assert.Single((await GetAsync(viewer, $"{rum}/pages/api?{app}&route=%2Fcart%2F%3Aid"))["items"]!.AsArray());

            var errors = await GetAsync(viewer, $"{rum}/errors?{app}");
            // Script errors only, as the rollup counts them: the failed stylesheet (kind resource) is not a JavaScript error.
            var group = Assert.Single(errors["items"]!.AsArray())!;
            Assert.Equal(("TypeError", 2L), ((string)group["type"]!, (long)group["count"]!));
            var sample = (await GetAsync(viewer, $"{rum}/errors/{(string)group["group"]!}?{app}"))["item"]!;
            Assert.Equal(("at cart.js:1:1", "Chrome"), ((string)sample["stack"]!, (string)sample["browser"]!));

            // Another tenant's id: the core's 403, before any query.
            using var other = await viewer.GetAsync($"/api/v1/tenants/{Guid.CreateVersion7()}/rum/apps?{Window}");
            Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
            // Raw reads cover at most 24 hours; the rollup's up to 30 days.
            using var wide = await viewer.GetAsync($"{rum}/errors?namespace=shop&service={service}&from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-25).ToString("O"))}");
            Assert.Equal(HttpStatusCode.BadRequest, wide.StatusCode);
        }

        [Fact]
        public async Task A_raw_read_past_its_row_cap_answers_narrow_the_range()
        {
            await RequireRumTablesAsync();
            var service = $"web-{Guid.NewGuid():N}"[..16];
            await SeedAsync(service, LocalStack.TenantKey);
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiFactory(database, settings: new Dictionary<string, string>(On) { ["Rum:RawMaxRowsToRead"] = "1" });
            using var client = factory.CreateClient();
            var (viewer, _, _, tenant) = await Caller.AllAsync(client, database);
            var app = $"namespace=shop&service={service}&{Window}";

            foreach (var path in new[] { $"errors?{app}", $"api/templates?{app}&host=api.shop", $"pages/api?{app}&route=%2Fcart%2F%3Aid" })
            {
                var capped = await GetAsync(viewer, $"/api/v1/tenants/{tenant}/rum/{path}");
                Assert.True((bool)capped["narrow"]!, path);
                Assert.Empty(capped["items"]!.AsArray());
            }
            // The rollup's reads have no such cap.
            Assert.NotEmpty((await GetAsync(viewer, $"/api/v1/tenants/{tenant}/rum/pages?{app}"))["items"]!.AsArray());
        }

        [Fact]
        public async Task Templates_observe_the_browser_service_from_the_rollup()
        {
            await RequireRumTablesAsync();
            var service = $"web-{Guid.NewGuid():N}"[..16];
            await SeedAsync(service, LocalStack.TenantKey);
            var clickHouse = new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile }));
            var window = new TelemetryWindow(LocalStack.TenantKey, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddMinutes(1), 100);
            var telemetry = new TemplateTelemetry(clickHouse, window);
            var spec = (string template) => new RuleSpec("k", template, $"shop/{service}", "prod", "", TimeSpan.FromHours(1), 1, 1, 1, JsonDocument.Parse("{}").RootElement);

            async Task<TemplateObservation> ObserveAsync(IRuleTemplate template)
                => Assert.Single(await template.ObserveAsync(spec(template.Info.Key), telemetry, new TemplateWindow(window.From, window.To, window.Limit), Ct));

            var lcp = await ObserveAsync(new LcpP75());
            Assert.Equal(($"service:shop/{service}@prod", 3L), (lcp.SubjectKey, lcp.Samples));
            Assert.InRange(lcp.Value!.Value, 3000, 5000);
            var errors = await ObserveAsync(new JsErrorRate());
            Assert.Equal((0.5, 4L), (errors.Value, errors.Samples));    // 2 errors over 4 page views
            var api = await ObserveAsync(new ApiP95());
            Assert.InRange(api.Value!.Value, 100, 300);
        }
    }
}
