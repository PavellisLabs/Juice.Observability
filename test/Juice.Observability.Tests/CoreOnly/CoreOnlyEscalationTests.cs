using System.Net;
using System.Reflection;
using System.Text.Json;
using Juice.Notifications.Api.Contracts;
using Juice.Notifications.Embedded;
using Juice.Observability.Api;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Notifications;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Juice.Observability.Tests.CoreOnly
{
    /// <summary>
    /// The core with its escalation selection and chat gone (core 2.0 M5 D3, W-29): the model has no <c>escalation_policies</c> entity and no migration was added, the
    /// historical migrations stay, a site with no escalation module starts, fires alerts and leaves the table and its rows as they were, a provisioning file naming a Slack or Teams
    /// integration is kept and read unavailable, and the pipeline's escalation policy page is not offered. The escalation module (Pro) adopts the table as it is.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class CoreOnlyEscalationTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private const string Table = "escalation_policies";

        /// <summary>The migrations that made and changed the table: they stay, so a migrated database always has it.</summary>
        private static readonly string[] Historical = ["_NotificationsAndIncidents", "_RemoveLegacyNotifications"];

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
            // The hand-edited snapshot and the model agree: no migration is needed for taking the entity out of the model.
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.DoesNotContain(db.Model.GetEntityTypes(), e => e.GetTableName() == Table);
            Assert.DoesNotContain(db.Model.GetEntityTypes().SelectMany(e => e.GetForeignKeys()), k => k.PrincipalEntityType.GetTableName() == Table);
        }

        [Fact]
        public void No_core_migration_was_added_and_the_historical_ones_stay_and_none_after_them_touches_the_table()
        {
            using var db = Offline();
            var assembly = db.GetService<IMigrationsAssembly>();
            Assert.All(Historical, suffix => Assert.Contains(assembly.Migrations.Keys, id => id.EndsWith(suffix, StringComparison.Ordinal)));
            foreach (var (id, type) in assembly.Migrations.Where(m => !Historical.Any(h => m.Key.EndsWith(h, StringComparison.Ordinal))))
            {
                Assert.False(id.Contains("Escalation", StringComparison.Ordinal), $"{id} is about escalation");
                var migration = assembly.CreateMigration(type, "Npgsql.EntityFrameworkCore.PostgreSQL");
                foreach (var operation in migration.UpOperations.Concat(migration.DownOperations))
                {
                    Assert.DoesNotContain(TablesOf(operation), table => table == Table);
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
        public void No_escalation_types_in_core_assemblies()
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name?.StartsWith("Juice.Observability.", StringComparison.Ordinal) == true
                && a.GetName().Name != "Juice.Observability.Tests" && !a.GetName().Name!.EndsWith(".TestPlugins", StringComparison.Ordinal)).Concat(
                [typeof(PlatformDbContext).Assembly, typeof(Api.PlatformExtensions).Assembly, typeof(PlatformSampler).Assembly, typeof(Rules.RuleDefinition).Assembly, typeof(Juice.Observability.Extensibility.ModuleInfo).Assembly,
                 typeof(ObservabilityTypes).Assembly]).Distinct().ToList();
            Assert.NotEmpty(assemblies);
            var found = assemblies.SelectMany(a => a.GetTypes())
                .Where(t => t.Namespace != "Juice.Observability.Data.Migrations")   // the historical migrations stay
                .Where(t => t.Name.StartsWith("EscalationPolicy", StringComparison.Ordinal) || t.Name.StartsWith("EscalationSelection", StringComparison.Ordinal)
                    || t.Name.StartsWith("BuiltInEscalation", StringComparison.Ordinal))
                .Select(t => t.FullName).ToList();
            Assert.Empty(found);
            // The seam stays: the module's selector and the pipeline's policy read are the contract the escalation module builds on.
            Assert.NotNull(typeof(Juice.Observability.Extensibility.IAlertEscalationSelector));
            Assert.NotNull(typeof(IPipelineEscalationPolicies));
            // No chat provider: the notification assembly doesn't reference the package, and the project doesn't ask for it.
            Assert.DoesNotContain(typeof(ObservabilityTypes).Assembly.GetReferencedAssemblies(), r => r.Name == "Juice.Notifications.Providers.Chat");
            Assert.DoesNotContain("Providers.Chat", File.ReadAllText(Path.Combine(Root(), "src", "Juice.Observability.Notifications", "Juice.Observability.Notifications.csproj")), StringComparison.Ordinal);
        }

        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string here = "")
        {
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(here)!); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) return dir.FullName;
            }
            throw new InvalidOperationException("repository root not found");
        }

        private static string CallerFile([System.Runtime.CompilerServices.CallerFilePath] string file = "") => file;

        [Fact]
        public void Core_routes_and_hosted_services_equal_base_minus_escalation_lines()
        {
            // The snapshots are the base's (CompositionSnapshotTests pins the host to them): the only difference is that the escalation policy lines are gone, the core's and the
            // pipeline's admin page's (N1).
            var here = Path.GetDirectoryName(CallerFile())!;
            foreach (var file in new[] { "core-routes.snapshot.txt", "hosted-services.snapshot.txt" })
            {
                var lines = File.ReadAllLines(Path.Combine(here, "..", "Modules", file));
                Assert.DoesNotContain(lines, l => l.Contains("escalation", StringComparison.OrdinalIgnoreCase));
                Assert.NotEmpty(lines);
            }
            using var app = CoreHost.Build();
            Assert.DoesNotContain(CoreHost.Routes(app), r => r.Contains("escalation", StringComparison.OrdinalIgnoreCase));
            // The pipeline's other admin pages are still mapped.
            Assert.Contains(CoreHost.Routes(app), r => r.Contains("/notifications/api/v1/tenants/{tenantId:guid}/routes", StringComparison.Ordinal));
        }

        [Fact]
        public void The_core_menu_and_manifest_have_no_escalation_page()
        {
            Assert.DoesNotContain(Api.Modules.InternalConsoleManifests.Core.Routes, r => r.Path == "escalation");
            Assert.DoesNotContain(Api.Modules.InternalConsoleManifests.Core.Menu, m => m.Key == "escalation");
            Assert.DoesNotContain("escalation-policies", Api.Modules.CoreRouteSegments.All);
        }

        [Fact]
        public void The_alert_types_keep_their_escalate_step_and_hold_no_chat_template()
        {
            // The workflow is identical in both distributions: only the module's selector sets the label (core 2.0 M5, W-29).
            foreach (var type in ObservabilityTypes.Core())
            {
                if (type.Key == ObservabilityTypes.AlertFiring)
                {
                    Assert.Contains("policyFrom", type.Workflow!.Value.GetRawText(), StringComparison.Ordinal);
                    Assert.Contains($"labels.{ObservabilityTypes.EscalationPolicyLabel}", type.Workflow!.Value.GetRawText(), StringComparison.Ordinal);
                }
                Assert.False(type.Templates!.Value.TryGetProperty("slack", out _) || type.Templates.Value.TryGetProperty("teams", out _));
            }
        }

        // ─── Live (needs the local stack) ──────────────────────────────────────

        private static async Task<string> ChecksumAsync(ScratchDatabase database)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand($"SELECT md5(coalesce((SELECT string_agg(t::text, '|' ORDER BY t::text) FROM {Table} t), ''))", connection);
            return (string)(await command.ExecuteScalarAsync(Ct))!;
        }

        private static async Task<long> CountAsync(ScratchDatabase database, string sql)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
        }

        [Fact]
        public async Task Core_only_upgrade_keeps_moved_tables_checksums()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using (var seed = database.Context())
            {
                var tenant = (await seed.Tenants.AsNoTracking().SingleAsync(Ct)).Id;
                await MovedRows.AddEscalationPolicyAsync(seed, tenant, "pager", Ct);
                await MovedRows.AddEscalationPolicyAsync(seed, tenant, "off-hours", Ct, enabled: false);
            }
            var before = await ChecksumAsync(database);
            var history = await CountAsync(database, "SELECT count(*) FROM __ef_migrations_history");

            // Two starts of a core-only site, its workers running: the table is untouched, no migration is added, and no `escalation` schema is made.
            for (var start = 0; start < 2; start++)
            {
                await using var host = await ModuleTestHost.StartAsync(null, database, hostedServices: true);
                await host.App.Services.GetRequiredService<Api.Modules.ModuleRegistry>().Probed!;
            }
            Assert.Equal(before, await ChecksumAsync(database));
            Assert.Equal(2, await CountAsync(database, $"SELECT count(*) FROM {Table}"));
            Assert.Equal(history, await CountAsync(database, "SELECT count(*) FROM __ef_migrations_history"));
            Assert.Equal(1, await CountAsync(database, $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{Table}'"));
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM information_schema.schemata WHERE schema_name = 'escalation'"));
        }

        [Fact]
        public async Task Core_only_selection_rows_are_never_read_so_an_alert_names_no_policy()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            // A selection that matches everything, in a pipeline that has the policy: the core-era host would have labelled the firing with it. Core-only, nothing reads the row.
            await using (var seed = database.Context())
            {
                await MovedRows.AddEscalationPolicyAsync(seed, (await seed.Tenants.AsNoTracking().SingleAsync(Ct)).Id, "pager", Ct);
            }
            var before = await ChecksumAsync(database);
            await using var factory = ProducerAdapterTests.Factory(database);
            _ = factory.Server;
            await ProducerAdapterTests.PipelinePolicyAsync(factory, "pager");
            var (_, transition) = await ProducerAdapterTests.FireAsync(database);

            await ProducerAdapterTests.PlanAsync(factory, database, transition);

            Assert.False(Assert.Single(await ProducerAdapterTests.RequestsAsync(database)).Labels.ContainsKey(ObservabilityTypes.EscalationPolicyLabel));
            Assert.Equal(before, await ChecksumAsync(database));
        }

        [Fact]
        public async Task Core_only_unclaimed_lists_escalation_while_the_table_holds_rows_and_logs_once()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using (var seed = database.Context())
            {
                await MovedRows.AddEscalationPolicyAsync(seed, (await seed.Tenants.AsNoTracking().SingleAsync(Ct)).Id, "pager", Ct);
            }
            var capture = new LogCapture();
            await using var host = await ModuleTestHost.StartAsync(b => b.Services.AddSingleton<ILoggerProvider>(capture), database);
            await host.App.Services.GetRequiredService<Api.Modules.ModuleRegistry>().Probed!;

            Assert.Equal(["escalation"], (await CoreServices.CompositionTests.UnclaimedAsync(host))!);
            Assert.Single(capture.At(LogLevel.Warning).Where(e => e.Category.EndsWith("MovedFeatureProbe", StringComparison.Ordinal)), e => e.Message.Contains("holds escalation data", StringComparison.Ordinal));
        }

        /// <summary>The settings of a host whose pipeline stages run quickly and that logs at Debug, so what the engine says about a missing label is captured.</summary>
        private static Dictionary<string, string> Running(string? provisioning = null)
        {
            var settings = new Dictionary<string, string>
            {
                ["Notifications:Stages:Planner:Poll"] = "00:00:00.200", ["Notifications:Stages:DeliveryPlanner:Poll"] = "00:00:00.200", ["Notifications:Stages:Dispatcher:Poll"] = "00:00:00.200",
                ["Notifications:Stages:Escalation:Poll"] = "00:00:00.200", ["Notifications:ReleasePassInterval"] = "00:00:01", ["Notifications:HoldPassInterval"] = "01:00:00",
                ["Logging:LogLevel:Default"] = "Debug",
            };
            if (provisioning is not null)
            {
                settings["Notifications:Provisioning:Path"] = provisioning;
            }
            return settings;
        }

        [Fact]
        public async Task Core_only_alert_fires_without_escalation_no_warning()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var logs = new LogCapture();
            // The pipeline's stages run: the firing's workflow reaches its escalate step, which reads a label the core never sets (N4: the engine says so at Debug, not Warning).
            await using var factory = new ApiTests.ApiFactory(database, settings: Running(), services: services => services.AddSingleton<ILoggerProvider>(logs));
            _ = factory.Server;
            var (_, transition) = await ProducerAdapterTests.FireAsync(database);

            await ProducerAdapterTests.PlanAsync(factory, database, transition);

            // The request is the firing, with no escalation policy label.
            Assert.False(Assert.Single(await ProducerAdapterTests.RequestsAsync(database)).Labels.ContainsKey(ObservabilityTypes.EscalationPolicyLabel));
            // The engine ran the escalate step and said, at Debug, that the notification has no policy: the proof the step was reached, so the absence of a warning means something.
            await ProvisionedHost.WaitAsync(() => logs.At(LogLevel.Debug).Any(e => e.Message.Contains("has no escalation policy", StringComparison.Ordinal)), "the engine to reach the escalate step");
            // No warning or error about escalation, from the core or the engine, while the alert fires and sends.
            Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Warning && e.Message.Contains("escalat", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Warning && e.Message.Contains("policy", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task Core_only_start_with_chat_rows_ready()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            const string variable = "JUICE_D3_CHAT_URL";
            Environment.SetEnvironmentVariable(variable, "https://hooks.slack.com/services/T0D3/B0D3/d3secret");
            // A provisioning file as a site that used chat has it: a Slack and a Teams integration, their secret URLs behind addressRef.
            await using var file = ProvisionedHost.WriteIntegrations(new Dictionary<string, object>
            {
                ["slack"] = new { channel = "slack", kind = "slack-webhook", settings = new { }, targets = new Dictionary<string, object> { ["ops"] = new { addressRef = $"env:{variable}" } } },
                ["teams"] = new { channel = "teams", kind = "teams-workflow", settings = new { }, targets = new Dictionary<string, object> { ["ops-teams"] = new { addressRef = $"env:{variable}" } } },
            });
            await using var factory = new ApiTests.ApiFactory(database, settings: Running(file.Path));
            using var client = factory.CreateClient();

            // Ready (200), though no provider sends either channel: the rows are kept, not refused, and the pipeline started.
            using var ready = await client.GetAsync("/health/ready", Ct);
            var readiness = await ready.Content.ReadAsStringAsync(Ct);
            Assert.True(ready.StatusCode == HttpStatusCode.OK, readiness + " | " + factory.Services.GetRequiredService<PipelineStart>().Failure);
            // Degraded, not healthy: two enabled integrations have no provider (a warning for the host's readiness, never a reason to be unready).
            Assert.Equal("Degraded", readiness);
            Assert.Null(factory.Services.GetRequiredService<PipelineStart>().Failure);
            Assert.Equal(2, await CountAsync(database, "SELECT count(*) FROM notifications.integrations WHERE channel IN ('slack', 'teams')"));

            // Read as unavailable ("provider not installed") by the pipeline's admin API.
            var (_, _, admin, _) = await Caller.AllAsync(client, database);
            var tenant = Discovery.PlatformOptions.TenantId(LocalStack.TenantKey);
            var integrations = await Caller.JsonAsync(await admin.GetAsync($"/notifications/api/v1/tenants/{tenant}/integrations"));
            var items = integrations.ValueKind == JsonValueKind.Object ? integrations.GetProperty("items") : integrations;
            var chat = items.EnumerateArray().Where(i => i.GetProperty("channel").GetString() is "slack" or "teams").ToList();
            Assert.Equal(2, chat.Count);
            Assert.All(chat, i => Assert.False(i.GetProperty("available").GetBoolean()));
        }

        [Fact]
        public async Task Core_only_escalation_policy_page_is_not_offered_and_its_endpoints_are_404()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database);
            using var client = factory.CreateClient();
            var (_, _, admin, _) = await Caller.AllAsync(client, database);
            var tenant = Discovery.PlatformOptions.TenantId(LocalStack.TenantKey);

            var access = await Caller.JsonAsync(await admin.GetAsync("/notifications/api/v1/access"));
            var pages = access.GetProperty("pages").EnumerateArray().Select(p => p.GetString()!).ToList();
            Assert.Equal(AdminPages.Embedded.Where(p => p != AdminPages.EscalationPolicies), pages);
            // Not mapped: 404, for a reader and for a change (and not the 403 of a mapped page).
            var asked = new List<string>
            {
                $"GET {(int)(await admin.GetAsync($"/notifications/api/v1/tenants/{tenant}/escalation-policies")).StatusCode}",
                // A change is no more handled than a read (a 404, or the 405 of a path whose siblings are mapped; never the 403 or the 2xx of a mapped page).
                $"PUT {((int)(await admin.PutAsync($"/notifications/api/v1/tenants/{tenant}/escalation-policies/pager", new { })).StatusCode) is 404 or 405}",
                // The core's own selection endpoints are gone too.
                $"GET core {(int)(await admin.GetAsync($"/api/v1/tenants/{tenant}/escalation-policies")).StatusCode}",
            };
            Assert.Equal(["GET 404", "PUT True", "GET core 404"], asked);
            // The other pages are there.
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/notifications/api/v1/tenants/{tenant}/routes")).StatusCode);
        }

        [Fact]
        public async Task A_host_with_the_escalation_selector_maps_the_policy_page_and_lists_it_and_without_it_404()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = Discovery.PlatformOptions.TenantId(LocalStack.TenantKey);
            var policies = $"/notifications/api/v1/tenants/{tenant}/escalation-policies";

            // With the module that took escalation over: the route is mapped, /access lists the page, the read answers 200.
            await using (var with = await ModuleTestHost.StartAsync(b => b.AddObservabilityModule<M5Seams.EscalationStub>(), database, hostedServices: true))
            {
                var admin = with.As("admin");
                var access = await Caller.JsonAsync(await admin.GetAsync("/notifications/api/v1/access"));
                Assert.Equal(AdminPages.Embedded, access.GetProperty("pages").EnumerateArray().Select(p => p.GetString()!).ToList());
                Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(policies)).StatusCode);
            }

            // Without it: not listed, 404.
            await using (var without = await ModuleTestHost.StartAsync(compose: null, database, hostedServices: true))
            {
                var admin = without.As("admin");
                var access = await Caller.JsonAsync(await admin.GetAsync("/notifications/api/v1/access"));
                Assert.DoesNotContain("escalation-policies", access.GetProperty("pages").EnumerateArray().Select(p => p.GetString()));
                Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(policies)).StatusCode);
            }
        }

        [Fact]
        public void Embedded_options_carry_the_core_only_pages_and_optional_channels()
        {
            // What AddPlatformNotifications gives the pipeline: no escalation page, the chat channels optional. The seam is the registered options object.
            var builder = CoreHost.CreateBuilder();
            builder.Services.AddJuiceObservability(builder.Configuration);
            var options = (NotificationsEmbeddedOptions)builder.Services.Single(s => s.ServiceType == typeof(NotificationsEmbeddedOptions)).ImplementationInstance!;
            Assert.DoesNotContain(AdminPages.EscalationPolicies, options.AdminPages);
            Assert.Equal(["slack", "teams"], options.OptionalChannels.Order());
            _ = JsonSerializer.Serialize(options.AdminPages);
        }
    }
}
