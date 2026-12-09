using System.Net;
using System.Text.Json;
using Juice.Observability.Api;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Tests.Overview
{
    /// <summary>
    /// Overview 2.2 slice A: <c>GET /overview</c> (alerts per hour, open incidents, service uptime), the Admin menu group and the Platform entry.
    /// The aggregates are read through <see cref="OverviewEndpoints.ReadAsync"/> on a scratch database at a fixed time; access goes through the host.
    /// </summary>
    [Trait("Milestone", "overview-2.2")]
    public sealed class OverviewTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 30, 0, TimeSpan.Zero);
        private static readonly DateTimeOffset From = Now - OverviewEndpoints.UptimeWindow;

        // ─── seeding ──────────────────────────────────────────────────────────

        private sealed class Seed(PlatformDbContext db, Guid tenant) : IAsyncDisposable
        {
            public PlatformDbContext Db { get; } = db;
            public Guid Tenant { get; } = tenant;
            private Rule? _rule;
            private int _n;

            /// <summary>The provisioned tenant, or a new one named <paramref name="tenantKey"/>.</summary>
            public static async Task<Seed> OfAsync(ScratchDatabase database, string? tenantKey = null)
            {
                var db = database.Context();
                if (tenantKey is null)
                {
                    return new Seed(db, (await db.Tenants.SingleAsync(t => t.Key == LocalStack.TenantKey, Ct)).Id);
                }
                var other = new PlatformTenant { Key = tenantKey, DisplayName = tenantKey };
                db.Tenants.Add(other);
                await db.SaveChangesAsync(Ct);
                return new Seed(db, other.Id);
            }

            public Rule Rule => _rule ??= Add(new Rule { TenantId = Tenant, Key = "errors", Name = "Errors", Template = RuleTemplate.ErrorRate, Definition = "{}", DefinitionHash = "x", LoadedAt = Now });

            public T Add<T>(T entity) where T : class
            {
                Db.Add(entity);
                return entity;
            }

            public DeploymentEnvironment Environment(string key) => Add(new DeploymentEnvironment { TenantId = Tenant, Key = key, FirstSeen = Now, LastSeen = Now });

            public Service Service(string name, DateTimeOffset? retiredAt = null)
                => Add(new Service { TenantId = Tenant, Namespace = "shop", Name = name, FirstSeen = Now.AddDays(-60), LastSeen = Now, RetiredAt = retiredAt });

            public Alert Alert(DateTimeOffset? firedAt, AlertSeverity severity = AlertSeverity.Warning, AlertState state = AlertState.Firing, Guid? environmentId = null,
                Guid? serviceId = null, HealthSubject subjectType = HealthSubject.Service, Rule? rule = null)
            {
                var n = ++_n;
                return Add(new Alert
                {
                    TenantId = Tenant, RuleId = (rule ?? Rule).Id, DedupKey = $"errors|{n}", SubjectKey = $"service:shop/s{n}", SubjectType = subjectType, SubjectId = serviceId,
                    EnvironmentId = environmentId, Severity = severity, State = state, BreachStartedAt = firedAt ?? Now, FiredAt = firedAt,
                    ResolvedAt = state == AlertState.Resolved ? firedAt : null, LastEvaluatedAt = Now,
                });
            }

            public Incident Incident(DateTimeOffset createdAt, AlertSeverity severity = AlertSeverity.Warning, IncidentState state = IncidentState.Open, string? assignee = null,
                params Alert[] alerts)
            {
                var incident = Add(new Incident
                {
                    TenantId = Tenant, Title = $"incident {++_n}", Severity = severity, State = state, CreatedBy = "erin", CreatedAt = createdAt, UpdatedAt = createdAt,
                    AssigneeSubject = assignee is null ? null : "s-" + assignee, AssigneeName = assignee,
                });
                foreach (var alert in alerts)
                {
                    Link(incident, alert);
                }
                return incident;
            }

            public void Link(Incident incident, Alert alert, Guid? tenant = null)
                => Add(new IncidentAlert { TenantId = tenant ?? Tenant, IncidentId = incident.Id, AlertId = alert.Id, AddedBy = "erin", AddedAt = incident.CreatedAt });

            /// <summary>A (service, environment) health subject: its snapshot, and its transitions oldest first, the first with no from-state.</summary>
            public void Health(Service service, DeploymentEnvironment environment, params (HealthState State, DateTimeOffset At)[] transitions)
            {
                Add(new HealthSnapshot
                {
                    TenantId = Tenant, SubjectType = HealthSubject.Service, SubjectId = service.Id, EnvironmentId = environment.Id, PolicyVersion = "p1",
                    State = transitions.Length == 0 ? HealthState.Unknown : transitions[^1].State, EvaluatedAt = Now, EvidenceFrom = Now, EvidenceTo = Now, Since = Now,
                });
                HealthState? from = null;
                foreach (var (state, at) in transitions)
                {
                    Transition(service.Id, environment.Id, from, state, at);
                    from = state;
                }
            }

            public HealthTransition Transition(Guid serviceId, Guid environmentId, HealthState? from, HealthState to, DateTimeOffset at)
                => Add(new HealthTransition
                {
                    TenantId = Tenant, SubjectType = HealthSubject.Service, SubjectId = serviceId, EnvironmentId = environmentId, FromState = from, ToState = to,
                    PolicyVersion = "p1", EvaluatedAt = at, EvidenceFrom = at, EvidenceTo = at,
                });

            public Task SaveAsync() => Db.SaveChangesAsync(Ct);

            public Task<OverviewDto> ReadAsync(string? environment = null, DateTimeOffset? now = null)
                => OverviewEndpoints.ReadAsync(Db, Tenant, environment, now ?? Now, Ct);

            public ValueTask DisposeAsync() => Db.DisposeAsync();
        }

        private static async Task<(ScratchDatabase Database, Seed Seed)> StartAsync()
        {
            LocalStack.RequireAvailable();
            var database = await LocalStack.CreateDatabaseAsync();
            return (database, await Seed.OfAsync(database));
        }

        // ─── alerts per hour ──────────────────────────────────────────────────

        [Theory]
        [InlineData(10, 30, 0, 0)]
        [InlineData(10, 0, 0, 0)]
        [InlineData(10, 59, 59, 999)]
        public async Task Buckets_AreTwentyFour_OldestFirst_LastHoldsNow(int hour, int minute, int second, int millisecond)
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            var now = new DateTimeOffset(2026, 12, 9, hour, minute, second, millisecond, TimeSpan.Zero);
            var first = new DateTimeOffset(2026, 12, 8, 11, 0, 0, TimeSpan.Zero);
            seed.Alert(now);
            seed.Alert(first);
            seed.Alert(first.AddMilliseconds(-1));        // before the oldest bucket
            await seed.SaveAsync();

            var buckets = (await seed.ReadAsync(now: now)).AlertsPerHour;

            Assert.Equal(Enumerable.Range(0, 24).Select(i => first.AddHours(i)), buckets.Select(b => b.Hour));
            Assert.Equal((1, 1, 2), (buckets[0].Fired, buckets[23].Fired, buckets.Sum(b => b.Fired)));
        }

        [Fact]
        public async Task Buckets_CountFiredAt_IncludeResolvedAndSilenced_ExcludeNeverFired()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            var at = Now.AddHours(-2);
            seed.Alert(at, state: AlertState.Resolved);
            var silenced = seed.Alert(at);
            var silence = seed.Add(new Silence { TenantId = seed.Tenant, Comment = "deploy", AllAlerts = true, StartsAt = at, EndsAt = Now.AddHours(1), CreatedBy = "erin" });
            seed.Add(new AlertHold { TenantId = seed.Tenant, AlertId = silenced.Id, SilenceId = silence.Id, HeldAt = at });
            seed.Alert(null, state: AlertState.Pending);    // never fired
            await seed.SaveAsync();

            var buckets = (await seed.ReadAsync()).AlertsPerHour;

            Assert.Equal(2, buckets.Single(b => b.Hour == OverviewEndpoints.HourOf(at)).Fired);
            Assert.Equal(2, buckets.Sum(b => b.Fired));
        }

        [Fact]
        public async Task Buckets_CriticalIsSubsetOfFired()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            seed.Alert(Now, AlertSeverity.Critical);
            seed.Alert(Now, AlertSeverity.Critical, AlertState.Resolved);
            seed.Alert(Now, AlertSeverity.Warning);
            seed.Alert(Now, AlertSeverity.Info);
            await seed.SaveAsync();

            var last = (await seed.ReadAsync()).AlertsPerHour[^1];

            Assert.Equal((4, 2), (last.Fired, last.Critical));
        }

        // ─── environment ──────────────────────────────────────────────────────

        [Fact]
        public async Task Environment_KeyCaseInsensitive()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            var production = seed.Environment("production");
            var staging = seed.Environment("staging");
            seed.Alert(Now, environmentId: production.Id);
            seed.Alert(Now, environmentId: staging.Id);
            await seed.SaveAsync();

            Assert.Equal(1, (await seed.ReadAsync("PRODUCTION")).AlertsPerHour[^1].Fired);
            Assert.Equal(1, (await seed.ReadAsync("production")).AlertsPerHour[^1].Fired);
            Assert.Equal(2, (await seed.ReadAsync()).AlertsPerHour[^1].Fired);
        }

        [Theory]
        [InlineData(" production")]
        [InlineData("production/")]
        [InlineData("production\u0001")]
        public async Task Environment_Untrimmed_IsUnknown_EmptyResult(string key)
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            var production = seed.Environment("production");
            var service = seed.Service("orders");
            seed.Alert(Now, environmentId: production.Id);
            seed.Incident(Now.AddHours(-1));          // unlinked: counted for any known environment
            seed.Health(service, production, (HealthState.Healthy, From.AddDays(-1)));
            await seed.SaveAsync();

            var overview = await seed.ReadAsync(key);

            Assert.Equal(24, overview.AlertsPerHour.Count);
            Assert.All(overview.AlertsPerHour, b => Assert.Equal(0, b.Fired));
            Assert.Equal((0, 0), (overview.Incidents.Open, overview.Incidents.Items.Count));
            Assert.Equal((null, 0), (overview.Uptime.Ratio, overview.Uptime.Services));
            Assert.Equal(1, (await seed.ReadAsync("production")).Incidents.Open);
        }

        [Fact]
        public async Task Environment_ControlChar_IsUnknown()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            seed.Alert(Now, environmentId: seed.Environment("production").Id);
            await seed.SaveAsync();

            Assert.Equal(0, (await seed.ReadAsync("produc\ntion")).AlertsPerHour.Sum(b => b.Fired));
            Assert.Equal(0, (await seed.ReadAsync("production\0")).AlertsPerHour.Sum(b => b.Fired));
        }

        // ─── tenancy ──────────────────────────────────────────────────────────

        [Fact]
        public async Task OtherTenant_RowsNeverCounted()
        {
            var (database, a) = await StartAsync();
            await using var _ = database;
            await using var __ = a;
            await using var b = await Seed.OfAsync(database, "0193f0aa-0000-7000-8000-0000000000b2");
            var production = a.Environment("production");
            var orders = a.Service("orders");
            a.Health(orders, production, (HealthState.Healthy, From.AddDays(-1)));
            var incident = a.Incident(Now.AddHours(-1));
            var ruleOfA = a.Rule;
            await a.SaveAsync();

            var otherEnvironment = b.Environment("production");
            var otherService = b.Service("orders");
            var otherAlert = b.Alert(Now, AlertSeverity.Critical, serviceId: otherService.Id, environmentId: otherEnvironment.Id);
            b.Alert(Now, rule: ruleOfA);                                   // tenant B's alert on tenant A's rule
            b.Incident(Now.AddDays(-2), AlertSeverity.Critical, alerts: otherAlert);
            b.Health(otherService, otherEnvironment, (HealthState.Critical, From.AddDays(-1)));
            b.Transition(orders.Id, production.Id, HealthState.Healthy, HealthState.Critical, From.AddDays(1));   // B's row on A's subject
            var otherAlert2 = b.Alert(Now, serviceId: otherService.Id, environmentId: otherEnvironment.Id);
            b.Link(incident, otherAlert);                                  // B's link to A's incident
            await b.SaveAsync();
            a.Link(incident, otherAlert2);                                 // A's link to B's alert
            await a.SaveAsync();

            foreach (var environment in new[] { null, "production" })
            {
                var overview = await a.ReadAsync(environment);

                Assert.Equal(0, overview.AlertsPerHour.Sum(h => h.Fired));
                Assert.Equal(incident.Id, Assert.Single(overview.Incidents.Items).Id);
                Assert.Empty(overview.Incidents.Items[0].ServiceIds);
                Assert.Equal((1.0, 1), (overview.Uptime.Ratio, overview.Uptime.Services));
            }
        }

        // ─── incidents ────────────────────────────────────────────────────────

        [Fact]
        public async Task Incidents_OpenInvestigatingMitigated_NotResolved()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            foreach (var state in Enum.GetValues<IncidentState>())
            {
                seed.Incident(Now.AddHours(-1), state: state);
            }
            await seed.SaveAsync();

            var incidents = (await seed.ReadAsync()).Incidents;

            Assert.Equal((3, false), (incidents.Open, incidents.Truncated));
            Assert.Equal(["Investigating", "Mitigated", "Open"], incidents.Items.Select(i => i.State).Order());
        }

        [Fact]
        public async Task Incidents_SeverityThenOldest_CapTwenty_Truncated()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            var critical = seed.Incident(Now.AddMinutes(-1), AlertSeverity.Critical);
            var warnings = Enumerable.Range(1, 21).Select(i => seed.Incident(Now.AddHours(-i))).ToList();
            seed.Incident(Now.AddDays(-9), AlertSeverity.Info);          // the oldest: counted, not listed
            await seed.SaveAsync();

            var incidents = (await seed.ReadAsync()).Incidents;

            Assert.Equal((23, true, OverviewEndpoints.MaxIncidents), (incidents.Open, incidents.Truncated, incidents.Items.Count));
            Assert.Equal(critical.Id, incidents.Items[0].Id);
            Assert.Equal(warnings.OrderBy(w => w.CreatedAt).Take(19).Select(w => w.Id), incidents.Items.Skip(1).Select(i => i.Id));
        }

        [Fact]
        public async Task Incidents_ServiceIdsFromServiceAlertsOnly()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            var orders = seed.Service("orders");
            var host = Guid.CreateVersion7();
            seed.Incident(Now.AddHours(-1), alerts:
            [
                seed.Alert(Now, serviceId: orders.Id),
                seed.Alert(Now, serviceId: orders.Id),
                seed.Alert(Now, serviceId: host, subjectType: HealthSubject.Host),
                seed.Alert(Now, serviceId: null),
            ]);
            await seed.SaveAsync();

            Assert.Equal([orders.Id], Assert.Single((await seed.ReadAsync()).Incidents.Items).ServiceIds);
        }

        [Fact]
        public async Task Incidents_EnvironmentFilter_LinkedOrUnlinked()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            var production = seed.Environment("production");
            var staging = seed.Environment("staging");
            var inProduction = seed.Incident(Now.AddHours(-3), alerts: [seed.Alert(Now, environmentId: staging.Id), seed.Alert(Now, environmentId: production.Id)]);
            seed.Incident(Now.AddHours(-2), alerts: seed.Alert(Now, environmentId: staging.Id));
            var unlinked = seed.Incident(Now.AddHours(-1));
            await seed.SaveAsync();

            Assert.Equal([inProduction.Id, unlinked.Id], (await seed.ReadAsync("production")).Incidents.Items.Select(i => i.Id));
            Assert.Equal(3, (await seed.ReadAsync()).Incidents.Open);
        }

        [Fact]
        public async Task Incidents_AssigneeNameOrNull()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            seed.Incident(Now.AddHours(-2), assignee: "Minh");
            seed.Incident(Now.AddHours(-1));
            await seed.SaveAsync();

            Assert.Equal(["Minh", null], (await seed.ReadAsync()).Incidents.Items.Select(i => i.AssigneeName));
        }

        // ─── uptime ───────────────────────────────────────────────────────────

        private const double Day = 86400;

        [Fact]
        public async Task Uptime_SeedStateBeforeWindowCounts()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            var production = seed.Environment("production");
            seed.Health(seed.Service("orders"), production, (HealthState.Critical, From.AddDays(-40)), (HealthState.Healthy, From.AddDays(-5)));
            seed.Health(seed.Service("payments"), production, (HealthState.Critical, From.AddDays(-1)), (HealthState.Healthy, From.AddDays(10)));
            await seed.SaveAsync();

            var uptime = (await seed.ReadAsync()).Uptime;

            Assert.Equal((From, Now, 2), (uptime.From, uptime.To, uptime.Services));
            Assert.Equal(60 * Day, uptime.KnownSeconds, 3);
            Assert.Equal(50.0 / 60, uptime.Ratio!.Value, 9);
        }

        [Fact]
        public async Task Uptime_DegradedUp_OfflineDown_UnknownExcluded()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            seed.Health(seed.Service("orders"), seed.Environment("production"),
                (HealthState.Degraded, From.AddHours(-1)), (HealthState.Offline, From.AddDays(10)), (HealthState.Unknown, From.AddDays(20)));
            await seed.SaveAsync();

            var uptime = (await seed.ReadAsync()).Uptime;

            Assert.Equal(20 * Day, uptime.KnownSeconds, 3);
            Assert.Equal(0.5, uptime.Ratio!.Value, 9);
        }

        [Fact]
        public async Task Uptime_TransitionExactlyAtFrom()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            seed.Health(seed.Service("orders"), seed.Environment("production"), (HealthState.Critical, From.AddDays(-1)), (HealthState.Healthy, From));
            await seed.SaveAsync();

            var uptime = (await seed.ReadAsync()).Uptime;

            Assert.Equal((1.0, 30 * Day), (uptime.Ratio, uptime.KnownSeconds));
        }

        [Fact]
        public async Task Uptime_UnderOneHourKnown_RatioNull()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            seed.Health(seed.Service("orders"), seed.Environment("production"), (HealthState.Healthy, Now.AddMinutes(-60).AddMilliseconds(1)));
            await seed.SaveAsync();

            var uptime = (await seed.ReadAsync()).Uptime;
            Assert.Equal((null, 1), (uptime.Ratio, uptime.Services));
            Assert.Equal(1.0, (await seed.ReadAsync(now: Now.AddMilliseconds(1))).Uptime.Ratio);    // exactly an hour
        }

        [Fact]
        public async Task Uptime_RetiredServiceExcluded()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            var production = seed.Environment("production");
            seed.Health(seed.Service("orders"), production, (HealthState.Healthy, From.AddDays(-1)));
            seed.Health(seed.Service("legacy", retiredAt: Now.AddDays(-2)), production, (HealthState.Offline, From.AddDays(-1)));
            await seed.SaveAsync();

            var uptime = (await seed.ReadAsync()).Uptime;

            Assert.Equal((1.0, 1), (uptime.Ratio, uptime.Services));
        }

        [Fact]
        public async Task Uptime_FirstTransitionWithNullFromState()
        {
            var (database, seed) = await StartAsync();
            await using var _ = database;
            await using var __ = seed;
            var orders = seed.Service("orders");
            var production = seed.Environment("production");
            seed.Health(orders, production, (HealthState.Unhealthy, From.AddDays(15)), (HealthState.Healthy, From.AddDays(20)));
            await seed.SaveAsync();
            Assert.Null((await seed.Db.HealthTransitions.OrderBy(t => t.EvaluatedAt).FirstAsync(Ct)).FromState);

            var uptime = (await seed.ReadAsync()).Uptime;

            // The 15 days before the first transition are not known time.
            Assert.Equal(15 * Day, uptime.KnownSeconds, 3);
            Assert.Equal(10.0 / 15, uptime.Ratio!.Value, 9);
        }

        // ─── through the host ─────────────────────────────────────────────────

        private static string Path(Guid tenant, string query = "") => $"/api/v1/tenants/{tenant}/overview{query}";

        [Fact]
        public async Task Environment_63Chars_Ok_64Chars_400()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(database: database);
            using var client = host.As("viewer");

            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Path(host.TenantId, "?environment=" + new string('a', 63)), Ct)).StatusCode);
            using var refused = await client.GetAsync(Path(host.TenantId, "?environment=" + new string('a', 64)), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("application/problem+json", refused.Content.Headers.ContentType?.MediaType);
        }

        [Fact]
        public async Task CallerOfTenantB_OnTenantA_Is403()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(database: database);
            await using (var b = await Seed.OfAsync(database, "0193f0aa-0000-7000-8000-0000000000b2"))
            {
                using var callerOfB = host.As("admin", tenant: "0193f0aa-0000-7000-8000-0000000000b2");
                Assert.Equal(HttpStatusCode.OK, (await callerOfB.GetAsync(Path(b.Tenant), Ct)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await callerOfB.GetAsync(Path(host.TenantId), Ct)).StatusCode);
            }
            Assert.Equal(HttpStatusCode.OK, (await host.As("viewer").GetAsync(Path(host.TenantId), Ct)).StatusCode);
        }

        [Fact]
        public async Task NoToken_401()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(database: database);

            Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync(Path(host.TenantId), Ct)).StatusCode);
        }

        [Fact]
        public async Task ConcurrentTransitionInserts_DuringReads_All200()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(database: database);
            Service orders;
            DeploymentEnvironment production;
            await using (var seed = await Seed.OfAsync(database))
            {
                production = seed.Environment("production");
                orders = seed.Service("orders");
                seed.Health(orders, production, (HealthState.Healthy, DateTimeOffset.UtcNow.AddDays(-3)));
                await seed.SaveAsync();
            }
            using var client = host.As("viewer");
            using var stop = new CancellationTokenSource();

            var writer = Task.Run(async () =>
            {
                await using var seed = await Seed.OfAsync(database);
                var state = HealthState.Healthy;
                while (!stop.IsCancellationRequested)
                {
                    var next = state == HealthState.Healthy ? HealthState.Degraded : HealthState.Healthy;
                    seed.Transition(orders.Id, production.Id, state, next, DateTimeOffset.UtcNow);
                    await seed.SaveAsync();
                    state = next;
                }
            }, Ct);
            var reads = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => client.GetAsync(Path(host.TenantId, i % 2 == 0 ? "" : "?environment=production"), Ct)));
            await stop.CancelAsync();
            await writer;

            Assert.All(reads, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            foreach (var r in reads)
            {
                r.Dispose();
            }
        }

        [Fact]
        public async Task Stack_FiredAlertLandsInCurrentHourBucket()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(database: database);
            var firedAt = DateTimeOffset.UtcNow;
            await using (var seed = await Seed.OfAsync(database))
            {
                seed.Alert(firedAt, AlertSeverity.Critical);
                await seed.SaveAsync();
            }

            using var response = await host.As("viewer").GetAsync(Path(host.TenantId), Ct);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));

            var buckets = json.RootElement.GetProperty("alertsPerHour").EnumerateArray().ToList();
            var at = json.RootElement.GetProperty("at").GetDateTimeOffset();
            Assert.Equal(OverviewEndpoints.HourOf(at), buckets[^1].GetProperty("hour").GetDateTimeOffset());
            var hour = Assert.Single(buckets, b => b.GetProperty("fired").GetInt32() > 0);
            Assert.Equal((OverviewEndpoints.HourOf(firedAt), 1, 1), (hour.GetProperty("hour").GetDateTimeOffset(), hour.GetProperty("fired").GetInt32(), hour.GetProperty("critical").GetInt32()));
        }

        // ─── no database ──────────────────────────────────────────────────────

        [Fact]
        public void Endpoint_DeclaresPolicy()
        {
            var app = CoreHost.Build();
            Assert.Contains("GET /api/v1/tenants/{tenantId:guid}/overview | platform.read | -", CoreHost.Routes(app));
            Assert.Contains("overview", CoreHost.TenantRootSegments(app));
        }

        [Fact]
        public async Task PostgresDown_Returns503Problem()
        {
            var options = new DbContextOptionsBuilder<PlatformDbContext>();
            PlatformDbContext.Configure(options, "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1");
            await using var db = new PlatformDbContext(options.Options);

            foreach (var environment in new[] { null, "production" })
            {
                var result = await OverviewEndpoints.GetOverviewAsync(Guid.CreateVersion7(), environment, db, TimeProvider.System, Ct);
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsType<ProblemHttpResult>(result).StatusCode);
            }
        }

        [Fact]
        public async Task Manifest_AdminGroupServed_PlatformEntryOperateOnly()
        {
            await using var host = await ModuleTestHost.StartAsync();
            using var client = host.As("viewer", tenant: null);
            using var json = JsonDocument.Parse(await client.GetStringAsync("/api/v1/modules", Ct));

            var core = json.RootElement.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == "core").GetProperty("console");
            Assert.Contains(core.GetProperty("routes").EnumerateArray(), r => r.GetProperty("path").GetString() == "platform");
            var platform = core.GetProperty("menu").EnumerateArray().Single(e => e.GetProperty("key").GetString() == "platform");
            Assert.Equal(("Platform", "platform", "monitor_heart", 400, "admin", "platform.operate"),
                (platform.GetProperty("label").GetString(), platform.GetProperty("route").GetString(), platform.GetProperty("icon").GetString(), platform.GetProperty("order").GetInt32(),
                    platform.GetProperty("group").GetString(), platform.GetProperty("policy").GetString()));
            // The only core entry with a policy: everything else stays visible to viewers.
            Assert.Single(core.GetProperty("menu").EnumerateArray(), e => e.GetProperty("policy").ValueKind != JsonValueKind.Null);
        }

        [Fact]
        public void ExternalModule_GroupAdmin_Accepted()
        {
            var builder = CoreHost.CreateBuilder();
            builder.Services.AddJuiceObservability(builder.Configuration);
            builder.AddObservabilityModule<AdminEntryModule>();
        }

        [Fact]
        public void ExternalModule_RoutePlatform_Refused_Reserved()
        {
            var builder = CoreHost.CreateBuilder();
            builder.Services.AddJuiceObservability(builder.Configuration);
            Assert.Contains("a core page uses", Assert.Throws<ModuleCompositionException>(() => builder.AddObservabilityModule<PlatformRouteModule>()).Message);
        }

        private abstract class ManifestModule(string name, string route, string? group) : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new(name, name, "1.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module)
                => module.SetConsoleManifest(new ConsoleManifest($"@juice-js/observability-{name}", [new ConsoleRoute(route, null)],
                    [new ConsoleMenuEntry("things", "Things", route, null, null, 1) { Group = group }]));
        }

        private sealed class AdminEntryModule() : ManifestModule("overview-admin", "admin-things", ConsoleMenuGroups.Admin);
        private sealed class PlatformRouteModule() : ManifestModule("overview-platform", "platform/x", null);
    }
}
