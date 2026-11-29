using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Juice.Observability.Tests.Retention
{
    /// <summary>Hardening H1 slice A: the <c>H1Hardening</c> migration on a database that already holds rows, and what a started host runs.</summary>
    public class RetentionUpgradeTests
    {
        private const string Before = "20261128013102_RemoveLegacyNotifications";
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        /// <summary>An empty database, not migrated.</summary>
        private static async Task<ScratchDatabase> BlankAsync()
        {
            var name = $"juice_obs_test_{Guid.NewGuid():N}";
            await using var admin = new NpgsqlConnection(LocalStack.PostgresConnection("juice_observability"));
            await admin.OpenAsync(Ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await create.ExecuteNonQueryAsync(Ct);
            return new ScratchDatabase(name);
        }

        private static async Task<long> ScalarAsync(ScratchDatabase database, string sql)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
        }

        private static async Task ExecuteAsync(ScratchDatabase database, string sql)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        [Fact]
        public async Task Migration_on_existing_20_rows_backfills_noticed_at_and_keeps_data_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await BlankAsync();
            await using (var db = database.Context())
            {
                await db.GetService<IMigrator>().MigrateAsync(Before, Ct);
                db.Tenants.Add(new PlatformTenant { Key = LocalStack.TenantKey, DisplayName = "t" });
                await db.SaveChangesAsync(Ct);
            }
            // The 1.x/2.0 schema, as a site upgrading has it: 2 incidents, 20 events, 2 silences.
            await ExecuteAsync(database, """
                INSERT INTO incidents (id, tenant_id, title, severity, state, created_by, created_at, updated_at, resolved_at)
                SELECT gen_random_uuid(), t.id, 'old ' || n, 'Critical', CASE WHEN n = 1 THEN 'Open' ELSE 'Resolved' END, 'tester', now() - interval '3 days', now() - interval '2 days',
                       CASE WHEN n = 1 THEN NULL ELSE now() - interval '2 days' END
                FROM platform_tenants t, generate_series(1, 2) n;
                INSERT INTO incident_events (id, tenant_id, incident_id, at, actor, type)
                SELECT gen_random_uuid(), i.tenant_id, i.id, now() - (n || ' hours')::interval, 'tester', 'note'
                FROM incidents i, generate_series(1, 10) n;
                INSERT INTO silences (id, tenant_id, kind, comment, rule_keys, all_alerts, starts_at, ends_at, repeat_weekly, created_by, created_at)
                SELECT gen_random_uuid(), t.id, 'Silence', 'old', '{}', true, now() - interval '2 days', now() + interval '1 day', false, 'tester', now() - interval '2 days'
                FROM platform_tenants t, generate_series(1, 2) n;
                """);
            Assert.Equal(20, await ScalarAsync(database, "SELECT count(*) FROM incident_events"));

            await using (var db = database.Context())
            {
                await db.Database.MigrateAsync(Ct);
                Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
            }

            Assert.Equal(20, await ScalarAsync(database, "SELECT count(*) FROM incident_events"));
            Assert.Equal(20, await ScalarAsync(database, "SELECT count(*) FROM incident_events WHERE noticed_at = at"));
            Assert.Equal(0, await ScalarAsync(database, "SELECT count(*) FROM incident_events WHERE noticed_at IS NULL"));
            Assert.Equal(2, await ScalarAsync(database, "SELECT count(*) FROM incidents WHERE assignee_subject IS NULL AND assignee_name IS NULL AND assigned_at IS NULL"));
            Assert.Equal(2, await ScalarAsync(database, "SELECT count(*) FROM silences WHERE subject_keys = '{}'"));
            // The partial index that finds unnoticed events is there, and empty: nothing waits to be noticed.
            Assert.Equal(1, await ScalarAsync(database, "SELECT count(*) FROM pg_indexes WHERE indexname = 'ix_incident_events_unnoticed'"));
            // The unfiltered hold index is beside the filtered one, not instead of it.
            Assert.Equal(2, await ScalarAsync(database, "SELECT count(*) FROM pg_indexes WHERE indexname IN ('ix_notification_holds_undecided', 'ix_notification_holds_silence')"));
        }

        [Fact]
        public async Task Migrate_false_pending_H1_migration_stops_host_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            // A host that migrates brings every schema up (the modules' too); then the platform goes back to before H1, as an operator who migrates by hand would find it.
            await using (var first = new ApiTests.ApiFactory(database))
            {
                using var client = first.CreateClient();
                (await client.GetAsync("/health/ready", Ct)).EnsureSuccessStatusCode();
            }
            await using (var db = database.Context())
            {
                await db.GetService<IMigrator>().MigrateAsync(Before, Ct);
            }
            await using var factory = new ApiTests.ApiFactory(database, settings: new Dictionary<string, string>
            {
                ["Database:Migrate"] = "false", ["Notifications:Database:Migrate"] = "false", ["Retention:Enabled"] = "true",
            });

            // With migrations left to the operator, a host that finds this build's migration pending does not run a deletion worker on the old schema.
            var e = await Assert.ThrowsAnyAsync<InvalidOperationException>(async () =>
            {
                using var client = factory.CreateClient();
                await client.GetAsync("/health/ready", Ct);
            });
            Assert.Contains("H1Hardening", e.Message);
        }

        [Fact]
        public async Task Platform_retention_worker_runs_only_when_enabled_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using (var off = new ApiTests.ApiFactory(database))
            {
                _ = off.Server;
                Assert.DoesNotContain(off.Services.GetServices<IHostedService>(), s => s is Api.Retention.RetentionWorker);
            }
            try
            {
                await using var on = new ApiTests.ApiFactory(database, settings: new Dictionary<string, string> { ["Retention:Enabled"] = "true" });
                _ = on.Server;
                Assert.Contains(on.Services.GetServices<IHostedService>(), s => s is Api.Retention.RetentionWorker);
            }
            finally
            {
                WorkerPulse.Undeclare(Api.Retention.RetentionWorker.Name);
            }
        }

        [Fact]
        public async Task Engine_retention_worker_runs_in_embedded_host_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database);
            _ = factory.Server;

            var names = factory.Services.GetServices<IHostedService>().Select(Notifications.PipelineStart.NameOf).ToList();

            Assert.Contains(names, n => n.Contains("Retention", StringComparison.Ordinal));
        }
    }
}
