using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// Core 2.0 M6 D (docs/prometheus.md, W-33): Prometheus data through the platform Collector. The site scrape is the optional second Collector config
    /// <c>deploy/local/collector/prometheus-site.yaml</c>; the e2e stack switches it on and scrapes <c>prom-demo</c>, a service that exposes
    /// <c>/metrics</c> and nothing else (deploy/local/e2e/prom-demo). The stack tests skip unless that target's data are in the stack.
    /// </summary>
    public class PrometheusSourceTests
    {
        private const string Service = "prom-demo";
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static string Repo()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) return dir.FullName;
            }
            throw new InvalidOperationException("repository root not found");
        }

        private static string[] Lines(string path) => File.ReadAllLines(Path.Combine(Repo(), path)).Select(l => l.TrimEnd()).ToArray();

        private static string[] Code(string path) => Lines(path).Where(l => !l.TrimStart().StartsWith('#')).ToArray();

        [Fact]
        public void Prometheus_site_pipeline_strips_scraped_attributes_before_it_stamps_the_deployment_tenant()
        {
            var site = Code("deploy/local/collector/prometheus-site.yaml");
            var text = string.Join('\n', site);

            // The pipeline: the strip, then the deployment's stamp (never the reserved platform tenant's), then the redaction.
            var line = Assert.Single(site, l => l.Contains("processors: [") && l.Contains("transform/strip_scraped"));
            var order = line[(line.IndexOf('[') + 1)..line.IndexOf(']')].Split(',').Select(p => p.Trim()).ToList();
            // transform/redact_integrations, not transform/redact: only it redacts the resource, where a target's labels can land.
            Assert.Equal(["memory_limiter", "transform/strip_scraped", "resource/stamp_tenant", "resource/mark_scraped", "transform/redact_integrations"], order);

            // target_info is dropped before the receiver merges its labels into the resource (it would overwrite service.name and service.instance.id).
            var drop = Array.FindIndex(site, l => l.Trim() == "regex: target_info");
            Assert.True(drop > 0 && site[drop - 1].Contains("__name__") && site[drop + 1].Trim() == "action: drop", "the scrape must drop target_info");
            Assert.Contains("(?i)^juice[._].*", text);
            Assert.DoesNotContain("honor_labels: true", text);   // would let a target's own job and instance labels win over the scrape's
            Assert.DoesNotContain("stamp_platform", text);
            Assert.DoesNotContain("juice-platform", text);
            Assert.Contains("receivers: [prometheus/site]", text);

            // Every level of a metric: a label is a data point attribute, target_info becomes resource attributes.
            foreach (var context in new[] { "resource", "scope", "datapoint" }) Assert.Contains($"- context: {context}", text);
            Assert.Contains(@"delete_matching_keys(attributes, ""(?i)^juice[._].*"")", text);
            Assert.Contains(@"delete_key(attributes, ""platform.tenant.id"")", text);
            Assert.Contains(@"delete_key(attributes, ""tenant.id"")", text);

            // The stamp the pipeline names is the deployment's, from its configuration, and an upsert (it overwrites whatever is there).
            var config = string.Join('\n', Code("deploy/local/collector/config.yaml"));
            var stamp = config[config.IndexOf("resource/stamp_tenant:", StringComparison.Ordinal)..];
            stamp = stamp[..stamp.IndexOf("resource/stamp_platform:", StringComparison.Ordinal)];
            Assert.Contains("value: ${env:JUICE_PLATFORM_TENANT_ID}", stamp);
            Assert.Contains("action: upsert", stamp);

            // W-66: the scrape marker is the pipeline's own (after the strip, an upsert), and the OTLP pipelines strip it, so no sender claims it.
            var mark = text[text.IndexOf("resource/mark_scraped:", StringComparison.Ordinal)..];
            Assert.Contains("key: juice.scrape", mark);
            Assert.Contains("action: upsert", mark[..mark.IndexOf("service:", StringComparison.Ordinal)]);
            var strip = config[config.IndexOf("transform/strip_untrusted_tenant:", StringComparison.Ordinal)..];
            Assert.Contains(@"delete_key(attributes, ""juice.scrape"")", strip[..strip.IndexOf("resource/integration_bearer:", StringComparison.Ordinal)]);
        }

        [Fact]
        public void The_platform_Collectors_own_configuration_does_not_scrape_a_site()
        {
            // Optional: nothing scrapes unless the second file is given to the Collector, so a default deployment is what it was.
            var config = string.Join('\n', Code("deploy/local/collector/config.yaml"));
            Assert.DoesNotContain("prometheus/site", config);
            Assert.DoesNotContain("prometheus_remote_write", config);   // alpha in the pinned distribution, not enabled (docs/prometheus.md)
        }

        // ─── the stack ──────────────────────────────────────────────────────────

        private static readonly HttpClient Api = new() { BaseAddress = new Uri($"http://{LocalStack.StackHost}:{LocalStack.ApiPort}") };

        private static string? _token;

        /// <summary>
        /// alice (admin) of the deployment's own tenant, as the journeys sign in (the CLI client): the running API serves the deployment's tenant, whereas
        /// <see cref="LocalStack.TokenAsync"/>'s test client belongs to the integration tests' tenant.
        /// </summary>
        private static async Task<string> TokenAsync()
        {
            if (_token is not null) return _token;
            using var keycloak = new HttpClient();
            using var response = await keycloak.PostAsync($"{LocalStack.Authority}/protocol/openid-connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "juice-platform-cli",
                ["username"] = "alice",
                ["password"] = LocalStack.Secret("KEYCLOAK_DEMO_PASSWORD"),
            }), Ct);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.True(response.IsSuccessStatusCode, json.ToString());
            return _token = json.GetProperty("access_token").GetString()!;
        }

        private static async Task<JsonElement> ApiAsync(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, $"/api/v1{path}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
            if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await Api.SendAsync(request, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {text}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        private static async Task<Guid> TenantAsync() => (await ApiAsync(HttpMethod.Get, "/tenants")).GetProperty("items")[0].GetProperty("id").GetGuid();

        /// <summary>Waits until the scrape's data are in ClickHouse; skips (with the reason) when this stack doesn't scrape the target.</summary>
        private static async Task RequireScrapedAsync()
        {
            LocalStack.RequireAvailable();
            var count = 0;
            for (var i = 0; i < 20 && count == 0; i++)
            {
                count = int.Parse(await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_metrics_gauge WHERE ServiceName = '{Service}' AND TimeUnix > now() - INTERVAL 5 MINUTE"));
                if (count == 0) await Task.Delay(1000, Ct);
            }
            Assert.SkipUnless(count > 0, $"this stack's Collector does not scrape {Service} (deploy/local/e2e/run-all.sh's overlay turns on collector/prometheus-site.yaml)");
        }

        [Fact]
        public async Task Prometheus_only_service_is_discovered_and_has_health_Async()
        {
            await RequireScrapedAsync();
            var tenant = await TenantAsync();
            // No span, log or OTLP point of this service exists: only the scrape.
            Assert.Equal("0", await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_traces WHERE ServiceName = '{Service}'"));

            JsonElement? found = null;
            for (var i = 0; i < 120 && found is null; i++)
            {
                var page = await ApiAsync(HttpMethod.Get, $"/tenants/{tenant}/resources?type=service&limit=200");
                foreach (var item in page.GetProperty("items").EnumerateArray())
                {
                    if (item.GetProperty("key").GetString() == Service) found = item;
                }
                if (found is null) await Task.Delay(2000, Ct);
            }
            Assert.True(found is not null, $"{Service} was not discovered from its metrics within 4 minutes");

            // Health for the service, from the evidence its metrics are: not Unknown, and fresh.
            string? state = null;
            for (var i = 0; i < 120 && state is null or "Unknown"; i++)
            {
                var health = await ApiAsync(HttpMethod.Get, $"/tenants/{tenant}/health?subjectType=service&limit=200");
                foreach (var item in health.GetProperty("items").EnumerateArray())
                {
                    if (item.GetProperty("subjectName").GetString() == Service) state = item.GetProperty("state").GetString();
                }
                if (state is null or "Unknown") await Task.Delay(2000, Ct);
            }
            Assert.Equal("Healthy", state);

            // The scraped metric is in the catalog under the Prometheus name.
            var metrics = await ApiAsync(HttpMethod.Get, $"/tenants/{tenant}/telemetry/metrics");
            Assert.Contains(metrics.GetProperty("items").EnumerateArray(), m => m.GetProperty("name").GetString() == "demo_queue_depth");
        }

        [Fact]
        public async Task Scraped_label_cannot_set_the_tenant_Async()
        {
            await RequireScrapedAsync();
            var tenant = LocalStack.Secret("JUICE_PLATFORM_TENANT_ID");
            const string recent = "TimeUnix > now() - INTERVAL 5 MINUTE";

            // The target's hostile series did arrive (so the strip was exercised), in every table the target's data land in.
            Assert.True(int.Parse(await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_metrics_gauge WHERE ServiceName = '{Service}' AND MetricName = 'demo_hostile' AND {recent}")) > 0,
                "the hostile demo_hostile series did not arrive: the test would prove nothing");

            // Every row of the target, in all tenants: the deployment's tenant and the pipeline's scrape marker (W-66), and no other reserved attribute on any level.
            foreach (var table in new[] { "otel_metrics_gauge", "otel_metrics_sum" })
            {
                var row = await LocalStack.ClickHouseAsync($"""
                    SELECT count(),
                           countIf(ResourceAttributes['juice.platform_tenant_id'] != '{tenant}'),
                           countIf(arrayExists(k -> match(k, '(?i)^juice[._]') AND k NOT IN ('juice.platform_tenant_id', 'juice.scrape'), mapKeys(ResourceAttributes))
                                   OR mapContains(ResourceAttributes, 'tenant.id') OR mapContains(ResourceAttributes, 'platform.tenant.id')),
                           countIf(arrayExists(k -> match(k, '(?i)^juice[._]'), mapKeys(Attributes)) OR arrayExists(k -> match(k, '(?i)^juice[._]'), mapKeys(ScopeAttributes))
                                   OR mapContains(Attributes, 'tenant.id') OR mapContains(Attributes, 'platform.tenant.id')),
                           countIf(has(mapValues(ResourceAttributes), 'evil-tenant') OR has(mapValues(ResourceAttributes), 'evil-collector')
                                   OR ResourceAttributes['juice.platform_tenant_id'] = 'juice-platform'),
                           countIf(ResourceAttributes['juice.scrape'] != 'true')
                    FROM otel.{table} WHERE ServiceName = '{Service}' AND {recent}
                    FORMAT TSV
                    """);
                var cells = row.Split('\t').Select(long.Parse).ToArray();
                Assert.True(cells[0] > 0 || table == "otel_metrics_sum", $"{table}: no rows of {Service}");
                Assert.Equal(0, cells[1]);   // another tenant, the reserved platform tenant or none
                Assert.Equal(0, cells[2]);   // a reserved attribute on the resource
                Assert.Equal(0, cells[3]);   // a reserved attribute on a data point or scope
                Assert.Equal(0, cells[4]);   // a hostile value reached the resource
                Assert.Equal(0, cells[5]);   // a row without the pipeline's own scrape marker
            }

            // The target's hostile target_info (another service's identity, a credential-like label) reaches nothing: no row of the victim service
            // anywhere, the instance is the one the scrape names, and no credential-like attribute on any level of the target's rows.
            foreach (var table in new[] { "otel_metrics_gauge", "otel_metrics_sum", "otel_metrics_histogram", "otel_metrics_summary" })
            {
                Assert.Equal("0", await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.{table} WHERE ServiceName = 'victim-svc' OR ResourceAttributes['service.instance.id'] = 'victim-1' OR has(mapValues(ResourceAttributes), 's3cret')"));
                Assert.Equal("0", await LocalStack.ClickHouseAsync($"""
                    SELECT count() FROM otel.{table} WHERE ServiceName = '{Service}'
                      AND (arrayExists(k -> match(k, '(?i)api[._-]?key'), mapKeys(ResourceAttributes)) OR arrayExists(k -> match(k, '(?i)api[._-]?key'), mapKeys(Attributes)))
                    """));
            }
            Assert.Equal("0", await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_metrics_gauge WHERE ServiceName = '{Service}' AND {recent} AND ResourceAttributes['service.instance.id'] != '{Service}:9100'"));

            // Nothing of the target is stored under the reserved platform tenant or the hostile one, in any metric table.
            foreach (var table in new[] { "otel_metrics_gauge", "otel_metrics_sum", "otel_metrics_histogram", "otel_metrics_summary" })
            {
                var other = await LocalStack.ClickHouseAsync($"""
                    SELECT count() FROM otel.{table}
                    WHERE ResourceAttributes['juice.platform_tenant_id'] IN ('juice-platform', 'evil-tenant') AND ServiceName = '{Service}'
                    """);
                Assert.Equal("0", other);
            }
        }

        [Fact]
        public async Task Prometheus_metric_rule_on_a_scraped_metric_fires_Async()
        {
            await RequireScrapedAsync();
            var tenant = await TenantAsync();
            var key = $"e2e-prom-{Guid.NewGuid():N}"[..20];
            await ApiAsync(HttpMethod.Post, $"/tenants/{tenant}/rules", new
            {
                key,
                name = $"Prometheus queue {key}",
                template = "MetricThreshold",
                severity = "Warning",
                service = Service,
                threshold = 100,
                forDuration = "00:00:00",
                window = "00:05:00",
                minimumSamples = 1,
                metric = new { name = "demo_queue_depth", kind = "Gauge", aggregation = "Max" },
            });
            try
            {
                var fired = false;
                for (var i = 0; i < 150 && !fired; i++)
                {
                    var alerts = await ApiAsync(HttpMethod.Get, $"/tenants/{tenant}/alerts?state=firing&limit=200");
                    fired = alerts.GetProperty("items").EnumerateArray().Any(a => a.GetProperty("rule").GetString() == key);
                    if (!fired) await Task.Delay(2000, Ct);
                }
                Assert.True(fired, $"rule {key} on demo_queue_depth (250 > 100) did not fire within 5 minutes");
            }
            finally
            {
                // A rule is disabled, never deleted: leave none firing for the stack's other tests.
                await ApiAsync(HttpMethod.Put, $"/tenants/{tenant}/rules/{key}", new
                {
                    template = "MetricThreshold",
                    name = $"Prometheus queue {key}",
                    severity = "Warning",
                    service = Service,
                    threshold = 100,
                    forDuration = "00:00:00",
                    window = "00:05:00",
                    minimumSamples = 1,
                    enabled = false,
                    metric = new { name = "demo_queue_depth", kind = "Gauge", aggregation = "Max" },
                });
            }
        }
    }
}
