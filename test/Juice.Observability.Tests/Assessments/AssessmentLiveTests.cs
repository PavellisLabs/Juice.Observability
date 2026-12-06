using System.Net;
using System.Text.Json;
using Juice.Observability.Api.Assessments;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using ApiFactory = Juice.Observability.Tests.ApiTests.ApiFactory;

namespace Juice.Observability.Tests.Assessments
{
    /// <summary>The assessment store and its HTTP surface on the local stack (3a slice B): upsert, per-claim confirmation under If-Match and a row lock, isolation and the migration.</summary>
    [Trait("Milestone", "3a-B")]
    public sealed class AssessmentLiveTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly AssessmentProducerBinding Binding = new("pro-changes", "pro-changes.changes", "rule", typeof(ChangesProducer));

        private static AssessmentWriter<ChangesProducer> Writer(ScratchDatabase database, PlatformDbContext db) => new(Binding, new AssessmentStore(db, TimeProvider.System), new FakeResolver());

        private static async Task<Guid> IncidentAsync(ScratchDatabase database, Guid tenant)
        {
            await using var db = database.Context();
            var incident = new Incident { TenantId = tenant, Title = "incident", Severity = AlertSeverity.Critical, State = IncidentState.Open, CreatedBy = "test", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            db.Incidents.Add(incident);
            await db.SaveChangesAsync(Ct);
            return incident.Id;
        }

        private static AssessmentClaim Claim(ClaimKind kind, string text) => new(kind, text, [EvidenceRef.Of("alert", Guid.CreateVersion7())], 0.5, null);

        private static Assessment Make(Guid subject, string finding = "Latency is up", string key = "latency")
            => new(key, Binding.Producer, "rule", "1.0", EvidenceTarget.Incident, subject, DateTimeOffset.UtcNow, finding, null, "medium", "Two signals agree",
                [Claim(ClaimKind.Observed, "p95 doubled"), Claim(ClaimKind.Hypothesis, "The deploy did it")], [Claim(ClaimKind.Recommended, "Roll back")], ["Check p95"]);

        private static async Task<AssessmentWriteResult> WriteAsync(ScratchDatabase database, Guid tenant, Assessment assessment)
        {
            await using var db = database.Context();
            return await Writer(database, db).WriteAsync(tenant, assessment, Ct);
        }

        private static async Task<AssessmentRecord> RowAsync(ScratchDatabase database, Guid tenant, string key = "latency")
        {
            await using var db = database.Context();
            return await db.Assessments.AsNoTracking().SingleAsync(a => a.TenantId == tenant && a.Key == key, Ct);
        }

        private static string Confirm(Guid tenant, Guid id, int index) => $"/api/v1/tenants/{tenant}/assessments/{id}/claims/{index}/confirm";

        [Fact]
        public async Task Rewrite_same_key_updates_in_place_and_bumps_versionAsync()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = (await database.Context().Tenants.SingleAsync(Ct)).Id;
            var subject = await IncidentAsync(database, tenant);

            Assert.Equal(AssessmentWriteStatus.Stored, (await WriteAsync(database, tenant, Make(subject))).Status);
            var first = await RowAsync(database, tenant);
            Assert.Equal(1, first.Version);
            await WriteAsync(database, tenant, Make(subject, "Latency is higher"));
            var second = await RowAsync(database, tenant);
            Assert.Equal((first.Id, 2, "Latency is higher"), (second.Id, second.Version, second.Finding));
            await using var db = database.Context();
            Assert.Equal(1, await db.Assessments.CountAsync(Ct));
        }

        [Fact]
        public async Task Concurrent_writes_same_key_one_rowAsync()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = (await database.Context().Tenants.SingleAsync(Ct)).Id;
            var subject = await IncidentAsync(database, tenant);

            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => WriteAsync(database, tenant, Make(subject, $"Latency {i}"))));
            Assert.All(results, r => Assert.Equal(AssessmentWriteStatus.Stored, r.Status));
            await using var db = database.Context();
            Assert.Equal(1, await db.Assessments.CountAsync(Ct));
            Assert.Equal(8, (await RowAsync(database, tenant)).Version);
        }

        [Fact]
        public async Task Each_producer_kind_round_trips_through_the_apiAsync()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var (viewer, _, _, tenant) = await Caller.AllAsync(client, database);
            var subject = await IncidentAsync(database, tenant);
            await WriteAsync(database, tenant, Make(subject) with { Finding = "<b>bold</b> & \"quoted\"" });

            var list = await Caller.JsonAsync(await viewer.GetAsync($"/api/v1/tenants/{tenant}/assessments?target=incident&subjectId={subject}"));
            var item = Assert.Single(list.GetProperty("items").EnumerateArray());
            Assert.Equal("<b>bold</b> & \"quoted\"", item.GetProperty("finding").GetString());
            Assert.Equal(["observed", "hypothesis"], item.GetProperty("claims").EnumerateArray().Select(c => c.GetProperty("kind").GetString()!));
            var detail = await viewer.GetAsync($"/api/v1/tenants/{tenant}/assessments/{item.GetProperty("id").GetGuid()}");
            Assert.Equal("\"1\"", detail.Headers.ETag?.Tag);
        }

        [Fact]
        public async Task Confirm_needs_If_Match_operate_and_is_audited_and_idempotentAsync()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var (viewer, @operator, _, tenant) = await Caller.AllAsync(client, database);
            var subject = await IncidentAsync(database, tenant);
            await WriteAsync(database, tenant, Make(subject));
            var id = (await RowAsync(database, tenant)).Id;
            var path = Confirm(tenant, id, 1);
            Task<HttpResponseMessage> Post(Caller who, string? ifMatch, int index = 1, string? key = null)
                => who.SendAsync(HttpMethod.Post, Confirm(tenant, id, index), ifMatch: ifMatch, key: key);

            Assert.Equal(HttpStatusCode.Forbidden, (await Post(viewer, "1")).StatusCode);
            Assert.Equal((HttpStatusCode)428, (await Post(@operator, null)).StatusCode);
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await Post(@operator, "7")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(@operator, "1", index: 0)).StatusCode);       // Observed
            Assert.Equal(HttpStatusCode.NotFound, (await Post(@operator, "1", index: 9)).StatusCode);

            var ok = await Post(@operator, "1", key: "confirm-1");
            var body = await Caller.JsonAsync(ok);
            Assert.Equal("\"2\"", ok.Headers.ETag?.Tag);
            var claims = body.GetProperty("claims").EnumerateArray().ToList();
            Assert.Equal(["confirmed", "observed"], claims.Select(c => c.GetProperty("kind").GetString()!));
            Assert.Equal(("erin", "hypothesis"), (claims[0].GetProperty("confirmedBy").GetString(), claims[0].GetProperty("from").GetString()));

            // The same key again returns the first answer; the stale ETag after a reorder is 412, and the confirmed index with the new one is 200 and changes nothing.
            Assert.Equal("true", (await Post(@operator, "1", key: "confirm-1")).Headers.GetValues("Idempotency-Replayed").Single());
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await Post(@operator, "1")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Post(@operator, "2", index: 0)).StatusCode);
            Assert.Equal(2, (await RowAsync(database, tenant)).Version);

            await using var db = database.Context();
            var audits = await db.AuditRecords.AsNoTracking().Where(a => a.Operation == "assessments.confirm").Select(a => a.Outcome).ToListAsync(Ct);
            Assert.Contains(AuditOutcome.Succeeded, audits);
            Assert.Contains(AuditOutcome.Denied, audits);
            Assert.Contains(AuditOutcome.Failed, audits);
        }

        [Fact]
        public async Task Confirmed_claim_survives_rewrite_and_an_equal_claim_is_not_duplicatedAsync()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var (_, @operator, _, tenant) = await Caller.AllAsync(client, database);
            var subject = await IncidentAsync(database, tenant);
            var original = Make(subject);
            await WriteAsync(database, tenant, original);
            var id = (await RowAsync(database, tenant)).Id;
            Assert.Equal(HttpStatusCode.OK, (await @operator.SendAsync(HttpMethod.Post, Confirm(tenant, id, 1), ifMatch: "1")).StatusCode);

            // The producer rewrites with the same hypothesis (same text and refs) and a new finding: the confirmation stays, and the claim is served once.
            await WriteAsync(database, tenant, original with { Finding = "Latency is much higher" });
            var served = await Caller.JsonAsync(await @operator.GetAsync($"/api/v1/tenants/{tenant}/assessments/{id}"));
            Assert.Equal(("Latency is much higher", 3), (served.GetProperty("finding").GetString(), served.GetProperty("version").GetInt32()));
            Assert.Equal(["confirmed", "observed"], served.GetProperty("claims").EnumerateArray().Select(c => c.GetProperty("kind").GetString()!));
            Assert.Equal("erin", served.GetProperty("claims")[0].GetProperty("confirmedBy").GetString());
        }

        [Fact]
        public async Task Concurrent_confirm_and_rewrite_both_keptAsync()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var (_, @operator, _, tenant) = await Caller.AllAsync(client, database);
            var subject = await IncidentAsync(database, tenant);
            var original = Make(subject);
            await WriteAsync(database, tenant, original);
            var id = (await RowAsync(database, tenant)).Id;

            var confirm = @operator.SendAsync(HttpMethod.Post, Confirm(tenant, id, 1), ifMatch: "1");
            var rewrite = WriteAsync(database, tenant, original with { Finding = "Rewritten" });
            await Task.WhenAll(confirm, rewrite);
            // The row lock orders them: confirm first (200), or rewrite first and the confirm is stale (412) until it reads again.
            var status = (await confirm).StatusCode;
            Assert.Contains(status, new[] { HttpStatusCode.OK, HttpStatusCode.PreconditionFailed });
            if (status == HttpStatusCode.PreconditionFailed)
            {
                Assert.Equal(HttpStatusCode.OK, (await @operator.SendAsync(HttpMethod.Post, Confirm(tenant, id, 1), ifMatch: "2")).StatusCode);
            }
            var row = await RowAsync(database, tenant);
            Assert.Equal(("Rewritten", 3), (row.Finding, row.Version));
            Assert.Single(JsonDocument.Parse(row.Confirmed).RootElement.EnumerateArray());
        }

        [Fact]
        public async Task Another_tenants_assessment_is_404_and_its_subject_lists_emptyAsync()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var (viewer, @operator, _, tenant) = await Caller.AllAsync(client, database);
            Guid other;
            await using (var db = database.Context())
            {
                var foreign = new PlatformTenant { Key = "other-tenant", DisplayName = "Other" };
                db.Tenants.Add(foreign);
                await db.SaveChangesAsync(Ct);
                other = foreign.Id;
            }
            var foreignSubject = await IncidentAsync(database, other);
            await WriteAsync(database, other, Make(foreignSubject));
            var foreignId = (await RowAsync(database, other)).Id;

            Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/v1/tenants/{tenant}/assessments/{foreignId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await @operator.SendAsync(HttpMethod.Post, Confirm(tenant, foreignId, 1), ifMatch: "1")).StatusCode);
            var list = await Caller.JsonAsync(await viewer.GetAsync($"/api/v1/tenants/{tenant}/assessments?subjectId={foreignSubject}"));
            Assert.Equal(0, list.GetProperty("items").GetArrayLength());
            // A write can't name another tenant's subject either.
            Assert.Equal("subject", (await WriteAsync(database, tenant, Make(foreignSubject, key: "stolen"))).Reason);
        }

        [Fact]
        public async Task Migration_up_on_2_0_database_and_down_cleanlyAsync()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateEmptyDatabaseAsync();
            await using var db = database.Context();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261129132952_H1Hardening", Ct);
            Assert.False(await TableExistsAsync(database));

            await migrator.MigrateAsync(null, Ct);
            Assert.True(await TableExistsAsync(database));
            await migrator.MigrateAsync("20261129132952_H1Hardening", Ct);
            Assert.False(await TableExistsAsync(database));
        }

        private static async Task<bool> TableExistsAsync(ScratchDatabase database)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("SELECT to_regclass('public.assessments') IS NOT NULL", connection);
            return (bool)(await command.ExecuteScalarAsync(Ct))!;
        }
    }
}
