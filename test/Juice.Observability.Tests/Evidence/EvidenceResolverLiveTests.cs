using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Juice.Observability.Api.Evidence;
using Juice.Observability.Api.Releases;
using Juice.Observability.Api.Retention;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.EvidenceContributors
{
    /// <summary>
    /// Phase 3a A on the local stack (PostgreSQL): the resolver and the endpoint against real rows, in one tenant and across two. To run when the stack is free.
    /// </summary>
    [Trait("Milestone", "P3a-A")]
    public sealed partial class EvidenceResolverLiveTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class FixedMetricRetention(int? days) : IMetricRetention
        {
            public Task<int?> GaugeDaysAsync(CancellationToken ct) => Task.FromResult(days);
        }

        private sealed class Clock(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
        }

        private sealed record Seed(Guid Tenant, Guid OtherTenant, Dictionary<string, Guid> Mine, Dictionary<string, Guid> Theirs, Guid Service, Guid OtherService);

        private static async Task<Seed> SeedAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            var tenant = (await db.Tenants.SingleAsync(Ct)).Id;
            var other = new PlatformTenant { Key = $"other-{Guid.NewGuid():N}", DisplayName = "Other" };
            db.Tenants.Add(other);
            var now = DateTimeOffset.UtcNow;
            var ids = new Dictionary<Guid, Dictionary<string, Guid>>();
            var services = new Dictionary<Guid, Guid>();
            foreach (var t in new[] { tenant, other.Id })
            {
                var service = new Service { TenantId = t, Namespace = "shop", Name = "orders", FirstSeen = now, LastSeen = now };
                var rule = new Rule { TenantId = t, Key = "r", Name = "R", Template = RuleTemplate.ErrorRate, Severity = AlertSeverity.Critical, Definition = "{}", DefinitionHash = "h", LoadedAt = now };
                var alert = new Alert { TenantId = t, RuleId = rule.Id, DedupKey = "r|s", SubjectKey = "service:shop/orders@production", SubjectType = HealthSubject.Service, Severity = AlertSeverity.Critical, State = AlertState.Firing, BreachStartedAt = now, LastEvaluatedAt = now };
                var change = new ChangeEvent { TenantId = t, Kind = ChangeKind.Deployment, Source = "pipeline", Summary = "Deployed orders", ServiceId = service.Id, Environment = "production", FromVersion = "1", ToVersion = "2", OccurredAt = now, RecordedAt = now };
                var incident = new Incident { TenantId = t, Title = "Orders down", Severity = AlertSeverity.Critical, State = IncidentState.Open, CreatedBy = "x", CreatedAt = now, UpdatedAt = now };
                var transition = new HealthTransition { TenantId = t, SubjectType = HealthSubject.Service, SubjectId = service.Id, FromState = HealthState.Healthy, ToState = HealthState.Critical, ReasonCodes = ["errors"], PolicyVersion = "1", EvaluatedAt = now, EvidenceFrom = now, EvidenceTo = now };
                db.AddRange(service, rule, alert, change, incident, transition);
                services[t] = service.Id;
                ids[t] = new Dictionary<string, Guid> { ["alert"] = alert.Id, ["change"] = change.Id, ["incident"] = incident.Id, ["health-transition"] = transition.Id, ["release"] = change.Id };
            }
            await db.SaveChangesAsync(Ct);
            return new Seed(tenant, other.Id, ids[tenant], ids[other.Id], services[tenant], services[other.Id]);
        }

        private static EvidenceResolver Resolver(PlatformDbContext db, int? metricDays = null, bool retention = false, DateTimeOffset? now = null)
        {
            var clock = new Clock(now ?? DateTimeOffset.UtcNow);
            return new EvidenceResolver(db, new ReleaseReader(db, clock), new FixedMetricRetention(metricDays),
                Options.Create(new RetentionOptions { Enabled = retention, IncidentsDays = 30 }), clock);
        }

        [Fact]
        public async Task Resolve_same_record_across_requests_and_restart()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var seed = await SeedAsync(database);
            var refs = seed.Mine.Select(m => EvidenceRef.Of(m.Key, m.Value)).ToList();

            await using var first = database.Context();
            var one = await Resolver(first).ResolveAsync(seed.Tenant, refs, Ct);
            await using var second = database.Context();
            var two = await Resolver(second).ResolveAsync(seed.Tenant, refs, Ct);

            Assert.All(refs, r => Assert.Equal(EvidenceResolution.Found, one[r].State));
            Assert.All(refs, r => Assert.Equal(one[r].Record, two[r].Record));
            Assert.Equal(["alert", "change", "health-transition", "incident", "release"], one.Values.Select(v => v.Record!.Kind).Order());
        }

        [Fact]
        public async Task Foreign_tenant_ref_is_404_same_as_unknown_through_the_resolver()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var seed = await SeedAsync(database);
            await using var db = database.Context();

            foreach (var (kind, id) in seed.Theirs)
            {
                var foreign = EvidenceRef.Of(kind, id);
                var unknown = EvidenceRef.Of(kind, Guid.CreateVersion7());
                var result = await Resolver(db).ResolveAsync(seed.Tenant, [foreign, unknown], Ct);
                Assert.Equal(EvidenceResolution.NotFound, result[foreign].State);
                Assert.Equal(EvidenceResolution.NotFound, result[unknown].State);
                Assert.Null(result[foreign].Record);
            }
        }

        [Fact]
        public async Task Foreign_tenant_ref_is_404_same_body_as_unknown()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(database: database, hostedServices: true);
            var seed = await SeedAsync(database);
            using var client = host.As("viewer");

            foreach (var (kind, id) in seed.Theirs)
            {
                var foreign = await client.GetAsync($"/api/v1/tenants/{seed.Tenant}/evidence/{kind}/{id}", Ct);
                var unknown = await client.GetAsync($"/api/v1/tenants/{seed.Tenant}/evidence/{kind}/{Guid.CreateVersion7()}", Ct);
                Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), (foreign.StatusCode, unknown.StatusCode));
                Assert.Equal(Normalize(await foreign.Content.ReadAsStringAsync(Ct)), Normalize(await unknown.Content.ReadAsStringAsync(Ct)));
            }
            // A foreign subject's window is as unknown as any other subject's.
            var window = EvidenceRef.MetricWindow("m", seed.OtherService, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, 60);
            var foreignWindow = await client.GetAsync($"/api/v1/tenants/{seed.Tenant}/evidence/metric-window/{Uri.EscapeDataString(window.Id)}", Ct);
            Assert.Equal(HttpStatusCode.NotFound, foreignWindow.StatusCode);
        }

        [Fact]
        public async Task Endpoint_answers_canonical_id_and_refuses_non_canonical_spellings()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(database: database, hostedServices: true);
            var seed = await SeedAsync(database);
            using var client = host.As("viewer");
            var id = seed.Mine["alert"].ToString("D");
            var url = $"/api/v1/tenants/{seed.Tenant}/evidence";

            var upper = await client.GetAsync($"{url}/alert/{id.ToUpperInvariant()}", Ct);
            Assert.Equal(HttpStatusCode.OK, upper.StatusCode);
            using (var body = JsonDocument.Parse(await upper.Content.ReadAsStringAsync(Ct)))
            {
                Assert.Equal((id, "alert"), (body.RootElement.GetProperty("id").GetString(), body.RootElement.GetProperty("kind").GetString()));
            }
            // A NUL never reaches the endpoint (the test server refuses it while decoding the path, Kestrel answers 400); the canonicalizer's refusal of it is in EvidenceRefTests.
            foreach (var bad in new[] { $"{url}/ALERT/{id}", $"{url}/alert/{id}/", $"{url}/al%01ert/{id}" })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(bad, Ct)).StatusCode);
            }

            var now = DateTimeOffset.UtcNow;
            var window = EvidenceRef.MetricWindow("db.client/op:duration", seed.Service, now.AddHours(-1), now, 60);
            var piped = await client.GetAsync($"{url}/metric-window/{window.Id}", Ct);
            var encoded = await client.GetAsync($"{url}/metric-window/{window.Id.Replace("|", "%7C")}", Ct);
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (piped.StatusCode, encoded.StatusCode));
            Assert.Equal(await piped.Content.ReadAsStringAsync(Ct), await encoded.Content.ReadAsStringAsync(Ct));
            // (A trailing slash is not here: routing normalises it for a read. The writer refuses it as a non-canonical ref, see AssessmentProducerTests.)
            // Spellings the canonical form never has: an offset for Z, and a fraction of a second (it has whole seconds, whatever the clock reads).
            foreach (var bad in new[] { window.Id.Replace("Z|", "+00:00|"), window.Id.Replace("Z|", ".5Z|") })
            {
                Assert.NotEqual(window.Id, bad);
                Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{url}/metric-window/{bad}", Ct)).StatusCode);
            }
        }

        [Fact]
        public async Task Purged_incident_is_410()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var seed = await SeedAsync(database);
            await using var db = database.Context();
            // A resolved incident past Retention:IncidentsDays, then a real retention pass (as the hosted worker runs it).
            var old = DateTimeOffset.UtcNow.AddDays(-60);
            var purged = new Incident { Id = Guid.CreateVersion7(old), TenantId = seed.Tenant, Title = "Old", Severity = AlertSeverity.Info, State = IncidentState.Resolved, CreatedBy = "x", CreatedAt = old, UpdatedAt = old, ResolvedAt = old };
            db.Incidents.Add(purged);
            await db.SaveChangesAsync(Ct);
            var options = Options.Create(new RetentionOptions { Enabled = true, IncidentsDays = 30, Batch = 50, MaxBatchesPerPass = 20 });
            await new RetentionPurger(db, options, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<RetentionPurger>.Instance, null).PurgeAsync(Ct);

            var gone = EvidenceRef.Of("incident", purged.Id);
            Assert.Equal(EvidenceResolution.Gone, (await Resolver(db, retention: true).ResolveAsync(seed.Tenant, [gone], Ct))[gone].State);
        }

        [Fact]
        public async Task Old_unknown_id_is_410_only_when_retention_enabled()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var seed = await SeedAsync(database);
            await using var db = database.Context();
            var oldIncident = EvidenceRef.Of("incident", Guid.CreateVersion7(DateTimeOffset.UtcNow.AddDays(-60)));
            var freshIncident = EvidenceRef.Of("incident", Guid.CreateVersion7());
            var oldAlert = EvidenceRef.Of("alert", Guid.CreateVersion7(DateTimeOffset.UtcNow.AddDays(-60)));

            var on = await Resolver(db, retention: true).ResolveAsync(seed.Tenant, [oldIncident, freshIncident, oldAlert], Ct);
            var off = await Resolver(db, retention: false).ResolveAsync(seed.Tenant, [oldIncident], Ct);

            Assert.Equal((EvidenceResolution.Gone, EvidenceResolution.NotFound, EvidenceResolution.NotFound), (on[oldIncident].State, on[freshIncident].State, on[oldAlert].State));
            Assert.Equal(EvidenceResolution.NotFound, off[oldIncident].State);
        }

        [Fact]
        public async Task Metric_window_past_ttl_is_410_and_a_foreign_subject_is_404()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var seed = await SeedAsync(database);
            await using var db = database.Context();
            var now = DateTimeOffset.UtcNow;
            var old = EvidenceRef.MetricWindow("m", seed.Service, now.AddDays(-20), now.AddDays(-19), 60);
            var recent = EvidenceRef.MetricWindow("m", seed.Service, now.AddHours(-2), now.AddHours(-1), 60);
            var foreign = EvidenceRef.MetricWindow("m", seed.OtherService, now.AddHours(-2), now.AddHours(-1), 60);

            var known = await Resolver(db, metricDays: 14).ResolveAsync(seed.Tenant, [old, recent, foreign], Ct);
            var unknownTtl = await Resolver(db, metricDays: null).ResolveAsync(seed.Tenant, [old], Ct);

            Assert.Equal((EvidenceResolution.Gone, EvidenceResolution.Found, EvidenceResolution.NotFound), (known[old].State, known[recent].State, known[foreign].State));
            Assert.Equal(EvidenceResolution.Found, unknownTtl[old].State);
        }

        private static string Normalize(string problem) => IdentityFields().Replace(problem, "");

        [GeneratedRegex("\"(traceId|correlationId)\":\"[^\"]*\"")]
        private static partial Regex IdentityFields();
    }
}
