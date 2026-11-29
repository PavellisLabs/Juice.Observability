using System.Net;
using Juice.Observability.Api;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>The follow-ups to the M5 seams (core 2.0 M5, A4, W-29): the merge's flush, incident state, windowed and paged reads, and the shared masking.</summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class SeamFollowUpTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact]
        public void TextMasking_is_the_one_masking_the_core_uses()
        {
            const string text = "deploy --password hunter2 https://user:pw@host/x token=abc123 Bearer abcdef123456 ghp_abcdefghijkl1234 done";
            var masked = TextMasking.Text(text, 500);
            Assert.DoesNotContain("hunter2", masked);
            Assert.DoesNotContain("user:pw", masked);
            Assert.DoesNotContain("abc123", masked);
            Assert.DoesNotContain("abcdef123456", masked);
            Assert.DoesNotContain("ghp_", masked);
            Assert.Contains(TextMasking.Mask, masked);
            // The core's own sanitizer is this helper, not a copy.
            Assert.Equal(masked, Juice.Observability.Api.Endpoints.ChangeSanitizer.Text(text, 500));
            Assert.Equal("", TextMasking.Text(null, 10));
            Assert.Equal("ab", TextMasking.Text("  ab\u0001cd ", 2));
            // Never cuts inside a surrogate pair.
            Assert.Equal("a", TextMasking.Text("a\U0001F600", 2));
        }

        private static async Task<long> CountAsync(ScratchDatabase database, string sql)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
        }

        [Fact]
        public async Task Merge_flushes_incident_so_module_row_with_foreign_key_saves_and_rolls_back_with_it()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(b => b.AddObservabilityModule<CorrelationStub>(), database, hostedServices: true, M5.Off(CoreMovedFeatures.Correlation));
            var (mine, theirs) = await IncidentMergeTests.SeedAsync(database, 4);
            await CountAsync(database, "ALTER TABLE correlation.links ADD CONSTRAINT fk_links_incident FOREIGN KEY (\"IncidentId\") REFERENCES incidents (id)");
            using var client = host.As("operator");
            string Url(Guid a, Guid b, string mode) => $"/api/v1/tenants/{host.TenantId}/correlation/merge/{a}/{b}?mode={mode}";

            // The module's row references the incident the merge just opened: it saves in the same transaction.
            var ok = await client.PostAsync(Url(mine[0], mine[1], "link"), null, Ct);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM correlation.links l JOIN incidents i ON i.id = l.\"IncidentId\""));
            Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM incidents"));

            // A later failure (the core's audit save) rolls back the incident and the row that references it.
            var failed = await client.PostAsync(Url(mine[2], mine[3], "link-bad-audit"), null, Ct);
            Assert.NotEqual(HttpStatusCode.OK, failed.StatusCode);
            Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM incidents"));
            Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM correlation.links"));
            Assert.Equal(2, await CountAsync(database, "SELECT count(*) FROM incident_alerts"));
        }

        private static async Task<ModuleTestHost> DirectoryHostAsync(ScratchDatabase database)
            => await ModuleTestHost.StartAsync(b => { b.AddObservabilityModule<CapacityStub>(); }, database, hostedServices: false,
                new Dictionary<string, string?>(M5.Off(CoreMovedFeatures.Capacity)) { ["ClickHouse:ConnectionString"] = LocalStack.ClickHouseReader });

        [Fact]
        public async Task IncidentAsync_tells_resolved_from_unknown_and_other_tenants()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await DirectoryHostAsync(database);
            Guid open, resolved, foreign;
            await using (var db = database.Context())
            {
                var tenant = (await db.Tenants.SingleAsync(t => t.Key == LocalStack.TenantKey, Ct)).Id;
                var other = new PlatformTenant { Key = "second-tenant", DisplayName = "Second" };
                db.Add(other);
                var now = DateTimeOffset.UtcNow;
                Incident New(Guid owner, IncidentState state) => new() { TenantId = owner, Title = "i", Severity = AlertSeverity.Critical, State = state, CreatedBy = "seed", CreatedAt = now, UpdatedAt = now };
                var (a, b, c) = (New(tenant, IncidentState.Mitigated), New(tenant, IncidentState.Resolved), New(other.Id, IncidentState.Open));
                db.AddRange(a, b, c);
                await db.SaveChangesAsync(Ct);
                (open, resolved, foreign) = (a.Id, b.Id, c.Id);
            }
            await using var scope = host.App.Services.CreateAsyncScope();
            var directory = scope.ServiceProvider.GetRequiredService<ICoreDirectory>();

            Assert.Equal(new CoreIncident(open, "mitigated"), await directory.IncidentAsync(open, Ct));
            Assert.Equal(new CoreIncident(resolved, "resolved"), await directory.IncidentAsync(resolved, Ct));
            Assert.Null(await directory.IncidentAsync(foreign, Ct));
            Assert.Null(await directory.IncidentAsync(Guid.NewGuid(), Ct));
            // The alerts read stays empty for a resolved incident and an unknown one: the state read is what tells them apart.
            Assert.Empty(await directory.OpenIncidentAlertsAsync(resolved, Ct));
        }

        [Fact]
        public async Task Open_alerts_page_by_cursor_and_window_with_truncation_signal()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await DirectoryHostAsync(database);
            var (mine, theirs) = await IncidentMergeTests.SeedAsync(database, 5);
            var now = DateTimeOffset.UtcNow;
            // Mine fired now, now, then 10, 20 and 30 minutes ago (the first two at the same instant: the id breaks the tie); theirs is another tenant's.
            await using (var db = database.Context())
            {
                for (var i = 0; i < mine.Count; i++)
                {
                    var at = now.AddMinutes(-10 * Math.Max(i - 1, 0));
                    await db.Alerts.Where(a => a.Id == mine[i]).ExecuteUpdateAsync(s => s.SetProperty(a => a.FiredAt, at), Ct);
                }
            }
            await using var scope = host.App.Services.CreateAsyncScope();
            var directory = scope.ServiceProvider.GetRequiredService<ICoreDirectory>();

            // Pages of two: every alert once, in the order of OpenAlertsAsync's family (newest first), the cap signalled until the last page.
            var seen = new List<Guid>();
            var pages = 0;
            CoreAlertCursor? cursor = null;
            while (true)
            {
                var page = await directory.OpenAlertsAfterAsync(cursor, 2, null, null, Ct);
                pages++;
                seen.AddRange(page.Alerts.Select(a => a.Id));
                Assert.Equal(page.Next is not null, page.Truncated);
                if (page.Next is null)
                {
                    break;
                }
                Assert.Equal(2, page.Alerts.Count);
                cursor = page.Next;
            }
            Assert.Equal(3, pages);
            Assert.Equal(mine.Order().ToList(), seen.Order().ToList());
            Assert.Equal(seen.Count, seen.Distinct().Count());
            Assert.Empty(seen.Intersect(theirs));

            // A window: the alerts that fired from 25 to 5 minutes ago, inclusive (the 10- and 20-minute ones).
            var windowed = await directory.OpenAlertsAfterAsync(null, 500, now.AddMinutes(-25), now.AddMinutes(-5), Ct);
            Assert.Equal(2, windowed.Alerts.Count);
            Assert.False(windowed.Truncated);
            Assert.All(windowed.Alerts, a => Assert.InRange(a.FiredAt!.Value, now.AddMinutes(-25), now.AddMinutes(-5)));
            // The window and the cap together: one row of the two, and the cap says so.
            var capped = await directory.OpenAlertsAfterAsync(null, 1, now.AddMinutes(-25), now.AddMinutes(-5), Ct);
            Assert.True(capped.Truncated);
            Assert.Single(capped.Alerts);
            var rest = await directory.OpenAlertsAfterAsync(capped.Next, 1, now.AddMinutes(-25), now.AddMinutes(-5), Ct);
            Assert.False(rest.Truncated);
            Assert.NotEqual(capped.Alerts[0].Id, Assert.Single(rest.Alerts).Id);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => directory.OpenAlertsAfterAsync(null, 0, null, null, Ct));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => directory.OpenAlertsAfterAsync(null, 501, null, null, Ct));
        }

        [Fact]
        public async Task Placements_and_changes_signal_the_cap_and_continue_after_a_row()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await DirectoryHostAsync(database);
            var now = DateTimeOffset.UtcNow;
            Guid service, environment;
            await using (var db = database.Context())
            {
                var tenant = (await db.Tenants.SingleAsync(t => t.Key == LocalStack.TenantKey, Ct)).Id;
                var env = new DeploymentEnvironment { TenantId = tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
                var svc = new Service { TenantId = tenant, Namespace = "shop", Name = "orders", FirstSeen = now, LastSeen = now };
                var hosts = Enumerable.Range(0, 3).Select(i => new Resource { TenantId = tenant, Type = ResourceType.Host, Key = $"web-{i}", DisplayName = $"WEB-{i}", FirstSeen = now, LastSeen = now }).ToList();
                db.AddRange(env, svc);
                db.AddRange(hosts);
                db.AddRange(hosts.Select((h, i) => new ServiceInstance { TenantId = tenant, ServiceId = svc.Id, EnvironmentId = env.Id, InstanceKey = $"i{i}", HostResourceId = h.Id, State = InstanceState.Active, FirstSeen = now, LastSeen = now }));
                // Three changes, two of them at the same instant.
                db.AddRange(new ChangeEvent { TenantId = tenant, Kind = ChangeKind.Deployment, Source = "p", Summary = "c0", ServiceId = svc.Id, OccurredAt = now.AddMinutes(-1), RecordedAt = now },
                    new ChangeEvent { TenantId = tenant, Kind = ChangeKind.Deployment, Source = "p", Summary = "c1", ServiceId = svc.Id, OccurredAt = now.AddMinutes(-2), RecordedAt = now },
                    new ChangeEvent { TenantId = tenant, Kind = ChangeKind.Deployment, Source = "p", Summary = "c2", ServiceId = svc.Id, OccurredAt = now.AddMinutes(-2), RecordedAt = now });
                await db.SaveChangesAsync(Ct);
                (service, environment) = (svc.Id, env.Id);
            }
            await using var scope = host.App.Services.CreateAsyncScope();
            var reads = scope.ServiceProvider.GetRequiredService<ICoreCorrelationReads>();

            // Below the cap nothing is cut; the plain reads are the first page's items.
            var all = await reads.PlacementsPageAsync([new(service, environment)], null, Ct);
            Assert.False(all.Truncated);
            Assert.Equal(3, all.Items.Count);
            Assert.Equal(all.Items, await reads.PlacementsAsync([new(service, environment)], Ct));

            var changes = await reads.RecentChangesPageAsync([service], [], now.AddHours(-1), now, 2, null, Ct);
            Assert.True(changes.Truncated);
            Assert.Equal(2, changes.Items.Count);
            var more = await reads.RecentChangesPageAsync([service], [], now.AddHours(-1), now, 2, changes.Items[^1], Ct);
            Assert.False(more.Truncated);
            var together = changes.Items.Concat(more.Items).ToList();
            Assert.Equal(3, together.Select(c => c.Id).Distinct().Count());
            Assert.Equal(await reads.RecentChangesAsync([service], [], now.AddHours(-1), now, 500, Ct), together);
        }
    }
}
