using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Rules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests
{
    /// <summary>An alert that fires before discovery has met its service still records the environment, and is linked to the service once discovery creates it.</summary>
    public class AlertBeforeDiscoveryTests
    {
        private readonly string _run = Guid.NewGuid().ToString("N")[..8];
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static Alert Open(Guid tenant, Guid rule, string ruleKey, string subjectKey, HealthSubject type = HealthSubject.Service, Guid? environment = null)
        {
            var now = DateTimeOffset.UtcNow;
            return new Alert
            {
                TenantId = tenant, RuleId = rule, DedupKey = $"{ruleKey}|{subjectKey}", SubjectKey = subjectKey, SubjectType = type, EnvironmentId = environment,
                State = AlertState.Firing, BreachStartedAt = now.AddMinutes(-5), FiredAt = now.AddMinutes(-5), LastEvaluatedAt = now, Evidence = [],
            };
        }

        private static async Task<Rule> AddRuleAsync(PlatformDbContext db, Guid tenant, RuleDefinition definition)
        {
            var rule = new Rule
            {
                TenantId = tenant, Key = definition.Key, Name = definition.Name, Template = definition.Template, Severity = definition.Severity,
                Definition = definition.ToJson(), DefinitionHash = definition.Hash(), LoadedAt = DateTimeOffset.UtcNow,
            };
            db.Rules.Add(rule);
            await db.SaveChangesAsync(Ct);
            return rule;
        }

        private static Task ReconcileAsync(PlatformDbContext db, Guid tenant, params (string Namespace, string Name)[] services)
            => new Reconciler(db, new Normalizer([]), new DiscoveryOptions(), TimeProvider.System).ApplyAsync(tenant,
                [.. services.Select(s => new ResourceObservation
                {
                    ServiceNamespace = s.Namespace, ServiceName = s.Name, InstanceId = "i", Environment = "production",
                    FirstSeen = DateTimeOffset.UtcNow, LastSeen = DateTimeOffset.UtcNow, Records = 1,
                })], [], [], Ct);

        private static RuleDefinition Definition(string key, string service, string metric) => new()
        {
            Key = key, Name = "Depth", Template = RuleTemplate.MetricThreshold, Service = service, Threshold = 10,
            ForDuration = TimeSpan.Zero, RecoveryDuration = TimeSpan.Zero,
            Metric = new MetricSpec { Name = metric, Kind = MetricKind.Gauge, Aggregation = MetricAggregation.Last },
        };

        /// <summary>
        /// A link is never undone, so discovery links only a key that names exactly one service: "orders@eu" is not "orders", and "shop/orders" can be
        /// the empty namespace's service of that name as well as namespace shop's "orders". Another tenant's alerts and host alerts are left alone.
        /// </summary>
        [Fact]
        public async Task Discovery_links_only_the_alerts_of_exactly_that_service_in_that_tenant_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            Guid tenant;
            Alert exact, atEu, slashed, namespaced, host, other;
            await using (var db = database.Context())
            {
                tenant = (await db.Tenants.SingleAsync(Ct)).Id;
                var otherTenant = new PlatformTenant { Key = $"other-{_run}", DisplayName = "Other" };
                db.Tenants.Add(otherTenant);
                await db.SaveChangesAsync(Ct);
                var rule = await AddRuleAsync(db, tenant, Definition($"r-{_run}", "x", "m"));
                var otherRule = await AddRuleAsync(db, otherTenant.Id, Definition($"r-{_run}", "x", "m"));
                (exact, atEu, slashed, namespaced, host, other) = (
                    Open(tenant, rule.Id, rule.Key, "service:orders@production"),
                    Open(tenant, rule.Id, rule.Key, "service:orders@eu@production"),
                    Open(tenant, rule.Id, rule.Key, "service:shop/billing@production"),   // the empty namespace's service "shop/billing"
                    Open(tenant, rule.Id, rule.Key, "service:shop/orders@production"),
                    Open(tenant, rule.Id, rule.Key, "host:orders", HealthSubject.Host),
                    Open(otherTenant.Id, otherRule.Id, otherRule.Key, "service:orders@production"));
                db.AddRange(exact, atEu, slashed, namespaced, host, other);
                await db.SaveChangesAsync(Ct);
                await ReconcileAsync(db, tenant, ("", "orders"), ("shop", "billing"), ("", "orders@eu"));
            }

            await using var check = database.Context();
            var orders = (await check.Services.SingleAsync(s => s.Namespace == "" && s.Name == "orders", Ct)).Id;
            async Task<Guid?> Subject(Alert a) => (await check.Alerts.AsNoTracking().SingleAsync(x => x.Id == a.Id, Ct)).SubjectId;
            Assert.Equal(orders, await Subject(exact));
            Assert.Null(await Subject(atEu));        // service "orders" in environment "eu@production" or service "orders@eu" in "production": the evaluator decides
            Assert.Null(await Subject(slashed));     // could be namespace shop's "billing" or the empty namespace's "shop/billing"
            Assert.Null(await Subject(namespaced));  // no service yet
            Assert.Null(await Subject(host));
            Assert.Null(await Subject(other));       // the other tenant's alert, same key

            // Running it again changes nothing.
            await using (var db = database.Context()) await ReconcileAsync(db, tenant, ("", "orders"));
            Assert.Equal(orders, await Subject(exact));
        }

        /// <summary>An open alert stored before the fix (no environment, no subject) is filled in by the next evaluation; a host alert and another tenant's are not.</summary>
        [Fact]
        public Task Evaluation_fills_an_open_alert_stored_without_environment_or_subject_Async() => EvaluationFillsAsync("", "legacy");

        /// <summary>The same for a namespaced service, which discovery leaves to the evaluator (its key can't tell the namespace from a slash in the name).</summary>
        [Fact]
        public Task Evaluation_links_an_alert_for_a_namespaced_service_Async() => EvaluationFillsAsync($"demo-shop-{_run}", "checkout");

        private async Task EvaluationFillsAsync(string ns, string name)
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (service, metric) = ($"abd-{_run}-{name}", $"abd.{_run}.{name}");
            var subject = $"service:{(ns.Length == 0 ? service : $"{ns}/{service}")}@production";
            var resource = ns.Length == 0
                ? new[] { ("service.name", service), ("deployment.environment.name", "production") }
                : [("service.name", service), ("service.namespace", ns), ("deployment.environment.name", "production")];
            var definition = Definition($"abd-{_run}-{name}", ns.Length == 0 ? service : $"{ns}/{service}", metric);
            Rule rule;
            Alert legacy, host, other;
            Guid tenant;
            await using (var db = database.Context())
            {
                tenant = (await db.Tenants.SingleAsync(Ct)).Id;
                var otherTenant = new PlatformTenant { Key = $"other-{_run}", DisplayName = "Other" };
                db.Tenants.Add(otherTenant);
                await db.SaveChangesAsync(Ct);
                rule = await AddRuleAsync(db, tenant, definition);
                var otherRule = await AddRuleAsync(db, otherTenant.Id, Definition($"abd-{_run}-{name}-o", service, metric));
                // Discovery meets the service first, so it cannot be what links the alert stored after: only the evaluator can fill the subject.
                await ReconcileAsync(db, tenant, (ns, service));
                (legacy, host, other) = (Open(tenant, rule.Id, rule.Key, subject),
                    Open(tenant, rule.Id, rule.Key, "host:web-1", HealthSubject.Host),
                    Open(otherTenant.Id, otherRule.Id, otherRule.Key, subject));
                db.AddRange(legacy, host, other);
                await db.SaveChangesAsync(Ct);
                Assert.Null((await db.Alerts.AsNoTracking().SingleAsync(a => a.Id == legacy.Id, Ct)).SubjectId);
            }
            await LocalStack.SendAsync("metrics", OtlpMetrics.Gauge(resource, metric, [], (DateTimeOffset.UtcNow.AddMinutes(-1), 99)));
            for (var i = 0; i < 100 && int.Parse(await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_metrics_gauge WHERE MetricName = '{metric}'")) < 1; i++)
            {
                await Task.Delay(200, Ct);
            }

            await PlatformServices.Evaluator(database).EvaluateAsync(rule, Ct);

            await using var check = database.Context();
            var svc = await check.Services.SingleAsync(s => s.Name == service, Ct);
            var production = await check.Environments.SingleAsync(e => e.TenantId == tenant && e.Key == "production", Ct);
            var filled = await check.Alerts.AsNoTracking().SingleAsync(a => a.Id == legacy.Id, Ct);
            Assert.Equal((svc.Id, production.Id), (filled.SubjectId, filled.EnvironmentId));
            Assert.Equal(1, await check.Alerts.CountAsync(a => a.TenantId == tenant && a.SubjectKey == legacy.SubjectKey, Ct));   // no duplicate
            var untouchedHost = await check.Alerts.AsNoTracking().SingleAsync(a => a.Id == host.Id, Ct);
            Assert.Equal((null, null), (untouchedHost.SubjectId, untouchedHost.EnvironmentId));
            var untouchedOther = await check.Alerts.AsNoTracking().SingleAsync(a => a.Id == other.Id, Ct);
            Assert.Equal((null, null), (untouchedOther.SubjectId, untouchedOther.EnvironmentId));
        }

        /// <summary>The evaluator and discovery both create an environment they meet first: a concurrent insert of the same one fails neither.</summary>
        [Fact]
        public async Task Concurrent_creation_of_the_same_environment_fails_neither_side_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            Guid tenant;
            await using (var db = database.Context()) tenant = (await db.Tenants.SingleAsync(Ct)).Id;

            for (var round = 0; round < 20; round++)
            {
                var key = $"env-{round}";
                var start = new TaskCompletionSource();
                var sides = Enumerable.Range(0, 4).Select(async _ =>
                {
                    await using var db = database.Context();
                    await start.Task;
                    return (await EnvironmentStore.EnsureAsync(db, tenant, [key], DateTimeOffset.UtcNow, Ct))[key].Id;
                }).ToList();
                start.SetResult();
                var ids = await Task.WhenAll(sides);
                Assert.Single(ids.Distinct());
                await using var check = database.Context();
                Assert.Equal(ids[0], (await check.Environments.SingleAsync(e => e.TenantId == tenant && e.Key == key, Ct)).Id);
            }
        }

        [Fact]
        public async Task Alert_fired_before_discovery_has_its_environment_and_is_linked_when_the_service_is_found_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (service, metric) = ($"abd-{_run}-checkout", $"abd.{_run}.depth");
            var resource = new[] { ("service.name", service), ("deployment.environment.name", "production") };

            var definition = new RuleDefinition
            {
                Key = $"abd-{_run}", Name = "Depth", Template = RuleTemplate.MetricThreshold, Service = service, Threshold = 10,
                ForDuration = TimeSpan.Zero, RecoveryDuration = TimeSpan.Zero,
                Metric = new MetricSpec { Name = metric, Kind = MetricKind.Gauge, Aggregation = MetricAggregation.Last },
            };
            Assert.Empty(definition.Validate());
            Rule rule;
            await using (var db = database.Context())
            {
                rule = new Rule
                {
                    TenantId = (await db.Tenants.SingleAsync(Ct)).Id, Key = definition.Key, Name = definition.Name, Template = definition.Template,
                    Severity = definition.Severity, Definition = definition.ToJson(), DefinitionHash = definition.Hash(), LoadedAt = DateTimeOffset.UtcNow,
                };
                db.Rules.Add(rule);
                await db.SaveChangesAsync(Ct);
            }
            await LocalStack.SendAsync("metrics", OtlpMetrics.Gauge(resource, metric, [], (DateTimeOffset.UtcNow.AddMinutes(-1), 99)));
            for (var i = 0; i < 100 && int.Parse(await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_metrics_gauge WHERE MetricName = '{metric}'")) < 1; i++)
            {
                await Task.Delay(200, Ct);
            }

            var evaluator = PlatformServices.Evaluator(database);
            await evaluator.EvaluateAsync(rule, Ct);
            await evaluator.EvaluateAsync(rule, Ct);

            // Fired, and discovery has not run: no service exists yet, but the environment is known from the telemetry.
            await using (var db = database.Context())
            {
                var alert = await db.Alerts.SingleAsync(Ct);
                Assert.Equal(AlertState.Firing, alert.State);
                Assert.Null(alert.SubjectId);
                var environment = await db.Environments.SingleAsync(e => e.Id == alert.EnvironmentId, Ct);
                Assert.Equal("production", environment.Key);
            }

            await LocalStack.SendAsync("traces", Otlp.Traces(resource, Otlp.Requests(5, 0, DateTimeOffset.UtcNow.AddMinutes(-1))));
            await LocalStack.WaitForSpansAsync(service, 5);
            await new DiscoveryRunner(new ServiceCollection().AddDbContext<PlatformDbContext>(o => PlatformDbContext.Configure(o, database.ConnectionString))
                    .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile })),
                Options.Create(new DiscoveryOptions { Lag = TimeSpan.Zero, InitialLookback = TimeSpan.FromMinutes(30) }),
                Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }), TimeProvider.System,
                NullLogger<DiscoveryRunner>.Instance).RunOnceAsync(Ct);

            await using (var db = database.Context())
            {
                var svc = await db.Services.SingleAsync(s => s.Name == service, Ct);
                var alert = await db.Alerts.SingleAsync(Ct);
                Assert.Equal(svc.Id, alert.SubjectId);
                // What the Alerts page's environment filter asks.
                Assert.Equal(1, await db.Alerts.CountAsync(a => db.Environments.Any(e => e.Id == a.EnvironmentId && e.Key == "production"), Ct));
                Assert.Equal(1, await db.Environments.CountAsync(e => e.Key == "production", Ct));   // discovery reused it
                Assert.Equal($"{rule.Key}|service:{service}@production", alert.DedupKey);            // the dedup key is unchanged
            }

            // Another evaluation after the link is idempotent: still one open alert.
            await evaluator.EvaluateAsync(rule, Ct);
            await using (var db = database.Context()) Assert.Equal(1, await db.Alerts.CountAsync(Ct));
        }
    }
}
