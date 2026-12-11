using System.Reflection;
using Juice.Observability.Data;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Juice.Observability.Tests.CoreOnly
{
    /// <summary>
    /// The core with its SLO code gone (core 2.0 M4, W-28): the model has no SLO entity and no migration was added for it, the historical migrations stay, and a site
    /// with no module for the feature starts and leaves the tables as they were.
    /// </summary>
    [Trait("Milestone", "C2-M4")]
    public sealed class CoreOnlyTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly string[] SloTables = ["slos", "slo_versions", "slo_buckets", "slo_days", "slo_hours"];

        /// <summary>The three migrations that created and changed the SLO tables: they stay, so a migrated database always has the tables.</summary>
        private static readonly string[] Historical = ["_Slos", "_SloVersionWithdrawn", "_SloRollups"];

        private static PlatformDbContext Offline()
        {
            var options = new DbContextOptionsBuilder<PlatformDbContext>();
            PlatformDbContext.Configure(options, "Host=localhost;Database=model_check");
            return new PlatformDbContext(options.Options);
        }

        [Fact]
        public void Core_model_has_no_pending_changes()
        {
            using var db = Offline();
            // The hand-edited snapshot and the model agree: no migration is needed for taking the SLO entities out of the model.
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.DoesNotContain(db.Model.GetEntityTypes(), e => SloTables.Contains(e.GetTableName()));
        }

        [Fact]
        public void No_core_migration_touches_moved_tables_except_historical_three()
        {
            using var db = Offline();
            var assembly = db.GetService<IMigrationsAssembly>();
            var migrations = assembly.Migrations;
            Assert.All(Historical, suffix => Assert.Contains(migrations.Keys, id => id.EndsWith(suffix, StringComparison.Ordinal)));

            foreach (var (id, type) in migrations.Where(m => !Historical.Any(h => m.Key.EndsWith(h, StringComparison.Ordinal))))
            {
                var migration = assembly.CreateMigration(type, "Npgsql.EntityFrameworkCore.PostgreSQL");
                foreach (var operation in migration.UpOperations.Concat(migration.DownOperations))
                {
                    Assert.DoesNotContain(TablesOf(operation), table => SloTables.Contains(table));
                }
            }
        }

        private static IEnumerable<string?> TablesOf(MigrationOperation operation)
        {
            foreach (var name in new[] { "Table", "PrincipalTable" })
            {
                if (operation.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(operation) is string table)
                {
                    yield return table;
                }
            }
            if (operation is CreateTableOperation or DropTableOperation)
            {
                yield return ((dynamic)operation).Name as string;
            }
            // Raw SQL that names a moved table (a DROP TABLE slos, say) counts as touching it.
            if (operation is SqlOperation sql)
            {
                foreach (var table in SloTables.Where(t => System.Text.RegularExpressions.Regex.IsMatch(sql.Sql, $@"(?<![A-Za-z0-9_]){t}(?![A-Za-z0-9_])", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                {
                    yield return table;
                }
            }
        }

        [Fact]
        public void No_SLO_type_is_left_in_core_assemblies()
        {
            // The three burn rule keys stay (the core's managed-rules seam and its reserved keys name them): that class is the one exception.
            var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name?.StartsWith("Juice.Observability.", StringComparison.Ordinal) == true
                && a.GetName().Name != "Juice.Observability.Tests" && !a.GetName().Name!.EndsWith(".TestPlugins", StringComparison.Ordinal)).Concat(
                [typeof(PlatformDbContext).Assembly, typeof(Api.PlatformExtensions).Assembly, typeof(PlatformSampler).Assembly, typeof(Rules.RuleDefinition).Assembly, typeof(Juice.Observability.Extensibility.ModuleInfo).Assembly]).Distinct().ToList();
            Assert.NotEmpty(assemblies);
            var found = assemblies.SelectMany(a => a.GetTypes()).Where(t => t.IsPublic || t.IsNotPublic)
                .Where(t => t.Namespace != "Juice.Observability.Data.Migrations")   // the historical migrations stay
                .Where(t => (t.Namespace ?? "").Split('.').Contains("Slos") || t.Name.StartsWith("Slo", StringComparison.Ordinal) && t.Name != nameof(SloBurnRules))
                .Select(t => t.FullName).ToList();
            Assert.Empty(found);
            Assert.DoesNotContain(assemblies, a => a.GetName().Name == "Juice.Observability.Slos");
        }

        [Fact]
        public void Core_routes_and_hosted_services_equal_base_minus_slo_lines()
        {
            // The snapshots are the base's (CompositionSnapshotTests pins the host to them): the only difference is that the SLO lines are gone.
            var here = Path.GetDirectoryName(CallerFile())!;
            foreach (var file in new[] { "core-routes.snapshot.txt", "hosted-services.snapshot.txt" })
            {
                var lines = File.ReadAllLines(Path.Combine(here, "..", "Modules", file));
                Assert.DoesNotContain(lines, l => l.Contains("slos", StringComparison.OrdinalIgnoreCase));
                Assert.NotEmpty(lines);
            }
            using var app = CoreHost.Build();
            Assert.DoesNotContain(CoreHost.Routes(app), r => r.Contains("}/slos", StringComparison.Ordinal));
        }

        private static string CallerFile([System.Runtime.CompilerServices.CallerFilePath] string file = "") => file;

        private static async Task<string> ChecksumAsync(ScratchDatabase database)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            var parts = new List<string>();
            foreach (var table in SloTables)
            {
                await using var command = new NpgsqlCommand($"SELECT md5(coalesce((SELECT string_agg(t::text, '|' ORDER BY t::text) FROM {table} t), ''))", connection);
                parts.Add(table + "=" + (string)(await command.ExecuteScalarAsync(Ct))!);
            }
            return string.Join(";", parts);
        }

        private static async Task<long> CountAsync(ScratchDatabase database, string sql)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
        }

        /// <summary>An alpha database's SLO rows as the core wrote them, by the table's own SQL: the model has nothing to write them with.</summary>
        private static async Task SeedAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            var tenant = (await db.Tenants.AsNoTracking().SingleAsync(Ct)).Id;
            var slo = Guid.CreateVersion7();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO slos (id, tenant_id, key, name, category, sli, service, environment, current_version, retired, created_at)
                VALUES ({slo}, {tenant}, 'orders-availability', 'Orders availability', 'Technical', 'Availability', 'shop/orders', 'production', 1, false, now())
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO slo_versions (id, tenant_id, slo_id, version, definition, hash, target, effective_from, created_at, created_by)
                VALUES ({Guid.CreateVersion7()}, {tenant}, {slo}, 1, 'orders', 'h1', 99.5, now(), now(), 'file')
                """, Ct);
        }

        [Fact]
        public async Task Core_only_upgrade_from_alpha_db_keeps_slo_tables_and_rows()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database);
            var before = await ChecksumAsync(database);
            var history = await CountAsync(database, "SELECT count(*) FROM __ef_migrations_history");

            // Two starts of a core-only site, its workers running: the five tables are untouched, no migration is added, and no `slos` schema is made.
            for (var start = 0; start < 2; start++)
            {
                await using var host = await ModuleTestHost.StartAsync(null, database, hostedServices: true);
                await host.App.Services.GetRequiredService<Api.Modules.ModuleRegistry>().Probed!;
            }
            Assert.Equal(before, await ChecksumAsync(database));
            Assert.Equal(history, await CountAsync(database, "SELECT count(*) FROM __ef_migrations_history"));
            foreach (var table in SloTables)
            {
                Assert.Equal(1, await CountAsync(database, $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{table}'"));
            }
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM information_schema.schemata WHERE schema_name = 'slos'"));
        }

        [Fact]
        public async Task Modules_lists_core_integrations_and_unclaimed_slos()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database);
            await using var host = await ModuleTestHost.StartAsync(null, database);
            await host.App.Services.GetRequiredService<Api.Modules.ModuleRegistry>().Probed!;
            using var client = host.As("viewer");
            var page = await System.Net.Http.Json.HttpClientJsonExtensions.GetFromJsonAsync<Juice.Observability.Api.ModulesDto>(client, "/api/v1/modules", Ct);
            Assert.Equal(["core", "integrations"], page!.Items.Select(i => i.Name));
            Assert.Equal(["slos"], page.Unclaimed);
        }
    }
}
