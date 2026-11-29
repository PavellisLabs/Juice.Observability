using Juice.Observability.Api.Integrations;
using Juice.Observability.Data;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using static Juice.Observability.Tests.Integrations.Refs.RefData;

namespace Juice.Observability.Tests.Integrations.Refs
{
    /// <summary>The I2 tables arriving on a database that has the I1 integrations schema, with its instances and checkpoints (additive only). Local stack.</summary>
    [Trait("Milestone", "INT-I2")]
    public sealed class RefMigrationTests
    {
        private const string I1 = "20261128230314_IntegrationsRowVersion";

        private static async Task<long> CountAsync(ScratchDatabase database, string sql)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
        }

        /// <summary>A database as I1 left it: the core migrated, the integrations schema at its last I1 migration, one instance with a checkpoint.</summary>
        private static async Task<Guid> SeedI1Async(ScratchDatabase database)
        {
            await using (var core = database.Context())
            {
                await core.Database.MigrateAsync(Ct);
                if (!await core.Tenants.AnyAsync(Ct))
                {
                    core.Tenants.Add(new PlatformTenant { Key = LocalStack.TenantKey, DisplayName = "tests" });
                    await core.SaveChangesAsync(Ct);
                }
            }
            await using var read = database.Context();
            return await read.Tenants.Select(t => t.Id).FirstAsync(Ct);
        }

        private static async Task<Guid> MigrateToI1Async(ScratchDatabase database, Guid tenant)
        {
            var options = new DbContextOptionsBuilder<IntegrationsDbContext>()
                .UseNpgsql(database.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", "integrations"));
            await using var db = new IntegrationsDbContext(options.Options);
            await db.GetService<IMigrator>().MigrateAsync(I1, Ct);
            // Raw SQL: the model has columns (I3's destinations) that this older schema doesn't, so EF can't insert the instance.
            var id = Guid.CreateVersion7();
            var empty = "{}";
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO integrations.integration_instances (id, tenant_id, plugin_key, name, config, config_version, secret_refs, scope, interval_seconds, state,
                    consecutive_failures, version, row_version, created_by, created_at, updated_by, updated_at)
                VALUES ({id}, {tenant}, 'sample.jobs', 'jobs', {empty}::jsonb, 0, {empty}::jsonb, {empty}::jsonb, 0, 'Configured', 0, 1, 1, 't', now(), 't', now())
                """, Ct);
            db.Checkpoints.Add(new IntegrationCheckpointRow { InstanceId = id, Stream = "jobs", Watermark = DateTimeOffset.UtcNow, Cursor = "c1", UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
            return id;
        }

        [Fact]
        public async Task Module_migrates_on_existing_i1_database_instances_and_checkpoints_unchanged()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await SeedI1Async(database);
            var instance = await MigrateToI1Async(database, tenant);
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'integrations' AND table_name = 'external_refs'"));
            var before = await CountAsync(database, "SELECT row_version FROM integrations.integration_instances");

            await using var host = await ModuleTestHost.StartAsync(database: database, hostedServices: true);

            Assert.Equal(3, await CountAsync(database, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'integrations' AND table_name IN ('external_refs', 'entity_mappings', 'relationship_evidence')"));
            Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM integrations.__ef_migrations_history WHERE \"MigrationId\" LIKE '%IntegrationsRefsMappings'"));
            Assert.Equal(1, await CountAsync(database, $"SELECT count(*) FROM integrations.integration_instances WHERE id = '{instance}' AND name = 'jobs' AND row_version = {before}"));
            Assert.Equal(1, await CountAsync(database, $"SELECT count(*) FROM integrations.integration_checkpoints WHERE instance_id = '{instance}' AND stream = 'jobs' AND cursor = 'c1'"));
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM integrations.external_refs"));
            // The core's history is the core's.
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM public.__ef_migrations_history WHERE migration_id LIKE '%Refs%'"));
        }

        [Fact]
        public async Task Migrate_false_pending_i2_migration_stops_host()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await SeedI1Async(database);
            await MigrateToI1Async(database, tenant);

            var e = await Assert.ThrowsAnyAsync<Exception>(() => ModuleTestHost.StartAsync(database: database, hostedServices: true,
                settings: new Dictionary<string, string?> { ["Database:Migrate"] = "false" }));

            Assert.Contains("integrations", e.ToString());
            Assert.Contains("IntegrationsRefsMappings", e.ToString());
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'integrations' AND table_name = 'external_refs'"));
        }
    }
}
