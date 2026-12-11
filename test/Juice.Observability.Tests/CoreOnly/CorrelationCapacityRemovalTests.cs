using System.Reflection;
using Juice.Observability.Api.Modules;
using Juice.Observability.Api.Retention;
using Juice.Observability.Data;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Juice.Observability.Tests.CoreOnly
{
    /// <summary>
    /// The core with its correlation suggestions and capacity code gone (core 2.0 M5, D1, W-29), as <see cref="CoreOnlyTests"/> does for the SLOs: the model has no entity for
    /// the two features' tables and no migration was added, the historical migrations stay, and a site with no module for them starts and leaves the rows as they were.
    /// The related-changes list on the alert page (<c>CorrelationRanker</c>) and the platform panel stay.
    /// </summary>
    [Trait("Milestone", "C2-M5-D1")]
    public sealed class CorrelationCapacityRemovalTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly string[] Tables = ["correlation_decisions", "load_runs"];

        /// <summary>The migrations that made the two tables: they stay, so a migrated database always has them.</summary>
        private static readonly string[] Historical = ["_LoadRuns", "_CorrelationDecisions"];

        private static PlatformDbContext Offline()
        {
            var options = new DbContextOptionsBuilder<PlatformDbContext>();
            PlatformDbContext.Configure(options, "Host=localhost;Database=model_check");
            return new PlatformDbContext(options.Options);
        }

        [Fact]
        public void Core_model_no_pending_changes()
        {
            using var db = Offline();
            // The hand-edited snapshot and the model agree: no migration is needed for taking the two features' entities out of the model.
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.DoesNotContain(db.Model.GetEntityTypes(), e => Tables.Contains(e.GetTableName()));
            // What the core keeps: the worker heartbeats were declared beside the load runs, and are the core's.
            Assert.Contains(db.Model.GetEntityTypes(), e => e.GetTableName() == "worker_heartbeats");
        }

        [Fact]
        public void No_core_migration_touches_the_moved_tables_except_the_historical_two()
        {
            using var db = Offline();
            var assembly = db.GetService<IMigrationsAssembly>();
            Assert.All(Historical, suffix => Assert.Contains(assembly.Migrations.Keys, id => id.EndsWith(suffix, StringComparison.Ordinal)));

            foreach (var (id, type) in assembly.Migrations.Where(m => !Historical.Any(h => m.Key.EndsWith(h, StringComparison.Ordinal))))
            {
                var migration = assembly.CreateMigration(type, "Npgsql.EntityFrameworkCore.PostgreSQL");
                foreach (var operation in migration.UpOperations.Concat(migration.DownOperations))
                {
                    Assert.DoesNotContain(TablesOf(operation), table => Tables.Contains(table));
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
            if (operation is SqlOperation sql)
            {
                foreach (var table in Tables.Where(t => System.Text.RegularExpressions.Regex.IsMatch(sql.Sql, $@"(?<![A-Za-z0-9_]){t}(?![A-Za-z0-9_])", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                {
                    yield return table;
                }
            }
        }

        /// <summary>The types that were declared by the removed files: gone from every core assembly. <c>CorrelationRanker</c> (the alert page's related changes) is not among them.</summary>
        private static readonly string[] Removed =
        [
            "CapacityEstimate", "CapacitySample", "CapacityDto", "OutboxPoint", "OutboxBacklogDto", "CapacityCalibration", "CapacityCalibrationStore", "CapacityOptions",
            "LoadRun", "LoadRunEndpoints", "LoadRunAnalysis", "LoadRunDto", "LoadRunPointDto", "LoadRunLimitDto", "LoadRunServiceDto", "LoadRunResultsDto", "StartLoadRunRequest",
            "CorrelationScorer", "CorrelationSuggestions", "CorrelationDecision", "CorrelationDecisionKind", "CorrelationDecisionDto", "CorrelationEvidence",
            "Suggestion", "SuggestionDto", "SuggestionsDto", "SuggestionEndpoints", "AcceptSuggestionRequest", "DismissSuggestionRequest", "PairFacts", "DependencyFact", "ChangeFact",
        ];

        [Fact]
        public void No_correlation_or_capacity_types_in_core_assemblies()
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name?.StartsWith("Juice.Observability.", StringComparison.Ordinal) == true
                && a.GetName().Name != "Juice.Observability.Tests" && !a.GetName().Name!.EndsWith(".TestPlugins", StringComparison.Ordinal)).Concat(
                [typeof(PlatformDbContext).Assembly, typeof(Api.PlatformExtensions).Assembly, typeof(PlatformSampler).Assembly, typeof(Rules.RuleDefinition).Assembly, typeof(Juice.Observability.Extensibility.ModuleInfo).Assembly]).Distinct().ToList();
            Assert.NotEmpty(assemblies);
            var found = assemblies.SelectMany(a => a.GetTypes()).Where(t => t.Namespace != "Juice.Observability.Data.Migrations")   // the historical migrations stay
                .Where(t => Removed.Contains(t.Name)).Select(t => t.FullName).ToList();
            Assert.Empty(found);
            // The one that stays, with the related-changes list it ranks for.
            Assert.NotNull(typeof(Api.Endpoints.CorrelationRanker));
            // The overview has no capacity member, and no calibration is read.
            Assert.Null(typeof(PlatformOverview.Overview).GetProperty("Capacity"));
            foreach (var nested in new[] { "Capacity", "Load", "Mix", "Resource" })
            {
                Assert.Null(typeof(PlatformOverview).GetNestedType(nested));
            }
        }

        [Fact]
        public void Core_routes_hosted_services_equal_base_minus_correlation_capacity()
        {
            // The snapshots are the base's (CompositionSnapshotTests pins the host to them): the only difference is that these lines are gone.
            var here = Path.GetDirectoryName(CallerFile())!;
            var routes = File.ReadAllLines(Path.Combine(here, "..", "Modules", "core-routes.snapshot.txt"));
            Assert.NotEmpty(routes);
            static bool Moved(string r) => r.Contains("/suggestions", StringComparison.Ordinal) || r.Contains("/load-runs", StringComparison.Ordinal)
                || r.Contains("/telemetry/capacity", StringComparison.Ordinal);
            Assert.DoesNotContain(routes, Moved);
            foreach (var kept in new[] { "/alerts/{alertId:guid}/related", "/telemetry/service-stats", "/api/v1/platform/overview" })
            {
                Assert.Contains(routes, r => r.Contains(kept, StringComparison.Ordinal));
            }
            var services = File.ReadAllLines(Path.Combine(here, "..", "Modules", "hosted-services.snapshot.txt"));
            Assert.DoesNotContain(services, s => s.Contains("LoadRun", StringComparison.Ordinal) || s.Contains("Correlation", StringComparison.Ordinal) || s.Contains("Capacity", StringComparison.Ordinal));

            using var app = CoreHost.Build();
            Assert.DoesNotContain(CoreHost.Routes(app), Moved);
            Assert.DoesNotContain(CoreHost.TenantRootSegments(app), s => s is "load-runs");
        }

        [Fact]
        public void core_only_no_dead_links()
        {
            // The core's own manifest, as /modules serves it: no entry or route for a page the core no longer has, and every menu entry has a route.
            using var app = CoreHost.Build();
            var registry = app.Services.GetRequiredService<ModuleRegistry>();
            var core = registry.Entries.Single(e => e.Info.Name == "core").Manifest!;
            Assert.DoesNotContain(core.Routes, r => r.Path == "load-runs");
            Assert.DoesNotContain(core.Menu, m => m.Key == "load-runs" || m.Route == "load-runs");
            Assert.All(registry.Entries.Where(e => e.Manifest is not null).SelectMany(e => e.Manifest!.Menu.Select(m => (e.Manifest!, m))),
                x => Assert.Contains(x.Item1.Routes, r => r.Path == x.m.Route));
            // The names and segments are free for the modules that took them over.
            Assert.DoesNotContain("load-runs", registry.CoreSegments);
            Assert.DoesNotContain("correlation", registry.CoreSegments);
            Assert.DoesNotContain("capacity", registry.CoreSegments);
        }

        private static string CallerFile([System.Runtime.CompilerServices.CallerFilePath] string file = "") => file;

        // ─── With a database ───────────────────────────────────────────────────

        private static async Task<string> ChecksumAsync(ScratchDatabase database)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            var parts = new List<string>();
            foreach (var table in Tables)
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

        private static (Rule Rule, Alert First, Alert Second) Alerts(Guid tenant)
        {
            var now = DateTimeOffset.UtcNow;
            var rule = new Rule { TenantId = tenant, Key = "errors", Name = "errors", Template = RuleTemplate.ErrorRate, Definition = "{}", DefinitionHash = "h", LoadedAt = now, ManagedBy = ManagedBy.Api };
            Alert New(string key) => new()
            {
                TenantId = tenant, RuleId = rule.Id, DedupKey = $"errors|{key}", SubjectKey = key, SubjectType = HealthSubject.Service, Severity = AlertSeverity.Warning,
                State = AlertState.Firing, BreachStartedAt = now, FiredAt = now, LastEvaluatedAt = now,
            };
            return (rule, New("service:a@production"), New("service:b@production"));
        }

        /// <summary>An alpha database's correlation and capacity rows as the core wrote them, by the tables' own SQL: the model has nothing to write them with.</summary>
        private static async Task<(Guid Tenant, Guid First, Guid Second)> SeedAsync(ScratchDatabase database, Guid? incident = null)
        {
            await using var db = database.Context();
            var tenant = (await db.Tenants.AsNoTracking().SingleAsync(Ct)).Id;
            var (rule, first, second) = Alerts(tenant);
            db.AddRange(rule, first, second);
            await db.SaveChangesAsync(Ct);
            await MovedRows.AddDecisionAsync(db, tenant, first.Id, second.Id, incident, Ct);
            await MovedRows.AddLoadRunAsync(db, tenant, "soak", Ct);
            return (tenant, first.Id, second.Id);
        }

        [Fact]
        public async Task Core_only_upgrade_keeps_moved_tables_checksums()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database);
            var before = await ChecksumAsync(database);
            var history = await CountAsync(database, "SELECT count(*) FROM __ef_migrations_history");

            // Two starts of a core-only site, its workers running: the tables are untouched, no migration is added, and no schema is made for the modules.
            for (var start = 0; start < 2; start++)
            {
                await using var host = await ModuleTestHost.StartAsync(null, database, hostedServices: true);
                await host.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
            }
            Assert.Equal(before, await ChecksumAsync(database));
            Assert.Equal(history, await CountAsync(database, "SELECT count(*) FROM __ef_migrations_history"));
            foreach (var table in Tables)
            {
                Assert.Equal(1, await CountAsync(database, $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{table}'"));
            }
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM information_schema.schemata WHERE schema_name IN ('correlation', 'capacity')"));
            // The foreign keys the tables were made with are still there, for the modules that adopt them (and for the core's deletes, below).
            Assert.Equal(3, await CountAsync(database, "SELECT count(*) FROM pg_constraint WHERE contype = 'f' AND conrelid = 'public.correlation_decisions'::regclass AND confrelid::regclass::text IN ('alerts', 'incidents')"));
        }

        [Fact]
        public async Task Modules_lists_correlation_and_capacity_as_unclaimed_with_rows()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database);
            await using var host = await ModuleTestHost.StartAsync(null, database);
            await host.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
            Assert.Equal(["capacity", "correlation"], (await CoreServices.CompositionTests.UnclaimedAsync(host))!.Order(StringComparer.Ordinal));
        }

        [Fact]
        public async Task Core_incident_retention_still_deletes_with_decisions_adopted_by_foreign_key()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
            Guid incident, decision;
            await using (var seed = database.Context())
            {
                var tenant = (await seed.Tenants.AsNoTracking().SingleAsync(Ct)).Id;
                var (rule, first, second) = Alerts(tenant);
                var old = new Incident
                {
                    TenantId = tenant, Title = "old", Severity = AlertSeverity.Critical, State = IncidentState.Resolved, CreatedBy = "test", CreatedAt = now.AddDays(-500),
                    UpdatedAt = now.AddDays(-500), ResolvedAt = now.AddDays(-400),
                };
                seed.AddRange(rule, first, second, old);
                await seed.SaveChangesAsync(Ct);
                incident = old.Id;
                decision = await MovedRows.AddDecisionAsync(seed, tenant, first.Id, second.Id, old.Id, Ct);
            }

            await using (var db = database.Context())
            {
                var purger = new RetentionPurger(db, Options.Create(new RetentionOptions { Enabled = true, Batch = 50, MaxBatchesPerPass = 20 }), new FixedClock(now), NullLogger<RetentionPurger>.Instance, null);
                Assert.Equal(1, (await purger.PurgeAsync(Ct)).Deleted);
            }

            // The incident is gone, and the adopted table's row stays with its incident unset (the foreign key's own SET NULL): neither the purge nor the model needs the entity.
            Assert.Equal(0, await CountAsync(database, $"SELECT count(*) FROM incidents WHERE id = '{incident}'"));
            Assert.Equal(1, await CountAsync(database, $"SELECT count(*) FROM correlation_decisions WHERE id = '{decision}' AND incident_id IS NULL AND decision = 'Accepted'"));
        }

        private sealed class FixedClock(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
        }
    }
}
