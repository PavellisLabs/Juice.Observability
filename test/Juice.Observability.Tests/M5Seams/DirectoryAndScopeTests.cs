using System.Text.Json;
using Juice.Observability.Api;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static Juice.Observability.Tests.ApiTests;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>
    /// What a module that took correlation or capacity over reads: <see cref="ICoreDirectory"/>'s alerts, hosts and dependencies, and <see cref="ITelemetryScopes"/>
    /// (core 2.0 M5, W-29). Every read is the platform tenant's; another tenant's ids answer as unknown ones.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class DirectoryAndScopeTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private const string LimitClause = "LIMIT {limit:UInt32}";

        private static Dictionary<string, string?> With(Dictionary<string, string?> settings)
        {
            settings["ClickHouse:ConnectionString"] = LocalStack.ClickHouseReader;
            return settings;
        }

        private static Task<ModuleTestHost> HostAsync(ScratchDatabase database)
            => ModuleTestHost.StartAsync(b => { b.AddObservabilityModule<CapacityStub>(); }, database, hostedServices: false, With(M5.Off(CoreMovedFeatures.Capacity)));

        private sealed record Seeded(Guid Alert, Guid Acknowledged, Guid Pending, Guid Resolved, Guid Incident, Guid ResolvedIncident, Guid Service, Guid Other, Guid Host, Guid ServiceOfOther,
            Guid AlertOfOther, Guid IncidentOfOther, Guid EdgeTarget, Guid Environment);

        /// <summary>The platform tenant's alerts, incidents, service, host and edges, and the same kinds for a second tenant.</summary>
        private static async Task<Seeded> SeedAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            var tenant = (await db.Tenants.SingleAsync(t => t.Key == LocalStack.TenantKey, Ct)).Id;
            var other = new PlatformTenant { Key = "second-tenant", DisplayName = "Second" };
            db.Add(other);
            var now = DateTimeOffset.UtcNow;
            DeploymentEnvironment Env(Guid owner) => new() { TenantId = owner, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
            var (envMine, envTheirs) = (Env(tenant), Env(other.Id));
            Service Svc(Guid owner, string name) => new() { TenantId = owner, Namespace = "shop", Name = name, FirstSeen = now, LastSeen = now };
            var (orders, payments, theirs) = (Svc(tenant, "orders"), Svc(tenant, "payments"), Svc(other.Id, "orders"));
            Rule NewRule(Guid owner) => new() { TenantId = owner, Key = "errors", Name = "errors", Template = RuleTemplate.ErrorRate, Definition = "{}", DefinitionHash = "h", LoadedAt = now, ManagedBy = ManagedBy.Api };
            var (ruleMine, ruleTheirs) = (NewRule(tenant), NewRule(other.Id));
            Alert NewAlert(Rule rule, Service service, DeploymentEnvironment env, string key, AlertState state, DateTimeOffset at) => new()
            {
                TenantId = rule.TenantId, RuleId = rule.Id, DedupKey = $"{rule.Key}|{key}", SubjectKey = $"service:shop/{service.Name}@production#{key}", SubjectType = HealthSubject.Service,
                SubjectId = service.Id, EnvironmentId = env.Id, Severity = AlertSeverity.Critical, State = state, BreachStartedAt = at, FiredAt = state == AlertState.Pending ? null : at,
                LastEvaluatedAt = now, ResolvedAt = state == AlertState.Resolved ? now : null,
            };
            var firing = NewAlert(ruleMine, orders, envMine, "f", AlertState.Firing, now.AddMinutes(-3));
            var acknowledged = NewAlert(ruleMine, payments, envMine, "k", AlertState.Firing, now.AddMinutes(-2));
            acknowledged.AcknowledgedAt = now;
            acknowledged.AcknowledgedBy = "erin";
            var pending = NewAlert(ruleMine, orders, envMine, "p", AlertState.Pending, now);
            var resolved = NewAlert(ruleMine, orders, envMine, "r", AlertState.Resolved, now.AddHours(-1));
            var foreign = NewAlert(ruleTheirs, theirs, envTheirs, "f", AlertState.Firing, now);
            Incident NewIncident(Guid owner, IncidentState state) => new() { TenantId = owner, Title = "i", Severity = AlertSeverity.Critical, State = state, CreatedBy = "seed", CreatedAt = now, UpdatedAt = now };
            var (open, done, foreignIncident) = (NewIncident(tenant, IncidentState.Open), NewIncident(tenant, IncidentState.Resolved), NewIncident(other.Id, IncidentState.Open));
            db.AddRange(envMine, envTheirs, orders, payments, theirs, ruleMine, ruleTheirs, firing, acknowledged, pending, resolved, foreign, open, done, foreignIncident);
            db.IncidentAlerts.AddRange(
                new IncidentAlert { TenantId = tenant, IncidentId = open.Id, AlertId = firing.Id, AddedBy = "seed", AddedAt = now },
                new IncidentAlert { TenantId = tenant, IncidentId = done.Id, AlertId = resolved.Id, AddedBy = "seed", AddedAt = now },
                new IncidentAlert { TenantId = other.Id, IncidentId = foreignIncident.Id, AlertId = foreign.Id, AddedBy = "seed", AddedAt = now });
            // Hosts, with a health snapshot each, and an edge each way: orders calls payments, and the second tenant's orders calls a host of its own.
            Resource Host(Guid owner, string key) => new() { TenantId = owner, Type = ResourceType.Host, Key = key, DisplayName = key.ToUpperInvariant(), FirstSeen = now, LastSeen = now };
            var (hostMine, hostTheirs) = (Host(tenant, "web-1"), Host(other.Id, "web-9"));
            db.AddRange(hostMine, hostTheirs);
            db.HealthSnapshots.AddRange(
                new HealthSnapshot { TenantId = tenant, SubjectType = HealthSubject.Host, SubjectId = hostMine.Id, State = HealthState.Degraded, PolicyVersion = "p", EvaluatedAt = now, Since = now },
                new HealthSnapshot { TenantId = other.Id, SubjectType = HealthSubject.Host, SubjectId = hostTheirs.Id, State = HealthState.Critical, PolicyVersion = "p", EvaluatedAt = now, Since = now });
            db.HealthSnapshots.AddRange(
                new HealthSnapshot { TenantId = tenant, SubjectType = HealthSubject.Service, SubjectId = orders.Id, EnvironmentId = envMine.Id, State = HealthState.Unhealthy, PolicyVersion = "p", EvaluatedAt = now, Since = now },
                new HealthSnapshot { TenantId = other.Id, SubjectType = HealthSubject.Service, SubjectId = theirs.Id, EnvironmentId = envTheirs.Id, State = HealthState.Critical, PolicyVersion = "p", EvaluatedAt = now, Since = now });
            db.Dependencies.AddRange(
                new Dependency { TenantId = tenant, EnvironmentId = envMine.Id, SourceServiceId = orders.Id, Relation = DependencyRelation.Calls, TargetServiceId = payments.Id, Confidence = DependencyConfidence.Observed, FirstSeen = now, LastSeen = now },
                new Dependency { TenantId = other.Id, EnvironmentId = envTheirs.Id, SourceServiceId = theirs.Id, Relation = DependencyRelation.UsesDatabase, TargetResourceId = hostTheirs.Id, Confidence = DependencyConfidence.Inferred, FirstSeen = now, LastSeen = now });
            await db.SaveChangesAsync(Ct);
            return new Seeded(firing.Id, acknowledged.Id, pending.Id, resolved.Id, open.Id, done.Id, orders.Id, payments.Id, hostMine.Id, theirs.Id, foreign.Id, foreignIncident.Id, hostTheirs.Id, envMine.Id);
        }

        [Fact]
        public async Task Directory_alerts_hosts_edges_only_platform_tenant()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var ids = await SeedAsync(database);
            await using var scope = host.App.Services.CreateAsyncScope();
            var directory = scope.ServiceProvider.GetRequiredService<ICoreDirectory>();

            // One alert: with its rule's template, the environment's key, the service, and the unresolved incident it is in.
            var alert = await directory.AlertAsync(ids.Alert, Ct);
            Assert.NotNull(alert);
            Assert.Equal(("errors", "ErrorRate", "Critical", "firing", ids.Service, "production", ids.Incident), (alert.RuleKey, alert.Template, alert.Severity, alert.State, alert.ServiceId, alert.Environment, alert.OpenIncidentId));
            Assert.Equal(("service", ids.Service, true), (alert.SubjectType, alert.SubjectId, alert.FiredAt is not null));
            // Acknowledged, pending and resolved say so; an alert in a resolved incident is in none.
            Assert.Equal("acknowledged", (await directory.AlertAsync(ids.Acknowledged, Ct))!.State);
            Assert.Equal("pending", (await directory.AlertAsync(ids.Pending, Ct))!.State);
            var resolved = (await directory.AlertAsync(ids.Resolved, Ct))!;
            Assert.Equal(("resolved", (Guid?)null), (resolved.State, resolved.OpenIncidentId));

            // Another tenant's alert, and one nobody has, are the same answer.
            Assert.Null(await directory.AlertAsync(ids.AlertOfOther, Ct));
            Assert.Null(await directory.AlertAsync(Guid.NewGuid(), Ct));

            // The open ones: firing and acknowledged, the platform's, newest first; never the pending, the resolved or the other tenant's.
            Assert.Equal([ids.Acknowledged, ids.Alert], (await directory.OpenAlertsAsync(10, Ct)).Select(a => a.Id));
            Assert.Single(await directory.OpenAlertsAsync(1, Ct));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => directory.OpenAlertsAsync(0, Ct));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => directory.OpenAlertsAsync(501, Ct));

            // An incident's alerts only while it is unresolved and the platform's.
            Assert.Equal([ids.Alert], await directory.OpenIncidentAlertsAsync(ids.Incident, Ct));
            Assert.Empty(await directory.OpenIncidentAlertsAsync(ids.ResolvedIncident, Ct));
            Assert.Empty(await directory.OpenIncidentAlertsAsync(ids.IncidentOfOther, Ct));
            Assert.Empty(await directory.OpenIncidentAlertsAsync(Guid.NewGuid(), Ct));

            // Hosts by name, in any case; the other tenant's host is unknown.
            var web = (await directory.HostAsync("web-1", Ct))!;
            Assert.Equal(new Juice.Observability.Extensibility.CoreHost(ids.Host, "WEB-1", "Degraded") { EvaluatedAt = web.EvaluatedAt }, web);
            Assert.NotNull(web.EvaluatedAt);
            Assert.Equal(ids.Host, (await directory.HostAsync(" WEB-1 ", Ct))!.ResourceId);
            Assert.Null(await directory.HostAsync("web-9", Ct));
            Assert.Null(await directory.HostAsync("", Ct));

            // Edges from the services asked for: the platform's own, and nothing for another tenant's service id.
            var edge = Assert.Single(await directory.DependenciesAsync([ids.Service], Ct));
            Assert.Equal((ids.Service, ids.Other, "observed", "service", "calls"), (edge.From, edge.To, edge.Basis, edge.ToKind, edge.Relation));
            Assert.Empty(await directory.DependenciesAsync([ids.ServiceOfOther], Ct));
            Assert.Empty(await directory.DependenciesAsync([], Ct));

            // Service health: the platform's snapshot for its service in its environment; another tenant's service (and an unknown one) has none, even when asked beside ours.
            var health = Assert.Single(await directory.ServiceHealthAsync([ids.Service, ids.ServiceOfOther, Guid.NewGuid()], Ct));
            Assert.Equal(new CoreServiceHealth(ids.Service, ids.Environment, "Unhealthy") { EvaluatedAt = health.EvaluatedAt }, health);
            Assert.NotNull(health.EvaluatedAt);
            Assert.Empty(await directory.ServiceHealthAsync([ids.ServiceOfOther], Ct));
            Assert.Empty(await directory.ServiceHealthAsync([], Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => directory.ServiceHealthAsync([.. Enumerable.Range(0, 501).Select(_ => Guid.NewGuid())], Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => directory.DependenciesAsync([.. Enumerable.Range(0, 501).Select(_ => Guid.NewGuid())], Ct));
        }

        [Fact]
        public async Task TelemetryScope_service_of_other_tenant_null()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var ids = await SeedAsync(database);
            await using var scope = host.App.Services.CreateAsyncScope();
            var scopes = scope.ServiceProvider.GetRequiredKeyedService<ITelemetryScopes>("capacity");
            var (from, to) = (DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow);

            Assert.NotNull(await scopes.ServiceAsync(ids.Service, null, from, to, 100, Ct));
            Assert.Null(await scopes.ServiceAsync(ids.ServiceOfOther, null, from, to, 100, Ct));
            Assert.Null(await scopes.ServiceAsync(Guid.NewGuid(), null, from, to, 100, Ct));
            // The window and the limit are bounded.
            await Assert.ThrowsAsync<ArgumentException>(() => scopes.ServiceAsync(ids.Service, null, to, from, 100, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => scopes.ServiceAsync(ids.Service, null, to.AddDays(-8), to, 100, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => scopes.ServiceAsync(ids.Service, null, from, to, 0, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => scopes.EnvironmentAsync(null, from, to, 100_001, Ct));
        }

        [Fact]
        public async Task TelemetryScope_refuses_sql_without_its_where_or_limit()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            await using var scope = host.App.Services.CreateAsyncScope();
            var scopes = scope.ServiceProvider.GetRequiredKeyedService<ITelemetryScopes>("capacity");
            var telemetry = await scopes.EnvironmentAsync("production", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, 100, Ct);
            var where = telemetry.Where("Timestamp");
            const string Limit = "LIMIT {limit:UInt32}";

            // Nothing is sent to ClickHouse for any of these: the text is refused first.
            async Task<string> RefusedAsync(string sql)
                => (await Assert.ThrowsAsync<ArgumentException>(() => telemetry.QueryAsync(sql, r => r.GetInt64(0), Ct))).Message;
            Assert.Contains("predicate", await RefusedAsync($"SELECT count() FROM otel.otel_traces {Limit}"));
            Assert.Contains("predicate", await RefusedAsync($"SELECT count() FROM otel.otel_traces WHERE JuiceTenant = 'x' {Limit}"));
            // The predicate of another column is not the one made for this: only the text this scope issued counts.
            Assert.Contains("predicate", await RefusedAsync($"SELECT count() FROM otel.otel_traces WHERE {telemetry.Where("TimeUnix")} {Limit}".Replace(telemetry.Where("TimeUnix"), where.Replace("Timestamp", "Other"))));
            Assert.Contains("{limit:UInt32}", await RefusedAsync($"SELECT count() FROM otel.otel_traces WHERE {where}"));
            // The code of the query is judged, not its comments or strings; an OR outside parentheses would widen the tenant predicate.
            Assert.Contains("comments", await RefusedAsync($"SELECT count() FROM otel.otel_traces WHERE {where} -- {Limit}\n{Limit}"));
            Assert.Contains("OR", await RefusedAsync($"SELECT count() FROM otel.otel_traces WHERE {where} OR 1 = 1 {Limit}"));
            // Types and columns are plain names.
            Assert.Throws<ArgumentException>(() => telemetry.Where("Timestamp; DROP TABLE x"));
            Assert.Throws<ArgumentException>(() => telemetry.Param("String}; --", "x"));
            Assert.Equal("{p1:String}", telemetry.Param("String", "x"));
            Assert.Equal("{p2:DateTime64(9)}", telemetry.Param("DateTime64(9)", DateTimeOffset.UtcNow));

            // A good one runs, through the workers' profile, over the tenant and window the core made.
            var rows = await telemetry.QueryAsync($"SELECT count() FROM otel.otel_traces WHERE {where} {Limit}", r => Convert.ToInt64(r.GetValue(0)), Ct);
            Assert.Single(rows);
        }

        [Fact]
        public void TelemetrySql_is_the_text_the_core_reads_capacity_with()
        {
            Assert.Equal(Juice.Observability.Signals.JuiceSignals.OutboxCreatedSpan, TelemetrySql.OutboxCreated);
            Assert.Equal(Juice.Observability.Signals.JuiceSignals.OutboxDeliveredSpan, TelemetrySql.OutboxDelivered);
            // The core's own capacity read takes its instance expression from TelemetrySql, not from a copy of the text: compared with the core's constant, never a literal.
            var core = typeof(TelemetryEndpoints).GetField("InstanceOfRow", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            Assert.Equal(TelemetrySql.InstanceOfRow, core.GetRawConstantValue());
            Assert.Contains("JuiceServiceInstance", TelemetrySql.InstanceOfRow);
        }

        /// <summary>
        /// The capacity DTO, once from the core's endpoint and once from a scope with the same queries run by a module: the same spans, the same samples, the same
        /// estimate (the module takes <see cref="CapacityEstimate"/>'s arithmetic as a package; the inputs are what the scope must make equal).
        /// </summary>
        [Fact]
        public async Task Capacity_via_scope_equals_base_capacity_dto()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var run = Guid.NewGuid().ToString("N")[..8];
            var service = $"m5-cap-{run}";
            var first = DateTimeOffset.UtcNow.AddMinutes(-12);
            first = new DateTimeOffset(first.Year, first.Month, first.Day, first.Hour, first.Minute, 0, TimeSpan.Zero);
            const int Minutes = 6;
            (string, string)[] resource = [("service.name", service), ("service.instance.id", "cap-1"), ("host.name", "cap-host"), ("deployment.environment.name", "production")];
            var spans = Enumerable.Range(0, Minutes).SelectMany(m => Otlp.Requests(3 + m, 0, first.AddMinutes(m).AddSeconds(10))).ToArray();
            await LocalStack.SendAsync("traces", Otlp.Traces(resource, spans));
            await LocalStack.WaitForSpansAsync(service, spans.Length);
            var discovery = new ServiceCollection().AddDbContext<PlatformDbContext>(o => PlatformDbContext.Configure(o, database.ConnectionString)).BuildServiceProvider();
            await new DiscoveryRunner(discovery.GetRequiredService<IServiceScopeFactory>(),
                new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader })),
                Options.Create(new DiscoveryOptions { Lag = TimeSpan.Zero, InitialLookback = TimeSpan.FromMinutes(30) }),
                Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }), TimeProvider.System,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DiscoveryRunner>.Instance).RunOnceAsync(Ct);
            Guid id;
            await using (var db = database.Context())
            {
                id = (await db.Services.SingleAsync(s => s.Name == service, Ct)).Id;
            }
            var (from, to) = (first, first.AddMinutes(Minutes));

            // The core's own answer.
            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            var window = $"from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";
            var expected = await JsonAsync(await Get(client, $"/api/v1/tenants/{tenant}/telemetry/capacity?serviceId={id}&{window}", token));

            // The module's: its own SQL over the scope's predicate, the core's fragments, and the same bucketing.
            await using var host = await ModuleTestHost.StartAsync(b => b.AddObservabilityModule<CapacityStub>(), database, false, With(M5.Off(CoreMovedFeatures.Capacity)));
            await using var scope = host.App.Services.CreateAsyncScope();
            var telemetry = (await scope.ServiceProvider.GetRequiredKeyedService<ITelemetryScopes>("capacity").ServiceAsync(id, null, from, to, 50_400, Ct))!;
            var step = telemetry.Param("UInt32", 60u);
            var rows = await telemetry.QueryAsync($"""
                SELECT {TelemetrySql.InstanceOfRow} AS instance, toStartOfInterval(Timestamp, toIntervalSecond({step})) AS b, countIf(SpanKind = 'Server'), countIf(SpanKind = 'Consumer'),
                       sumIf(Duration, SpanKind = 'Server') / 1e9, sumIf(Duration, SpanKind = 'Consumer') / 1e9
                FROM otel.otel_traces
                WHERE {telemetry.Where("Timestamp")} AND SpanKind IN ('Server', 'Consumer')
                GROUP BY instance, b ORDER BY b DESC
                {LimitClause}
                """, r => (Instance: r.GetString(0), At: ClickHouseTelemetrySource.Utc(r.GetValue(1)), Requests: Convert.ToDouble(r.GetValue(2)), Messages: Convert.ToDouble(r.GetValue(3)),
                    RequestSeconds: Convert.ToDouble(r.GetValue(4)), MessageSeconds: Convert.ToDouble(r.GetValue(5))), Ct);
            var samples = rows.Where(r => r.At >= from && r.At.AddSeconds(60) <= to)
                .Select(r => new CapacitySample(r.Instance, r.At, r.Requests / 60 + r.Messages / 60, r.RequestSeconds / 60 + r.MessageSeconds / 60, null, null, null, r.Messages / 60, r.MessageSeconds / 60)).ToList();
            var actual = JsonSerializer.SerializeToElement(CapacityEstimate.From(samples, 60, false, "spans", ["cap-host"], null) with { Outbox = null }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

            Assert.Equal(Minutes, samples.Count);
            // The whole DTO but the outbox (the Juice signal pack's read, which has queries of its own): field for field.
            var fields = expected.EnumerateObject().Where(p => p.Name != "outbox").ToList();
            Assert.NotEmpty(fields);
            Assert.All(fields, p => Assert.Equal(p.Value.ToString(), actual.GetProperty(p.Name).ToString()));
        }
    }
}
