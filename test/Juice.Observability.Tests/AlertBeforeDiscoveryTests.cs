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
                new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader })),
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
