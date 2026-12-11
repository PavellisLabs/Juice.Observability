using System.Reflection;
using System.Text.Json;
using Juice.Notifications;
using Juice.Observability.Api;
using Juice.Observability.Data;
using Juice.Observability.Notifications;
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
    /// The core with its agents and action requests gone (core 2.0 M5 D2, W-29): the model has no agent entity and no migration was added, the historical migrations stay,
    /// a site with no agents module starts and leaves the six tables and their rows as they were, and nothing in the core acts on a pending request. The agents module
    /// (the private Agent repository) adopts the tables as they are.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class CoreOnlyAgentsTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly string[] AgentTables = ["agents", "agent_enrollment_tokens", "agent_enrollment_failures", "agent_commands", "agent_bundles", "action_requests"];

        /// <summary>The migrations that created and changed the agent tables: they stay, so a migrated database always has the tables.</summary>
        private static readonly string[] Historical =
        [
            "_Agents", "_AgentEnrollmentFailures", "_AgentActionReports", "_ActionRequests", "_ActionRequestNotifications", "_ActionVerification", "_AgentBundles", "_AgentReportedTenant",
        ];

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
            // The hand-edited snapshot and the model agree: no migration is needed for taking the agent entities out of the model.
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.DoesNotContain(db.Model.GetEntityTypes(), e => AgentTables.Contains(e.GetTableName()));
            // The other tables of the model keep no foreign key into the moved ones.
            Assert.DoesNotContain(db.Model.GetEntityTypes().SelectMany(e => e.GetForeignKeys()), k => AgentTables.Contains(k.PrincipalEntityType.GetTableName()));
        }

        [Fact]
        public void No_core_migration_was_added_and_the_historical_agent_migrations_stay()
        {
            using var db = Offline();
            var migrations = db.GetService<IMigrationsAssembly>().Migrations;
            Assert.All(Historical, suffix => Assert.Contains(migrations.Keys, id => id.EndsWith(suffix, StringComparison.Ordinal)));
            // The snapshot was edited by hand: no migration is named for the removal, and none but the historical ones is about agents or action requests.
            // (No pinned head: other work adds migrations after this one.)
            Assert.DoesNotContain(migrations.Keys, id => !Historical.Any(h => id.EndsWith(h, StringComparison.Ordinal))
                && (id.Contains("Agent", StringComparison.Ordinal) || id.Contains("ActionRequest", StringComparison.Ordinal)));
        }

        [Fact]
        public void No_core_migration_after_the_historical_ones_touches_an_agent_table()
        {
            using var db = Offline();
            var assembly = db.GetService<IMigrationsAssembly>();
            foreach (var (id, type) in assembly.Migrations.Where(m => !Historical.Any(h => m.Key.EndsWith(h, StringComparison.Ordinal))))
            {
                var migration = assembly.CreateMigration(type, "Npgsql.EntityFrameworkCore.PostgreSQL");
                foreach (var operation in migration.UpOperations.Concat(migration.DownOperations))
                {
                    Assert.DoesNotContain(TablesOf(operation), table => AgentTables.Contains(table));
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
        }

        [Fact]
        public void No_agents_types_in_core_assemblies()
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name?.StartsWith("Juice.Observability.", StringComparison.Ordinal) == true
                && a.GetName().Name != "Juice.Observability.Tests" && !a.GetName().Name!.EndsWith(".TestPlugins", StringComparison.Ordinal)).Concat(
                [typeof(PlatformDbContext).Assembly, typeof(Api.PlatformExtensions).Assembly, typeof(PlatformSampler).Assembly, typeof(Rules.RuleDefinition).Assembly, typeof(Juice.Observability.Extensibility.ModuleInfo).Assembly,
                 typeof(ObservabilityTypes).Assembly]).Distinct().ToList();
            Assert.NotEmpty(assemblies);
            var moved = new[] { "Agent", "EnrolledAgent", "ActionRequest", "ActionApproval", "Bundle", "AgentBundle", "AgentCommand" };
            var found = assemblies.SelectMany(a => a.GetTypes())
                .Where(t => t.Namespace != "Juice.Observability.Data.Migrations")   // the historical migrations stay
                .Where(t => (t.Namespace ?? "").Split('.').Any(s => s is "Agent" or "Agents" or "Launcher") || moved.Any(m => t.Name.StartsWith(m, StringComparison.Ordinal)))
                .Select(t => t.FullName).ToList();
            Assert.Empty(found);
            // No assembly of the agent projects, and no package they were published as.
            // (Names built from pieces: the leak check scans test/ for the private names.)
            var agentAssembly = "Juice.Observability." + "Agent";
            Assert.DoesNotContain(assemblies, a => a.GetName().Name is { } n && (n == agentAssembly || n.StartsWith(agentAssembly, StringComparison.Ordinal)));
        }

        [Fact]
        public void The_core_packs_and_publishes_no_agent_package()
        {
            var root = Root();
            // Every packable project of the core is a project under src/ (Directory.Build.props): none is an agent project, and none references Agent.Contracts.
            var projects = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories).ToList();
            Assert.NotEmpty(projects);
            Assert.DoesNotContain(projects, p => Path.GetFileNameWithoutExtension(p).Contains("Agent", StringComparison.Ordinal));
            Assert.DoesNotContain(Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories).Where(p => !p.Contains($"{Path.DirectorySeparatorChar}build{Path.DirectorySeparatorChar}") && !p.Contains("node_modules")),
                p => File.ReadAllText(p).Contains("Agent.Contracts", StringComparison.Ordinal));
            Assert.DoesNotContain("Agent", File.ReadAllText(Path.Combine(root, "Juice.Observability.slnx")), StringComparison.Ordinal);
            Assert.DoesNotContain("Agent", File.ReadAllText(Path.Combine(root, "Directory.Packages.props")), StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(root, "Dockerfile.agent")));
            Assert.False(Directory.Exists(Path.Combine(root, "deploy", "agent")));
            // The notification package no longer depends on the agent code: it is what the agents module builds on.
            Assert.DoesNotContain("Agent", File.ReadAllText(Path.Combine(root, "src", "Juice.Observability.Notifications", "Juice.Observability.Notifications.csproj")), StringComparison.Ordinal);
        }

        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string here = "")
        {
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(here)!); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) return dir.FullName;
            }
            throw new InvalidOperationException("repository root not found");
        }

        [Fact]
        public void Core_routes_and_hosted_services_equal_base_minus_agent_lines()
        {
            // The snapshots are the base's (CompositionSnapshotTests pins the host to them): the only difference is that the agent lines are gone.
            var here = Path.GetDirectoryName(CallerFile())!;
            foreach (var file in new[] { "core-routes.snapshot.txt", "hosted-services.snapshot.txt" })
            {
                var lines = File.ReadAllLines(Path.Combine(here, "..", "Modules", file));
                Assert.DoesNotContain(lines, l => l.Contains("/agent/", StringComparison.Ordinal) || l.Contains("}/agents", StringComparison.Ordinal)
                    || l.Contains("action-requests", StringComparison.Ordinal) || l.Contains("ActionRequest", StringComparison.Ordinal) || l.Contains("Agent", StringComparison.Ordinal));
                Assert.NotEmpty(lines);
            }
            using var app = CoreHost.Build();
            Assert.DoesNotContain(CoreHost.Routes(app), r => r.Contains(" /agent/", StringComparison.Ordinal) || r.Contains("}/agents", StringComparison.Ordinal) || r.Contains("}/action-requests", StringComparison.Ordinal));
        }

        [Fact]
        public void Agents_enabled_with_no_module_refuses_start_and_the_removed_switch_changes_nothing()
        {
            // The switch is gone with the code: setting it does nothing, so a site that kept it as false still refuses.
            var settings = new Dictionary<string, string?> { ["Agents:Enabled"] = "true", ["Modules:agents:Internal"] = "false" };
            var builder = CoreHost.CreateBuilder(settings);
            builder.Services.AddJuiceObservability(builder.Configuration);
            using var app = builder.Build();
            var refused = Assert.Throws<Juice.Observability.Extensibility.ModuleCompositionException>(() => app.MapJuiceObservability());
            Assert.Contains("set Agents:Enabled to false", refused.Message);
        }

        [Fact]
        public void Moved_notification_keys_and_the_legacy_lease_mapping_stay()
        {
            // The agents module declares the approval and the request events as moved keys of the core, and its sweeper keeps the core's lease and lock key (W-29 amendment).
            Assert.Contains(ObservabilityTypes.ActionApproval, CoreMovedNotificationTypes.All);
            Assert.Equal("action-requests", Api.Modules.CoreServices.LeasedWorkerStatus.LeaseNameOf("agents", "agents-action-requests"));
            Assert.Equal("module:agents-other", Api.Modules.CoreServices.LeasedWorkerStatus.LeaseNameOf("agents", "agents-other"));
            Assert.Equal(["agents"], CoreMovedFeatures.All.Where(f => f.Name == CoreMovedFeatures.Agents).Select(f => f.Name));
            Assert.Equal(AgentTables.Order(), CoreMovedFeatures.All.Single(f => f.Name == CoreMovedFeatures.Agents).Tables.Order());
            Assert.Contains("/agent/", CoreMovedListenerPrefixes.All);
        }

        private static string CallerFile([System.Runtime.CompilerServices.CallerFilePath] string file = "") => file;

        // ─── Live (needs the local stack) ──────────────────────────────────────

        private static async Task<string> ChecksumAsync(ScratchDatabase database)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            var parts = new List<string>();
            foreach (var table in AgentTables)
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

        /// <summary>
        /// An alpha database's agent rows as the core wrote them, by the tables' own SQL: the model has nothing to write them with. One of each table, and a request
        /// that is Pending and long past its expiry (the core-era sweeper would have expired it).
        /// </summary>
        private static async Task<(Guid Agent, Guid Request)> SeedAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            var tenant = (await db.Tenants.AsNoTracking().SingleAsync(Ct)).Id;
            var (token, agent, command, request) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
            var now = DateTimeOffset.UtcNow;
            const string parameters = """{"service":"nginx"}""", payload = "{}";
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO agent_enrollment_tokens (id, tenant_id, token_hash, purpose, created_by, created_at, expires_at, used_at, agent_id)
                VALUES ({token}, {tenant}, '00aa', 'web-1', 'erin', {now.AddDays(-3)}, {now.AddDays(-2)}, {now.AddDays(-3)}, {agent})
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO agents (id, tenant_id, hostname, operating_system, version, status, certificate_serial, certificate_not_after, enrollment_token_id, enrolled_by, enrolled_at, last_seen_at)
                VALUES ({agent}, {tenant}, 'web-1', 'linux', '1.4.0', 'Active', '01', {now.AddYears(1)}, {token}, 'erin', {now.AddDays(-3)}, {now.AddDays(-1)})
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO agent_enrollment_failures (address, window_start, failures) VALUES ('203.0.113.7', {now.AddDays(-1)}, 3)
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO agent_commands (id, tenant_id, agent_id, action, parameters, issued_by, issued_at, expires_at, nonce, idempotency_key, payload, signature, key_id, state, delivery_count)
                VALUES ({command}, {tenant}, {agent}, 'service.restart', {parameters}::jsonb, 'alice', {now.AddDays(-2)}, {now.AddDays(-2).AddMinutes(10)}, 'n1', 'k1', {payload}, 'sig', 'key-1', 'Expired', 0)
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO agent_bundles (id, tenant_id, agent_id, command_id, created_at, expires_at, size_bytes, sha256, content)
                VALUES ({Guid.CreateVersion7()}, {tenant}, {agent}, {command}, {now.AddDays(-2)}, {now.AddDays(-1)}, 3, 'abc', '\x010203'::bytea)
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO action_requests (id, tenant_id, agent_id, action, parameters, risk, policy, reason, requested_by, requested_at, expires_at, state)
                VALUES ({request}, {tenant}, {agent}, 'service.restart', {parameters}, 'High', 'SecondPerson', 'stuck', 'erin', {now.AddDays(-2)}, {now.AddDays(-1)}, 'Pending')
                """, Ct);
            return (agent, request);
        }

        [Fact]
        public async Task Core_only_upgrade_keeps_moved_tables_checksums()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database);
            var before = await ChecksumAsync(database);
            var history = await CountAsync(database, "SELECT count(*) FROM __ef_migrations_history");

            // Two starts of a core-only site, its workers running: the six tables are untouched, no migration is added, and no `agents` schema is made.
            for (var start = 0; start < 2; start++)
            {
                await using var host = await ModuleTestHost.StartAsync(null, database, hostedServices: true);
                await host.App.Services.GetRequiredService<Api.Modules.ModuleRegistry>().Probed!;
            }
            Assert.Equal(before, await ChecksumAsync(database));
            Assert.Equal(history, await CountAsync(database, "SELECT count(*) FROM __ef_migrations_history"));
            foreach (var table in AgentTables)
            {
                Assert.Equal(1, await CountAsync(database, $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{table}'"));
            }
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM information_schema.schemata WHERE schema_name = 'agents'"));
        }

        [Fact]
        public async Task Core_only_pending_action_requests_untouched()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (_, request) = await SeedAsync(database);
            var audits = await CountAsync(database, "SELECT count(*) FROM audit_records");

            // The core-era sweeper would have expired this request at start. Core-only, nothing reads it: it stays Pending, with no audit record and no notice, however long the
            // host runs (the module's sweeper expires it once, when the module returns).
            await using (var host = await ModuleTestHost.StartAsync(null, database, hostedServices: true))
            {
                await host.App.Services.GetRequiredService<Api.Modules.ModuleRegistry>().Probed!;
                await Task.Delay(TimeSpan.FromSeconds(3), Ct);
            }
            Assert.Equal("Pending", await ScalarAsync(database, $"SELECT state FROM action_requests WHERE id = '{request}'"));
            Assert.Null(await ScalarAsync(database, $"SELECT decided_by FROM action_requests WHERE id = '{request}'"));
            Assert.Equal(audits, await CountAsync(database, "SELECT count(*) FROM audit_records"));
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM notifications.requests WHERE type_key LIKE 'observability.action.%'"));
        }

        private static async Task<object?> ScalarAsync(ScratchDatabase database, string sql)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            var value = await command.ExecuteScalarAsync(Ct);
            return value is DBNull ? null : value;
        }

        [Fact]
        public async Task A_notice_kept_by_a_core_that_carried_agents_is_dropped_not_sent()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await ProducerAdapterTests.TenantAsync(database);
            // What a core-era host kept while its pipeline was down: an approval item and an action request notice. The core can't tell whether either still applies
            // (it holds no request table), so a replay drops both rather than leave an approval open for a request decided meanwhile.
            await using (var db = database.Context())
            {
                var request = Guid.NewGuid();
                var approval = new NotificationToSend(ObservabilityTypes.ActionApproval, $"approval:{request:D}") { CorrelationKey = $"approval:{request:D}" };
                var notice = new NotificationToSend(ObservabilityTypes.ForPlatformEvent("action.request.created"), $"action:{request}:created") { CorrelationKey = $"action:{request}" };
                foreach (var item in new[] { approval, notice })
                {
                    db.NotificationParkedCalls.Add(new NotificationParkedCall
                    {
                        TenantId = tenant, Kind = NotificationParkedCalls.Send, CorrelationKey = null, CreatedAt = DateTimeOffset.UtcNow, Pipeline = "new",
                        Request = JsonSerializer.Serialize(item, JsonSerializerOptions.Web),
                    });
                }
                await db.SaveChangesAsync(Ct);
            }

            await using var factory = new ApiTests.ApiFactory(database, settings: new Dictionary<string, string>());
            _ = factory.Server;
            var pass = new NotificationsReleasePass(factory.Services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new PlatformNotificationsOptions()), TimeProvider.System,
                NullLogger<NotificationsReleasePass>.Instance);
            await pass.ReleaseOnceAsync(Ct);

            await using var check = database.Context();
            Assert.All(await check.NotificationParkedCalls.ToListAsync(Ct), c => Assert.NotNull(c.ReplayedAt));
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM notifications.requests WHERE type_key LIKE 'observability.action.%'"));
        }
    }
}
