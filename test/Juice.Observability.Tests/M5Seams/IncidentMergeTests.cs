using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Juice.Observability.Api;
using Juice.Observability.Data;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>
    /// <see cref="Juice.Observability.Extensibility.ICoreIncidents"/> on the local stack (core 2.0 M5, W-29): the merge is the page's, in the module's transaction, and
    /// the module's row, the audit record, the incident and the notification are one commit or none.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class IncidentMergeTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static Task<ModuleTestHost> HostAsync(ScratchDatabase database)
            => ModuleTestHost.StartAsync(b => b.AddObservabilityModule<CorrelationStub>(), database, hostedServices: true, M5.Off(Juice.Observability.Data.CoreMovedFeatures.Correlation));

        /// <summary>Firing alerts of the platform tenant (and as many of another tenant's, for the ids a module must not reach).</summary>
        internal static async Task<(List<Guid> Mine, List<Guid> Theirs)> SeedAsync(ScratchDatabase database, int count)
        {
            await using var db = database.Context();
            var tenant = (await db.Tenants.SingleAsync(t => t.Key == LocalStack.TenantKey, Ct)).Id;
            var other = new PlatformTenant { Key = "other-tenant", DisplayName = "Other" };
            db.Add(other);
            var now = DateTimeOffset.UtcNow;
            Rule NewRule(Guid owner) => new() { TenantId = owner, Key = $"errors-{Guid.NewGuid():N}"[..14], Name = "errors", Template = RuleTemplate.ErrorRate, Definition = "{}", DefinitionHash = "h", LoadedAt = now, ManagedBy = ManagedBy.Api };
            List<Guid> Alerts(Guid owner, string prefix)
            {
                var rule = NewRule(owner);
                db.Add(rule);
                return [.. Enumerable.Range(0, count).Select(i =>
                {
                    var alert = new Alert
                    {
                        TenantId = owner, RuleId = rule.Id, DedupKey = $"{rule.Key}|service:{prefix}{i}@production", SubjectKey = $"service:{prefix}{i}@production", SubjectType = HealthSubject.Service,
                        Severity = i % 2 == 0 ? AlertSeverity.Critical : AlertSeverity.Warning, State = AlertState.Firing, BreachStartedAt = now, FiredAt = now, LastEvaluatedAt = now,
                    };
                    db.Add(alert);
                    return alert.Id;
                })];
            }
            var mine = Alerts(tenant, "a");
            var theirs = Alerts(other.Id, "b");
            await db.SaveChangesAsync(Ct);
            return (mine, theirs);
        }

        private static string Merge(ModuleTestHost host, Guid a, Guid b, string? mode = null)
            => $"/api/v1/tenants/{host.TenantId}/correlation/merge/{a}/{b}" + (mode is null ? "" : $"?mode={mode}");

        private static async Task<List<(Guid Id, string State, int Alerts)>> IncidentsAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            return (await db.Incidents.AsNoTracking().ToListAsync(Ct))
                .Select(i => (i.Id, i.State.ToString(), db.IncidentAlerts.Count(l => l.IncidentId == i.Id))).ToList();
        }

        private static async Task<long> CountAsync(ScratchDatabase database, string sql)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
        }

        [Fact]
        public async Task Merge_opens_or_joins_atomic_with_module_write()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var (mine, theirs) = await SeedAsync(database, 4);
            using var client = host.As("operator");

            // Two alerts in no incident: a new open one, with both, made by the caller, and the module's row and notification in the same commit.
            var first = await client.PostAsync(Merge(host, mine[0], mine[1], "notify"), null, Ct);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var incident = (await first.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("incidentId").GetGuid();
            await using (var db = database.Context())
            {
                var row = await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == incident, Ct);
                Assert.Equal(("operator-user", IncidentState.Open, AlertSeverity.Critical, "Merged by the test"), (row.CreatedBy, row.State, row.Severity, row.Title));
                Assert.Equal(2, await db.IncidentAlerts.CountAsync(l => l.IncidentId == incident, Ct));
                Assert.Equal(["created", "alert_added", "alert_added"], (await db.IncidentEvents.AsNoTracking().Where(e => e.IncidentId == incident).OrderBy(e => e.At).ToListAsync(Ct)).Select(e => e.Type));
                Assert.All(await db.IncidentEvents.AsNoTracking().Where(e => e.IncidentId == incident).ToListAsync(Ct), e => Assert.Equal("operator-user", e.Actor));
                var audit = await db.AuditRecords.AsNoTracking().SingleAsync(a => a.Operation == "correlation.accept", Ct);
                Assert.Equal((AuditOutcome.Succeeded, "operator-user"), (audit.Outcome, audit.Actor));
            }
            Assert.Equal(1, await CountAsync(database, $"SELECT count(*) FROM correlation.items WHERE \"Name\" = '{incident}'"));
            Assert.Contains(await ProducerAdapterTests.RequestsAsync(database), r => r.Type == CorrelationStub.Type && r.Key.StartsWith("merged:", StringComparison.Ordinal));

            // A third joins the unresolved incident the first is in, rather than opening another.
            var join = await client.PostAsync(Merge(host, mine[2], mine[0]), null, Ct);
            Assert.Equal(incident, (await join.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("incidentId").GetGuid());
            Assert.Equal([(incident, "Open", 3)], await IncidentsAsync(database));

            // The core's own save fails after the module's row was saved: nothing of it stays, the incident, the row and the notification included.
            var before = (await IncidentsAsync(database), await CountAsync(database, "SELECT count(*) FROM correlation.items"), (await ProducerAdapterTests.RequestsAsync(database)).Count);
            var failed = await client.PostAsync(Merge(host, mine[3], theirs[0], "bad-audit"), null, Ct);
            Assert.NotEqual(HttpStatusCode.OK, failed.StatusCode);
            Assert.Equal(before.Item1, await IncidentsAsync(database));
            Assert.Equal(before.Item2, await CountAsync(database, "SELECT count(*) FROM correlation.items"));
            Assert.Equal(before.Item3, (await ProducerAdapterTests.RequestsAsync(database)).Count);
        }

        [Fact]
        public async Task Merge_of_another_tenants_alert_is_not_found_and_writes_nothing()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var (mine, theirs) = await SeedAsync(database, 2);
            using var client = host.As("operator");

            // Another tenant's alert answers as an unknown id does: not_found, whichever side it is on.
            foreach (var (a, b) in new[] { (mine[0], theirs[0]), (theirs[0], mine[0]), (mine[0], Guid.NewGuid()) })
            {
                var response = await client.PostAsync(Merge(host, a, b), null, Ct);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Equal("not_found", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("refused").GetString());
            }
            Assert.Empty(await IncidentsAsync(database));
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM correlation.items"));
            await using var db = database.Context();
            Assert.All(await db.AuditRecords.AsNoTracking().Where(a => a.Operation == "correlation.accept").ToListAsync(Ct), a => Assert.Equal(AuditOutcome.Failed, a.Outcome));
        }

        [Fact]
        public async Task Merge_without_the_modules_transaction_or_outside_its_request_refused()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var (mine, _) = await SeedAsync(database, 2);
            using var client = host.As("operator");

            var response = await client.PostAsync($"/api/v1/tenants/{host.TenantId}/correlation/merge-no-transaction/{mine[0]}/{mine[1]}", null, Ct);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Empty(await IncidentsAsync(database));

            // Outside a request the module began there is no actor to name: a scope of its own can't merge.
            await using var scope = host.App.Services.CreateAsyncScope();
            var incidents = scope.ServiceProvider.GetRequiredKeyedService<Juice.Observability.Extensibility.ICoreIncidents>("correlation");
            await Assert.ThrowsAsync<InvalidOperationException>(() => incidents.MergeAsync(mine[0], mine[1], null, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => incidents.MergeAsync(mine[0], mine[0], null, Ct));
        }

        [Fact]
        public async Task Merge_by_a_viewer_opens_nothing_whatever_the_module_does_with_the_denial()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var (mine, _) = await SeedAsync(database, 2);
            using var viewer = host.As("viewer");

            // The module returns the denial: nothing but the denial's audit record.
            var denied = await viewer.PostAsync(Merge(host, mine[0], mine[1]), null, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            // The module asks and carries on: the core still won't merge for a caller its request didn't check as an operator or admin.
            var ignored = await viewer.PostAsync($"/api/v1/tenants/{host.TenantId}/correlation/merge-ignoring-denial/{mine[0]}/{mine[1]}", null, Ct);
            Assert.Equal(HttpStatusCode.InternalServerError, ignored.StatusCode);

            Assert.Empty(await IncidentsAsync(database));
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM incident_alerts"));
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM incident_events"));
            await using var db = database.Context();
            var audit = await db.AuditRecords.AsNoTracking().Where(a => a.Operation == "correlation.accept").ToListAsync(Ct);
            Assert.NotEmpty(audit);
            Assert.All(audit, a => Assert.Equal(AuditOutcome.Denied, a.Outcome));

            // An operator through the same endpoint merges.
            using var @operator = host.As("operator");
            Assert.Equal(HttpStatusCode.OK, (await @operator.PostAsync($"/api/v1/tenants/{host.TenantId}/correlation/merge-ignoring-denial/{mine[0]}/{mine[1]}", null, Ct)).StatusCode);
            Assert.Single(await IncidentsAsync(database));
        }

        [Fact]
        public async Task Merge_concurrent_same_pair_one_incident()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var (mine, _) = await SeedAsync(database, 2);
            using var client = host.As("operator");

            // The same pair, six at once: the membership locks take them one after the other, so the first opens the incident and the rest find both in it.
            var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => client.PostAsync(Merge(host, mine[0], mine[1]), null, Ct)));

            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
            Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
            var incident = Assert.Single(await IncidentsAsync(database));
            Assert.Equal(2, incident.Alerts);
            Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM correlation.items"));
        }

        [Fact]
        public async Task Merge_resolved_and_full_refused_nothing_written()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var (mine, _) = await SeedAsync(database, 4);
            using var client = host.As("operator");

            // Full: an incident at its 100 alerts takes no more.
            Guid full;
            await using (var db = database.Context())
            {
                var tenant = host.TenantId;
                var rule = await db.Rules.AsNoTracking().FirstAsync(Ct);
                var now = DateTimeOffset.UtcNow;
                var filler = Enumerable.Range(0, 99).Select(i => new Alert
                {
                    TenantId = tenant, RuleId = rule.Id, DedupKey = $"{rule.Key}|service:f{i}@production", SubjectKey = $"service:f{i}@production", SubjectType = HealthSubject.Service,
                    Severity = AlertSeverity.Info, State = AlertState.Firing, BreachStartedAt = now, FiredAt = now, LastEvaluatedAt = now,
                }).ToList();
                db.AddRange(filler);
                var incident = new Incident { TenantId = tenant, Title = "Full", Severity = AlertSeverity.Info, State = IncidentState.Open, CreatedBy = "seed", CreatedAt = now, UpdatedAt = now };
                db.Add(incident);
                foreach (var alert in filler.Select(a => a.Id).Append(mine[0]))
                {
                    db.IncidentAlerts.Add(new IncidentAlert { TenantId = tenant, IncidentId = incident.Id, AlertId = alert, AddedBy = "seed", AddedAt = now });
                }
                await db.SaveChangesAsync(Ct);
                full = incident.Id;
            }
            var refusedFull = await client.PostAsync(Merge(host, mine[0], mine[1]), null, Ct);
            Assert.Equal(("incident_full", HttpStatusCode.Conflict), ((await refusedFull.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("refused").GetString(), refusedFull.StatusCode));
            await using (var db = database.Context())
            {
                Assert.Equal(100, await db.IncidentAlerts.CountAsync(l => l.IncidentId == full, Ct));
                Assert.Equal(0, await db.IncidentAlerts.CountAsync(l => l.AlertId == mine[1], Ct));
            }

            // Resolved meanwhile: the merge waits on the incident's row, the incident is resolved under it, and the merge finds it so.
            Guid open;
            await using (var db = database.Context())
            {
                var now = DateTimeOffset.UtcNow;
                var incident = new Incident { TenantId = host.TenantId, Title = "Open", Severity = AlertSeverity.Info, State = IncidentState.Open, CreatedBy = "seed", CreatedAt = now, UpdatedAt = now };
                db.Add(incident);
                db.IncidentAlerts.Add(new IncidentAlert { TenantId = host.TenantId, IncidentId = incident.Id, AlertId = mine[2], AddedBy = "seed", AddedAt = now });
                await db.SaveChangesAsync(Ct);
                open = incident.Id;
            }
            await using var holder = database.Context();
            await using var transaction = await holder.Database.BeginTransactionAsync(Ct);
            await holder.Database.ExecuteSqlAsync($"SELECT 1 FROM incidents WHERE id = {open} FOR UPDATE", Ct);
            var merge = client.PostAsync(Merge(host, mine[2], mine[3]), null, Ct);
            await Task.Delay(TimeSpan.FromSeconds(2), Ct);
            Assert.False(merge.IsCompleted, "the merge should wait for the incident's row");
            var row = await holder.Incidents.SingleAsync(i => i.Id == open, Ct);
            row.State = IncidentState.Resolved;
            row.ResolvedAt = DateTimeOffset.UtcNow;
            await holder.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);

            var refusedResolved = await merge;
            Assert.Equal(HttpStatusCode.Conflict, refusedResolved.StatusCode);
            Assert.Equal("incident_resolved", (await refusedResolved.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("refused").GetString());
            await using var after = database.Context();
            Assert.Equal(0, await after.IncidentAlerts.CountAsync(l => l.AlertId == mine[3], Ct));
            Assert.Equal(1, await after.IncidentAlerts.CountAsync(l => l.IncidentId == open, Ct));
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM correlation.items"));
        }
    }
}
