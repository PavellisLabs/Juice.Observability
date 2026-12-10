using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Observability.Api.Modules;
using Juice.Observability.Api.Modules.ModuleData;
using Juice.Observability.Tests.Modules;
using Juice.Observability.Tests.ModuleData;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.Rum
{
    /// <summary>
    /// The <c>rum</c> module (RUM-0 A): composed only with <c>Rum:Enabled</c>; off, the platform answers, routes and migrates exactly as before; on, it lists its
    /// manifest and the <c>rum.storage</c> capability and keeps its schema across turning it off and on.
    /// </summary>
    [Trait("Milestone", "RUM-0")]
    public sealed class RumModuleTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly Dictionary<string, string?> On = new() { ["Rum:Enabled"] = "true" };

        private static async Task<JsonArray> ModulesAsync(ModuleTestHost host, string? tenant = "")
        {
            using var client = host.As("viewer", tenant);
            return JsonNode.Parse(await client.GetStringAsync("/api/v1/modules", Ct))!["items"]!.AsArray();
        }

        private static string BuiltinPath([System.Runtime.CompilerServices.CallerFilePath] string here = "")
            => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "console", "projects", "juice-js", "observability", "src", "lib", "modules", "builtin-manifests.json"));

        /// <summary>What the Console pins: the served modules without their versions and capabilities.</summary>
        private static JsonArray Pinned(JsonArray served) => new(served.Select(item => (JsonNode)new JsonObject
        {
            ["name"] = item!["name"]!.DeepClone(), ["displayName"] = item["displayName"]!.DeepClone(), ["kind"] = item["kind"]!.DeepClone(), ["console"] = item["console"]!.DeepClone(),
        }).ToArray());

        private static Task<long> CountAsync(ScratchDatabase database, string sql) => ModuleDataTests.CountAsync(database, sql);

        private const string RumSchema = "SELECT count(*) FROM information_schema.schemata WHERE schema_name = 'rum'";

        [Fact]
        public async Task Rum_off_composes_no_module_no_schema_no_routes()
        {
            foreach (var settings in new Dictionary<string, string?>[] { new(), new() { ["Rum:Enabled"] = "false" } })
            {
                using var app = CoreHost.Build(settings: settings);
                var registry = app.Services.GetRequiredService<ModuleRegistry>();
                Assert.Equal(["core", "integrations"], registry.Entries.Select(e => e.Info.Name));
                Assert.DoesNotContain(app.Services.GetServices<ModuleDataRegistration>(), r => r.Module == "rum");
                Assert.DoesNotContain(CoreHost.Routes(app), r => r.Contains("/rum", StringComparison.OrdinalIgnoreCase) || r.Contains("browser", StringComparison.OrdinalIgnoreCase));
            }

            // /modules is the pinned pre-RUM answer (builtin-manifests.json).
            await using var host = await ModuleTestHost.StartAsync();
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(BuiltinPath()))!["items"], Pinned(await ModulesAsync(host))));
        }

        [Fact]
        public void Rum_on_adds_the_registration_and_read_routes_and_the_rum_gateway_worker()
        {
            using var off = CoreHost.Build();
            using var on = CoreHost.Build(settings: On);
            const string registrations = "/api/v1/tenants/{tenantId:guid}/rum/registrations";
            string[] added =
            [
                $"DELETE {registrations}/{{sourceId:guid}}/keys/{{keyId:guid}}", $"GET {registrations}", $"POST {registrations}",
                $"POST {registrations}/{{sourceId:guid}}/keys", $"PUT {registrations}/{{sourceId:guid}}",
            ];
            var routes = CoreHost.Routes(on).Except(CoreHost.Routes(off)).ToList();
            // Under the core's read policy, as every tenant route; the registration endpoints check the admin role themselves.
            Assert.Equal(added.Select(r => r + " | platform.read | -").Order(StringComparer.Ordinal),
                routes.Where(r => r.Contains("/rum/registrations", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
            // The Browser views' reads (RUM-4): GET only, under the module's tenant group with the read policy.
            var reads = routes.Where(r => !r.Contains("/rum/registrations", StringComparison.Ordinal)).ToList();
            Assert.Equal(["/api", "/api/templates", "/apps", "/errors", "/errors/{group}", "/pages", "/pages/api", "/vitals"],
                reads.Select(r => r.Split(' ', 3)[1][(CoreHost.TenantPrefix + "rum").Length..]).Order(StringComparer.Ordinal));
            Assert.All(reads, r => Assert.StartsWith($"GET {CoreHost.TenantPrefix}rum/", r, StringComparison.Ordinal));
            Assert.All(reads, r => Assert.Contains("platform.read", r, StringComparison.Ordinal));
            Assert.Empty(CoreHost.Routes(off).Except(CoreHost.Routes(on)));
            Assert.Contains(on.Services.GetServices<Juice.Observability.Extensibility.LeasedWorkerRegistration>(), w => w is { Module: "rum", Name: "rum-gateway", Enabled: true });
            var registration = Assert.Single(on.Services.GetServices<ModuleDataRegistration>(), r => r.Module == "rum");
            Assert.Equal("rum", registration.Schema);
        }

        [Fact]
        public void A_raw_row_cap_of_zero_is_refused_it_would_lift_the_cap()
        {
            using var host = CoreHost.Build(settings: new Dictionary<string, string?>(On) { ["Rum:RawMaxRowsToRead"] = "0" });
            var error = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(
                () => host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Juice.Observability.Api.Rum.RumOptions>>().Value);
            Assert.Contains("Rum:RawMaxRowsToRead", error.Message);
        }

        [Fact]
        public async Task Rum_on_lists_module_manifest_and_capability()
        {
            await using var host = await ModuleTestHost.StartAsync(settings: On);
            var items = await ModulesAsync(host);
            Assert.Equal(["core", "integrations", "rum"], items.Select(i => (string)i!["name"]!));
            var rum = items.Single(i => (string)i!["name"]! == "rum")!;
            Assert.Equal(("Browser RUM", "module"), ((string)rum["displayName"]!, (string)rum["kind"]!));
            var expected = JsonNode.Parse("""
                {
                  "package": "@juice-js/observability",
                  "routes": [{ "path": "browser", "policy": null }, { "path": "browser/:view", "policy": null }, { "path": "browser/:view/:id", "policy": null }],
                  "menu": [{ "key": "browser", "label": "Browser", "route": "browser", "icon": "web", "policy": null, "order": 80 }]
                }
                """);
            Assert.True(JsonNode.DeepEquals(expected, rum["console"]), rum["console"]!.ToJsonString());

            // No ClickHouse behind this host: the probe fails, and reads unavailable.
            var capability = Assert.Single(rum["capabilities"]!.AsArray())!;
            Assert.Equal(("rum.storage", "unavailable", false), ((string)capability["key"]!, (string)capability["state"]!, (bool)capability["enabled"]!));
        }

        [Fact]
        public async Task Rum_storage_follows_the_rum_tables_on_the_stack()
        {
            LocalStack.RequireAvailable();
            var tables = long.Parse((await LocalStack.ClickHouseAsync(
                "SELECT count() FROM system.tables WHERE database = 'rum' AND name IN ('rum_traces', 'rum_logs', 'rum_rollup_1m')")).Trim());
            await using var host = await ModuleTestHost.StartAsync(settings: new Dictionary<string, string?>(On)
            {
                ["ClickHouse:ConnectionString"] = LocalStack.ClickHouseReader, ["ClickHouse:CaFile"] = LocalStack.CaFile,
            });
            var capability = (await ModulesAsync(host)).Single(i => (string)i!["name"]! == "rum")!["capabilities"]![0]!;
            // Without the rum compose profile the tables are missing: a configuration matter, not a failure.
            Assert.Equal(tables == 3 ? ("available", (string?)null) : ("unavailable", "config"), ((string)capability["state"]!, (string?)capability["reason"]));
        }

        [Fact]
        public async Task Rum_off_creates_no_schema_and_on_creates_it()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using (await ModuleTestHost.StartAsync(database: database, hostedServices: true))
            {
            }
            Assert.Equal(0, await CountAsync(database, RumSchema));
            await using (await ModuleTestHost.StartAsync(database: database, hostedServices: true, settings: On))
            {
            }
            Assert.Equal(3, await CountAsync(database,
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'rum' AND table_name IN ('registrations', 'app_keys', 'route_templates')"));
        }

        [Fact]
        public async Task Two_hosts_starting_with_rum_on_create_schema_once()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var hosts = await Task.WhenAll(
                ModuleTestHost.StartAsync(database: database, hostedServices: true, settings: On),
                ModuleTestHost.StartAsync(database: database, hostedServices: true, settings: On));
            try
            {
                Assert.Equal(1, await CountAsync(database, RumSchema));
                Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM rum.__ef_migrations_history"));
            }
            finally
            {
                foreach (var host in hosts)
                {
                    await host.DisposeAsync();
                }
            }
        }

        [Fact]
        public async Task Enable_disable_enable_keeps_rum_rows()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using (await ModuleTestHost.StartAsync(database: database, hostedServices: true, settings: On))
            {
            }
            var (tenant, source) = (Guid.Parse(LocalStack.TenantKey), Guid.CreateVersion7());
            await ExecuteAsync(database, $"""
                INSERT INTO rum.route_templates (tenant_id, source_id, template, first_seen, last_seen) VALUES ('{tenant}', '{source}', '/cart/:id', now(), now());
                """);
            await using (await ModuleTestHost.StartAsync(database: database, hostedServices: true))
            {
            }
            Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM rum.route_templates"));
            await using (await ModuleTestHost.StartAsync(database: database, hostedServices: true, settings: On))
            {
            }
            Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM rum.route_templates"));
            Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM rum.__ef_migrations_history"));
        }

        [Fact]
        public async Task Other_tenant_sees_same_modules_answer_and_no_rum_rows()
        {
            await using var host = await ModuleTestHost.StartAsync(settings: On);
            var own = await ModulesAsync(host);
            var other = await ModulesAsync(host, tenant: Guid.CreateVersion7().ToString());
            var none = await ModulesAsync(host, tenant: null);
            Assert.True(JsonNode.DeepEquals(own, other));
            Assert.True(JsonNode.DeepEquals(own, none));
            // The Browser views' reads and the registrations sit under the tenant route group only: the core's tenant filter answers another tenant's id (the stack test asserts its 403).
            Assert.All(CoreHost.Routes(host.App).Where(r => r.Contains("/rum", StringComparison.OrdinalIgnoreCase)),
                r => Assert.Contains($" {CoreHost.TenantPrefix}rum/", r, StringComparison.Ordinal));
        }

        private static async Task ExecuteAsync(ScratchDatabase database, string sql)
        {
            await using var connection = new Npgsql.NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }
    }
}
