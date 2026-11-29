using System.Globalization;
using System.Text.Json;
using Juice.Observability.Api;
using Juice.Observability.Api.Modules;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Slos;
using Juice.Observability.Tests.ModuleData;
using Juice.Observability.Tests.Modules;
using Juice.Observability.Tests.Workers;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static Juice.Observability.Tests.ProducerAdapterTests;

namespace Juice.Observability.Tests.CoreServices
{
    /// <summary>
    /// The core seams an external module takes a feature over through (core 2.0 M4, W-28), on the local stack: the platform tenant's directory, its telemetry, its
    /// managed rules and alerts, its audit and change records written with the module's own, and what a core-only site says about data it holds with no module.
    /// </summary>
    [Trait("Milestone", "C2-M4")]
    public sealed class CoreServiceTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly string Burn = AlertSourceKeys.Key(External.Name, External.Template);

        private static Dictionary<string, string?> Settings(params (string Key, string Value)[] extra)
        {
            var all = new Dictionary<string, string?>(CompositionTests.SwitchOff);
            foreach (var (key, value) in extra)
            {
                all[key] = value;
            }
            return all;
        }

        /// <summary>The core with <c>Modules:slos:Internal=false</c> and an external <c>slos</c> module (or what <paramref name="compose"/> adds).</summary>
        private static Task<ModuleTestHost> HostAsync(ScratchDatabase database, Action<WebApplicationBuilder>? compose = null, bool hosted = false, Dictionary<string, string?>? settings = null)
            => ModuleTestHost.StartAsync(compose ?? (Action<WebApplicationBuilder>)(b => b.AddObservabilityModule<ExternalSlos>()), database, hosted, settings ?? Settings());

        private static IManagedAlertRules Rules(AsyncServiceScope scope, string key) => scope.ServiceProvider.GetRequiredKeyedService<IManagedAlertRules>(key);

        private static IModuleSystemWrites Writes(AsyncServiceScope scope, string module = External.Name) => scope.ServiceProvider.GetRequiredKeyedService<IModuleSystemWrites>(module);

        /// <summary>The three burn rules as the 1.x core wrote them (the same numbers, and the cooldown its short windows give).</summary>
        private static IReadOnlyList<ManagedRuleSpec> Burns() => [.. SloBurnAlerts.All.Select(a => new ManagedRuleSpec(a.RuleKey, a.Name, a.Severity == AlertSeverity.Critical ? "critical" : "warning",
            SloBudget.BurnWindows.Single(w => w.Name == a.Long).Length, a.Rate, a.Rate, 1,
            JsonDocument.Parse($"{{\"cooldown\":\"{SloBurnAlerts.Cooldown(a).ToString("c", CultureInfo.InvariantCulture)}\"}}").RootElement))];

        private static async Task<(int Rules, int Creates, int Updates, int Changes)> CountsAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            return (await db.Rules.CountAsync(r => r.ManagedBy == ManagedBy.Platform, Ct), await db.AuditRecords.CountAsync(a => a.Operation == "rule.create", Ct),
                await db.AuditRecords.CountAsync(a => a.Operation == "rule.update", Ct), await db.ChangeEvents.CountAsync(c => c.Actor == "platform", Ct));
        }

        // ── Managed rules ──────────────────────────────────────────────────────

        [Fact]
        public async Task Ensure_creates_then_second_call_writes_nothing()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);

            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var result = await Rules(scope, Burn).EnsureAsync(Burns(), Ct);
                Assert.Equal((3, 0), (result.Created, result.Updated));
                Assert.Empty(result.Conflicts);
                // Flushed in the scope's transaction, committed by the module's save: nothing else sees it before.
                Assert.Equal((0, 0, 0, 0), await CountsAsync(database));
                await Writes(scope).SaveAsync(Ct);
            }
            Assert.Equal((3, 3, 0, 3), await CountsAsync(database));

            await using (var db = database.Context())
            {
                var created = await db.AuditRecords.AsNoTracking().Where(a => a.Operation == "rule.create").ToListAsync(Ct);
                Assert.All(created, a =>
                {
                    Assert.Equal(("platform", host.TenantId, "rule", "SloBurn", "slos"), (a.Actor, a.TenantId, a.TargetType, a.Metadata["template"], a.Metadata["module"]));
                    Assert.Contains(a.TargetId, SloBurnRules.Keys);
                });
                Assert.Equal(3, await db.Rules.CountAsync(r => r.TenantId == host.TenantId && r.Template == RuleTemplate.SloBurn && r.Enabled, Ct));
            }

            // Nothing differs: not one record more, not even an audit record.
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var again = await Rules(scope, Burn).EnsureAsync(Burns(), Ct);
                Assert.Equal((0, 0), (again.Created, again.Updated));
                await Writes(scope).SaveAsync(Ct);
            }
            Assert.Equal((3, 3, 0, 3), await CountsAsync(database));
        }

        [Fact]
        public async Task Ensure_on_14_rows_hash_equal_no_update_audit()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            // The burn rules as 1.4 wrote them, by the 1.x code that is still here.
            Dictionary<string, string> before;
            await using (var db = database.Context())
            {
                await SloBurnAlerts.EnsureRulesAsync(db, await TenantAsync(database), DateTimeOffset.UtcNow, [], Ct);
                await db.SaveChangesAsync(Ct);
                before = await db.Rules.AsNoTracking().ToDictionaryAsync(r => r.Key, r => r.DefinitionHash, Ct);
            }
            Assert.Equal(3, before.Count);
            var counts = await CountsAsync(database);
            await using var host = await HostAsync(database);

            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var result = await Rules(scope, Burn).EnsureAsync(Burns(), Ct);
                Assert.Equal((0, 0), (result.Created, result.Updated));
                await Writes(scope).SaveAsync(Ct);
            }

            // The same definitions, so the same hashes, and no rule.update or any other record.
            Assert.Equal(counts, await CountsAsync(database));
            await using var after = database.Context();
            Assert.Equal(before, await after.Rules.AsNoTracking().ToDictionaryAsync(r => r.Key, r => r.DefinitionHash, Ct));
        }

        [Fact]
        public async Task Ensure_re_enables_a_platform_rule_set_aside_and_audits_the_update()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using (var db = database.Context())
            {
                await SloBurnAlerts.EnsureRulesAsync(db, await TenantAsync(database), DateTimeOffset.UtcNow, [], Ct);
                await db.SaveChangesAsync(Ct);
                (await db.Rules.SingleAsync(r => r.Key == SloBurnRules.SlowBurn, Ct)).Enabled = false;
                await db.SaveChangesAsync(Ct);
            }
            await using var host = await HostAsync(database);
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var result = await Rules(scope, Burn).EnsureAsync(Burns(), Ct);
                Assert.Equal((0, 1), (result.Created, result.Updated));
                await Writes(scope).SaveAsync(Ct);
            }
            await using var after = database.Context();
            Assert.True((await after.Rules.AsNoTracking().SingleAsync(r => r.Key == SloBurnRules.SlowBurn, Ct)).Enabled);
            var update = await after.AuditRecords.AsNoTracking().SingleAsync(a => a.Operation == "rule.update", Ct);
            Assert.Equal((SloBurnRules.SlowBurn, "platform"), (update.TargetId, update.Actor));
        }

        [Fact]
        public async Task Ensure_user_rule_key_is_conflict_untouched()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using (var db = database.Context())
            {
                // A user's rule that holds a burn key (made before the key was reserved).
                db.Rules.Add(new Rule { TenantId = await TenantAsync(database), Key = SloBurnRules.FastBurn, Name = "mine", Template = RuleTemplate.ErrorRate, Definition = "{}", DefinitionHash = "mine", ManagedBy = ManagedBy.Api });
                await db.SaveChangesAsync(Ct);
            }
            await using var host = await HostAsync(database);

            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var result = await Rules(scope, Burn).EnsureAsync(Burns(), Ct);
                Assert.Equal((2, 0), (result.Created, result.Updated));
                Assert.Equal(SloBurnRules.FastBurn, Assert.Single(result.Conflicts).Split('\'')[1]);
                Assert.Equal([SloBurnRules.FastBurn], result.ConflictKeys);
                await Writes(scope).SaveAsync(Ct);
            }

            await using var after = database.Context();
            var mine = await after.Rules.AsNoTracking().SingleAsync(r => r.Key == SloBurnRules.FastBurn, Ct);
            Assert.Equal(("mine", "mine", ManagedBy.Api, RuleTemplate.ErrorRate), (mine.Name, mine.DefinitionHash, mine.ManagedBy, mine.Template));
            Assert.Equal(2, await after.AuditRecords.CountAsync(a => a.Operation == "rule.create", Ct));
        }

        [Fact]
        public async Task Two_replicas_ensure_concurrently_one_create()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);

            async Task<ManagedRulesResult> ReplicaAsync()
            {
                await using var scope = host.App.Services.CreateAsyncScope();
                var result = await Rules(scope, Burn).EnsureAsync(Burns(), Ct);
                await Writes(scope).SaveAsync(Ct);
                return result;
            }

            var results = await Task.WhenAll(ReplicaAsync(), ReplicaAsync(), ReplicaAsync());

            // The lock makes the second and third see what the first committed: each rule is created once, whoever got there first.
            Assert.Equal((3, 0), (results.Sum(r => r.Created), results.Sum(r => r.Updated)));
            Assert.Equal((3, 3, 0, 3), await CountsAsync(database));
        }

        [Fact]
        public async Task Ensure_by_module_without_claim_refused()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database, b =>
            {
                b.AddObservabilityModule<WorkerModule>();
                b.AddObservabilityModule<ExternalSlos>();
            });
            await using var scope = host.App.Services.CreateAsyncScope();

            // Resolvable by the module that claimed the template, and by no other.
            Assert.NotNull(scope.ServiceProvider.GetKeyedService<IManagedAlertRules>(Burn));
            var other = AlertSourceKeys.Key("wrk", External.Template);
            Assert.Null(scope.ServiceProvider.GetKeyedService<IManagedAlertRules>(other));
            Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredKeyedService<IManagedAlertRules>(other));
            Assert.Null(scope.ServiceProvider.GetKeyedService<IManagedAlertRules>(External.Template));
            Assert.Null(scope.ServiceProvider.GetKeyedService<IManagedAlertRules>(AlertSourceKeys.Key(External.Name, "SloBurn2")));
            // A spec the core can't build a definition from is refused, before anything is written.
            await Assert.ThrowsAsync<ArgumentException>(() => Rules(scope, Burn).EnsureAsync([new ManagedRuleSpec("xx", "x", "loud", TimeSpan.FromMinutes(5), 1, 1, 1)], Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => Rules(scope, Burn).EnsureAsync([new ManagedRuleSpec("xx", "x", "warning", TimeSpan.FromMinutes(5), 1, 1, 1,
                JsonDocument.Parse("{\"query\":\"1\"}").RootElement)], Ct));
        }

        [Fact]
        public async Task Ensure_without_save_writes_nothing_and_with_a_failed_module_write_rolls_back()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database, b => b.AddObservabilityModule<DataSampleClaim>(), hosted: true);
            var claim = AlertSourceKeys.Key("data-sample", External.Template);

            // The scope ends without the module's save: nothing of the rules, though the call flushed them.
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                _ = scope.ServiceProvider.GetRequiredService<DataSampleContext>();
                Assert.Equal(3, (await Rules(scope, claim).EnsureAsync(Burns(), Ct)).Created);
            }
            Assert.Equal((0, 0, 0, 0), await CountsAsync(database));

            // The module's row fails: the rules go with it. The context was made before the call, and joined its transaction all the same.
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var data = scope.ServiceProvider.GetRequiredService<DataSampleContext>();
                await Rules(scope, claim).EnsureAsync(Burns(), Ct);
                data.Items.Add(new DataItem { Id = Guid.CreateVersion7(), TenantId = host.TenantId, Name = null! });
                await Assert.ThrowsAnyAsync<DbUpdateException>(() => Writes(scope, "data-sample").SaveAsync(Ct));
            }
            Assert.Equal((0, 0, 0, 0), await CountsAsync(database));

            // Together, they commit together.
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var data = scope.ServiceProvider.GetRequiredService<DataSampleContext>();
                await Rules(scope, claim).EnsureAsync(Burns(), Ct);
                data.Items.Add(new DataItem { Id = Guid.CreateVersion7(), TenantId = host.TenantId, Name = "kept" });
                await Writes(scope, "data-sample").SaveAsync(Ct);
            }
            Assert.Equal((3, 3, 0, 3), await CountsAsync(database));
            Assert.Equal(1, await ModuleDataTests.CountAsync(database, "SELECT count(*) FROM data_sample.items WHERE \"Name\" = 'kept'"));
        }

        [Fact]
        public async Task AlertsAsync_open_then_resolved_capped_50()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);
            var at = new DateTimeOffset(2026, 11, 29, 6, 0, 0, TimeSpan.Zero);
            Alert Make(Guid tenantId, Guid ruleId, string key, AlertState state, int minute) => new()
            {
                Id = Guid.CreateVersion7(at.AddMinutes(minute)), TenantId = tenantId, RuleId = ruleId, DedupKey = key, SubjectKey = "service:shop/orders@production", State = state,
                BreachStartedAt = at.AddMinutes(minute), FiredAt = at.AddMinutes(minute), ResolvedAt = state == AlertState.Resolved ? at.AddMinutes(minute + 1) : null,
                LastEvaluatedAt = at.AddMinutes(minute), Severity = AlertSeverity.Critical, NoData = state == AlertState.Pending,
            };
            await using (var db = database.Context())
            {
                await SloBurnAlerts.EnsureRulesAsync(db, tenant, at, [], Ct);
                var user = new Rule { TenantId = tenant, Key = "user-errors", Name = "u", Template = RuleTemplate.ErrorRate, Definition = "{}", DefinitionHash = "u", ManagedBy = ManagedBy.Api, Enabled = false };
                db.Rules.Add(user);
                await db.SaveChangesAsync(Ct);
                var fast = await db.Rules.SingleAsync(r => r.Key == SloBurnRules.FastBurn, Ct);
                db.Alerts.Add(Make(tenant, fast.Id, "k0", AlertState.Firing, 1));
                db.Alerts.Add(Make(tenant, fast.Id, "k1", AlertState.Pending, 2));
                for (var i = 2; i < 62; i++)
                {
                    db.Alerts.Add(Make(tenant, fast.Id, $"k{i}", AlertState.Resolved, 10 + i));
                }
                // Not the module's to read: a user's rule's alert under the same dedup keys.
                db.Alerts.Add(Make(tenant, user.Id, "k70", AlertState.Firing, 3));
                await db.SaveChangesAsync(Ct);
            }
            // The host reads the deployment's tenant as the only one at start; the other tenant, with a burn rule of its own and an alert, comes after.
            await using var host = await HostAsync(database);
            await using (var db = database.Context())
            {
                var other = new PlatformTenant { Key = Guid.NewGuid().ToString(), DisplayName = "other" };
                db.Tenants.Add(other);
                var otherRule = new Rule { TenantId = other.Id, Key = SloBurnRules.FastBurn, Name = "o", Template = RuleTemplate.SloBurn, Definition = "{}", DefinitionHash = "o", ManagedBy = ManagedBy.Platform };
                db.Rules.Add(otherRule);
                await db.SaveChangesAsync(Ct);
                db.Alerts.Add(Make(other.Id, otherRule.Id, "k71", AlertState.Firing, 3));
                await db.SaveChangesAsync(Ct);
            }
            await using var scope = host.App.Services.CreateAsyncScope();
            var keys = Enumerable.Range(0, 72).Select(i => $"k{i}").ToList();

            var all = await Rules(scope, Burn).AlertsAsync(keys, 100, Ct);
            // Every open alert first (newest first), then the latest 50 resolved: 12 of the 60 are older and left out.
            Assert.Equal(52, all.Count);
            Assert.Equal(["k1", "k0"], all.Take(2).Select(a => a.DedupKey));
            Assert.All(all.Take(2), a => Assert.NotEqual("Resolved", a.State));
            // k1 is the pending (no data) one; the firing one and every resolved one are not.
            Assert.Equal(["k1"], all.Where(a => a.NoData).Select(a => a.DedupKey));
            // The seven-argument form and deconstruction of before NoData still work.
            var compat = new SourceAlert(Guid.Empty, "r", "d", "s", "Firing", null, 1.5);
            var (cid, _, _, _, _, _, cvalue) = compat;
            Assert.Equal((Guid.Empty, 1.5, false), (cid, cvalue, compat.NoData));
            Assert.All(all.Skip(2), a => Assert.Equal(("Resolved", "Critical", SloBurnRules.FastBurn), (a.State, a.Severity, a.RuleKey)));
            Assert.Equal(Enumerable.Range(12, 50).Reverse().Select(i => $"k{i}"), all.Skip(2).Select(a => a.DedupKey));
            Assert.All(all.Skip(2), a => Assert.NotNull(a.ResolvedAt));
            Assert.DoesNotContain(all, a => a.DedupKey is "k70" or "k71");

            Assert.Equal(7, (await Rules(scope, Burn).AlertsAsync(keys, 5, Ct)).Count);
            Assert.Equal(2, (await Rules(scope, Burn).AlertsAsync(keys, 0, Ct)).Count);
            Assert.Empty(await Rules(scope, Burn).AlertsAsync([], 50, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => Rules(scope, Burn).AlertsAsync(Enumerable.Range(0, 501).Select(i => $"x{i}").ToList(), 50, Ct));
        }

        // ── Directory and telemetry ────────────────────────────────────────────

        [Fact]
        public async Task Directory_returns_only_platform_tenant_rows()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);
            Guid ours, plain, otherService, ourEnvironment;
            var now = DateTimeOffset.UtcNow;
            await using (var db = database.Context())
            {
                var mine = new Service { TenantId = tenant, Namespace = "shop", Name = "orders", FirstSeen = now, LastSeen = now };
                var bare = new Service { TenantId = tenant, Namespace = "", Name = "plain", FirstSeen = now, LastSeen = now };
                var production = new DeploymentEnvironment { TenantId = tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
                db.Services.AddRange(mine, bare);
                db.Environments.Add(production);
                await db.SaveChangesAsync(Ct);
                (ours, plain, ourEnvironment) = (mine.Id, bare.Id, production.Id);
            }
            // The host reads the deployment's tenant as the only one at start; the second tenant, holding the same names, comes after.
            await using var host = await HostAsync(database);
            await using (var db = database.Context())
            {
                var other = new PlatformTenant { Key = Guid.NewGuid().ToString(), DisplayName = "other" };
                db.Tenants.Add(other);
                var theirs = new Service { TenantId = other.Id, Namespace = "shop", Name = "orders", FirstSeen = now, LastSeen = now };
                db.Services.Add(theirs);
                db.Environments.AddRange(new DeploymentEnvironment { TenantId = other.Id, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now },
                    new DeploymentEnvironment { TenantId = other.Id, Key = "staging", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now });
                await db.SaveChangesAsync(Ct);
                otherService = theirs.Id;
            }
            await using var scope = host.App.Services.CreateAsyncScope();
            var directory = scope.ServiceProvider.GetRequiredService<ICoreDirectory>();

            Assert.Equal((host.TenantId, LocalStack.TenantKey, true), (directory.PlatformTenantId, directory.TenantKey, directory.JuiceSignalPack));
            // The second tenant holds the same names: only the platform tenant's rows come back, and a name with no namespace is the empty one.
            var found = await directory.ServicesByNameAsync(["shop/orders", "plain", "orders", "nothing", ""], Ct);
            Assert.Equal(new[] { ours, plain }.Order(), found.Select(s => s.Id).Order());
            Assert.DoesNotContain(found, s => s.Id == otherService);
            Assert.Equal(("shop", "orders"), (found.Single(s => s.Id == ours).Namespace, found.Single(s => s.Id == ours).Name));
            var environments = await directory.EnvironmentsByKeyAsync(["production", "staging", "nothing"], Ct);
            Assert.Equal(new Dictionary<string, Guid> { ["production"] = ourEnvironment }, environments);
            Assert.Empty(await directory.ServicesByNameAsync([], Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => directory.ServicesByNameAsync(Enumerable.Range(0, 501).Select(i => $"n{i}").ToList(), Ct));
        }

        [Fact]
        public async Task TemplateTelemetryFactory_refuses_missing_placeholders_binds_platform_tenant()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database, settings: Settings(("ClickHouse:ConnectionString", LocalStack.ClickHouseReader)));
            var factory = host.App.Services.GetRequiredKeyedService<ITemplateTelemetryFactory>(External.Name);
            var now = DateTimeOffset.UtcNow;
            var telemetry = factory.Create(new TemplateWindow(now.AddMinutes(-5), now, 100));
            var noParameters = new Dictionary<string, object>();

            // A query without the tenant, window or limit placeholders is refused.
            await Assert.ThrowsAsync<ArgumentException>(() => telemetry.QueryAsync("SELECT 1", noParameters, r => r.GetValue(0), Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => telemetry.QueryAsync($"SELECT 1 WHERE {TemplateSql.From} < {TemplateSql.To} LIMIT {TemplateSql.Limit}", noParameters, r => r.GetValue(0), Ct));
            // The tenant, window and limit are the host's: a template can't pass them.
            var sql = $"SELECT JuiceTenant FROM (SELECT {{tenant:String}} AS JuiceTenant) WHERE {TemplateSql.Tenant} AND {TemplateSql.From} < {TemplateSql.To} LIMIT {TemplateSql.Limit}";
            await Assert.ThrowsAsync<ArgumentException>(() => telemetry.QueryAsync(sql, new Dictionary<string, object> { ["tenant"] = "someone-else" }, r => r.GetString(0), Ct));
            // What it asks is answered for the platform tenant, whatever the module is: the tenant is the core's.
            var tenants = await telemetry.QueryAsync(sql, noParameters, r => r.GetString(0), Ct);
            Assert.Equal([LocalStack.TenantKey], tenants);
            Assert.Equal("other", PlatformCaller.Current);

            // The window is bounded.
            Assert.Throws<ArgumentException>(() => factory.Create(new TemplateWindow(now, now.AddMinutes(-1), 10)));
            Assert.Throws<ArgumentException>(() => factory.Create(new TemplateWindow(now.AddDays(-60), now, 10)));
            Assert.Throws<ArgumentException>(() => factory.Create(new TemplateWindow(now.AddMinutes(-1), now, 0)));
            Assert.Throws<ArgumentException>(() => factory.Create(new TemplateWindow(now.AddMinutes(-1), now, 1_000_000)));
        }

        // ── System writes ──────────────────────────────────────────────────────

        private static async Task TriggerAsync(ScratchDatabase database)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("""
                CREATE FUNCTION fail_boom() RETURNS trigger AS $$ BEGIN IF NEW.operation = 'data-sample.boom' THEN RAISE EXCEPTION 'boom'; END IF; RETURN NEW; END $$ LANGUAGE plpgsql;
                CREATE TRIGGER fail_boom BEFORE INSERT ON audit_records FOR EACH ROW EXECUTE FUNCTION fail_boom();
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        [Fact]
        public async Task SystemWrites_prefix_actor_and_atomic_with_module_write()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(b => b.AddObservabilityModule<DataSampleModule>(), database, hostedServices: true);
            await TriggerAsync(database);

            // Written with the module's row: the audit record is the platform's, of the platform tenant, with the module's prefix.
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var data = scope.ServiceProvider.GetRequiredService<DataSampleContext>();
                var writes = Writes(scope, "data-sample");
                var id = Guid.CreateVersion7();
                data.Items.Add(new DataItem { Id = id, TenantId = host.TenantId, Name = "seeded" });
                writes.Audit("data-sample.seed", "data-sample-item", id.ToString(), new Dictionary<string, string> { ["why"] = "test" });
                writes.Change("Seeded an item", new Dictionary<string, string> { ["item"] = id.ToString() });
                await writes.SaveAsync(Ct);
            }
            await using (var db = database.Context())
            {
                var audit = await db.AuditRecords.AsNoTracking().SingleAsync(a => a.Operation == "data-sample.seed", Ct);
                Assert.Equal(("platform", host.TenantId, AuditOutcome.Succeeded, "test"), (audit.Actor, audit.TenantId, audit.Outcome, audit.Metadata["why"]));
                var change = await db.ChangeEvents.AsNoTracking().SingleAsync(c => c.Summary == "Seeded an item", Ct);
                Assert.Equal(("platform", ChangeKind.Configuration, ChangeEvent.PlatformSource, host.TenantId), (change.Actor, change.Kind, change.Source, change.TenantId));
                // Told from the core's own events by the module that wrote it.
                Assert.Equal("data-sample", change.Attributes["module"]);
            }
            Assert.Equal(1, await ModuleDataTests.CountAsync(database, "SELECT count(*) FROM data_sample.items WHERE \"Name\" = 'seeded'"));

            // The module's row fails: not even the audit record of the call is written.
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var data = scope.ServiceProvider.GetRequiredService<DataSampleContext>();
                var writes = Writes(scope, "data-sample");
                data.Items.Add(new DataItem { Id = Guid.CreateVersion7(), TenantId = host.TenantId, Name = null! });
                writes.Audit("data-sample.fail", "data-sample-item", null);
                await Assert.ThrowsAnyAsync<DbUpdateException>(() => writes.SaveAsync(Ct));
            }
            Assert.Equal(0, await ModuleDataTests.CountAsync(database, "SELECT count(*) FROM audit_records WHERE operation = 'data-sample.fail'"));

            // The core's record fails after the module's row was saved: the row goes with it (a throw leaves no row).
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var data = scope.ServiceProvider.GetRequiredService<DataSampleContext>();
                var writes = Writes(scope, "data-sample");
                data.Items.Add(new DataItem { Id = Guid.CreateVersion7(), TenantId = host.TenantId, Name = "rolled-back" });
                writes.Audit("data-sample.boom", "data-sample-item", null);
                await Assert.ThrowsAnyAsync<DbUpdateException>(() => writes.SaveAsync(Ct));
            }
            Assert.Equal(0, await ModuleDataTests.CountAsync(database, "SELECT count(*) FROM data_sample.items WHERE \"Name\" = 'rolled-back'"));
            Assert.Equal(1, await ModuleDataTests.CountAsync(database, "SELECT count(*) FROM data_sample.items"));

            // A scope that failed once can write again.
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var writes = Writes(scope, "data-sample");
                writes.Audit("data-sample.after", "data-sample-item", null);
                await writes.SaveAsync(Ct);
            }
            Assert.Equal(1, await ModuleDataTests.CountAsync(database, "SELECT count(*) FROM audit_records WHERE operation = 'data-sample.after'"));
        }

        [Fact]
        public async Task SystemWrites_operation_must_carry_the_modules_prefix()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(b => b.AddObservabilityModule<DataSampleModule>(), database, hostedServices: false);
            await using var scope = host.App.Services.CreateAsyncScope();

            var mine = Writes(scope, "data-sample");
            foreach (var operation in new[] { "other.seed", "core.seed", "data-sample", "data-sample.", "Data-Sample.x", "rule.update" })
            {
                Assert.Throws<InvalidOperationException>(() => mine.Audit(operation, "t", null));
            }
            Assert.Throws<ArgumentException>(() => mine.Audit("data-sample.x", "Not A Type", null));
            Assert.Throws<ArgumentException>(() => mine.Audit("data-sample.x", "t", new string('x', 257)));
            Assert.Throws<ArgumentException>(() => mine.Change("", new Dictionary<string, string>()));
            Assert.Throws<ArgumentException>(() => mine.Change(new string('x', 501), new Dictionary<string, string>()));

            // No unkeyed form, so no way to write in a module's name without naming it.
            Assert.Null(scope.ServiceProvider.GetService<IModuleSystemWrites>());
            mine.Audit("data-sample.fine", "t", null);
        }

        // ── Core-only data ─────────────────────────────────────────────────────

        private static async Task SeedSloAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            db.Slos.Add(new Slo { TenantId = await TenantAsync(database), Key = "orders", Name = "orders", Sli = "Availability", Service = "shop/orders", Environment = "production", CurrentVersion = 1, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        [Fact]
        public async Task Unclaimed_probe_lists_slos_with_rows_logs_once()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedSloAsync(database);

            // Two starts of a site with no slos module: each says so once, and the data is as it was.
            for (var start = 0; start < 2; start++)
            {
                var capture = new LogCapture();
                await using var host = await ModuleTestHost.StartAsync(b => b.Services.AddSingleton<ILoggerProvider>(capture), database, settings: Settings());
                await host.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
                Assert.Equal(["slos"], (await CompositionTests.UnclaimedAsync(host))!);
                Assert.Equal(1, capture.At(LogLevel.Warning).Count(e => e.Category.EndsWith("MovedFeatureProbe", StringComparison.Ordinal) && e.Message.Contains("slos data", StringComparison.Ordinal)));
            }
            Assert.Equal(1, await ModuleDataTests.CountAsync(database, "SELECT count(*) FROM slos"));
            Assert.Equal(0, await ModuleDataTests.CountAsync(database, "SELECT count(*) FROM information_schema.schemata WHERE schema_name = 'slos'"));

            // A module for it: nothing unclaimed, nothing logged. (With the switch on it is the core's own.)
            var claimed = new LogCapture();
            await using (var host = await HostAsync(database, b => { b.AddObservabilityModule<ExternalSlos>(); b.Services.AddSingleton<ILoggerProvider>(claimed); }))
            {
                await host.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
                Assert.Empty((await CompositionTests.UnclaimedAsync(host))!);
            }
            Assert.DoesNotContain(claimed.At(LogLevel.Warning), e => e.Category.EndsWith("MovedFeatureProbe", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Unclaimed_absent_tables_or_empty_not_listed()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();

            // The tables are there and hold nothing.
            var empty = new LogCapture();
            await using (var host = await ModuleTestHost.StartAsync(b => b.Services.AddSingleton<ILoggerProvider>(empty), database, settings: Settings()))
            {
                await host.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
                Assert.Empty((await CompositionTests.UnclaimedAsync(host))!);
            }

            // The tables are gone (a database of another build): not there is not rows.
            await ModuleDataTests.CountAsync(database, "SELECT 0");
            await using (var connection = new NpgsqlConnection(database.ConnectionString))
            {
                await connection.OpenAsync(Ct);
                await using var drop = new NpgsqlCommand("DROP TABLE slo_buckets, slo_days, slo_hours, slo_versions, slos CASCADE", connection);
                await drop.ExecuteNonQueryAsync(Ct);
            }
            var absent = new LogCapture();
            await using (var host = await ModuleTestHost.StartAsync(b => b.Services.AddSingleton<ILoggerProvider>(absent), database, settings: Settings()))
            {
                await host.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
                Assert.Empty((await CompositionTests.UnclaimedAsync(host))!);
            }
            Assert.DoesNotContain(empty.At(LogLevel.Warning).Concat(absent.At(LogLevel.Warning)), e => e.Category.EndsWith("MovedFeatureProbe", StringComparison.Ordinal));
        }

        // ── Rules API ──────────────────────────────────────────────────────────

        private static async Task<Dictionary<string, bool>> InstalledAsync(ModuleTestHost host)
        {
            using var client = host.As("viewer");
            var response = await client.GetAsync($"/api/v1/tenants/{host.TenantId}/rules?limit=200", Ct);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            return json.RootElement.GetProperty("items").EnumerateArray().ToDictionary(r => r.GetProperty("key").GetString()!, r => r.GetProperty("templateInstalled").GetBoolean());
        }

        [Fact]
        public async Task Rules_api_template_installed_false_for_unclaimed_SloBurn_scheduler_skips_alerts_held()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            Guid alertId;
            await using (var db = database.Context())
            {
                // Burn rules and an open burn alert from the core era, and a user's rule of a built-in template.
                await SloBurnAlerts.EnsureRulesAsync(db, tenant, at, [], Ct);
                db.Rules.Add(new Rule { TenantId = tenant, Key = "user-errors", Name = "u", Template = RuleTemplate.ErrorRate, Definition = "{}", DefinitionHash = "u", ManagedBy = ManagedBy.Api, Enabled = false });
                await db.SaveChangesAsync(Ct);
                var fast = await db.Rules.SingleAsync(r => r.Key == SloBurnRules.FastBurn, Ct);
                var alert = new Alert
                {
                    TenantId = tenant, RuleId = fast.Id, DedupKey = SloBurnRules.DedupKey(fast.Key, "orders"), SubjectKey = "service:shop/orders@production", State = AlertState.Firing,
                    BreachStartedAt = at, FiredAt = at, LastEvaluatedAt = at, LastValue = 20, Severity = AlertSeverity.Critical,
                };
                db.Alerts.Add(alert);
                await db.SaveChangesAsync(Ct);
                alertId = alert.Id;
            }

            // No module claims SloBurn: the rules are listed as not installed, the scheduler (running) never touches them, and the open alert is as it was.
            await using (var host = await ModuleTestHost.StartAsync(null, database, hostedServices: true, settings: Settings(("Rules:Enabled", "true"))))
            {
                var installed = await InstalledAsync(host);
                Assert.Equal(new Dictionary<string, bool> { [SloBurnRules.FastBurn] = false, [SloBurnRules.SlowBurn] = false, [SloBurnRules.SlowBurn3d] = false, ["user-errors"] = true }, installed);
                await Task.Delay(TimeSpan.FromSeconds(4), Ct);
            }
            await using (var db = database.Context())
            {
                var held = await db.Alerts.AsNoTracking().SingleAsync(a => a.Id == alertId, Ct);
                Assert.Equal((AlertState.Firing, at.ToUnixTimeSeconds(), 20d), (held.State, held.LastEvaluatedAt.ToUnixTimeSeconds(), held.LastValue));
                Assert.Equal(0, await db.AlertTransitions.CountAsync(Ct));
            }

            // Claimed by a module, or by the core's own while the switch is on: installed.
            await using (var host = await HostAsync(database))
            {
                Assert.True((await InstalledAsync(host)).All(r => r.Value));
            }
            await using (var host = await ModuleTestHost.StartAsync(null, database))
            {
                Assert.True((await InstalledAsync(host)).All(r => r.Value));
            }
        }

        [Fact]
        public async Task LeasedWorkerStatus_reads_the_lease_of_the_modules_own_worker()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(b => b.AddObservabilityModule<WorkerModule>(), database, hostedServices: true);
            await using var scope = host.App.Services.CreateAsyncScope();
            var status = scope.ServiceProvider.GetRequiredKeyedService<ILeasedWorkerStatus>("wrk");

            // The worker runs here, so some replica holds its lease; none holds a core lease of the same name (the module's is apart from them).
            var until = DateTime.UtcNow.AddSeconds(30);
            while (!await status.IsHeldAsync("wrk", Ct) && DateTime.UtcNow < until)
            {
                await Task.Delay(100, Ct);
            }
            Assert.True(await status.IsHeldAsync("wrk", Ct));
            // Under the module's own lease name, apart from the core's: nothing holds a lease of the bare name.
            await using var db = database.Context();
            Assert.True(await WorkerLease.IsHeldAsync(db, "module:wrk", Ct));
            Assert.False(await WorkerLease.IsHeldAsync(db, "wrk", Ct));
        }

        [Fact]
        public async Task Module_slos_counter_contends_with_a_core_replica_for_the_lease_slos()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(b => b.AddObservabilityModule<ExternalSlos>(), database, hostedServices: true, settings: Settings());
            await using var scope = host.App.Services.CreateAsyncScope();
            var status = scope.ServiceProvider.GetRequiredKeyedService<ILeasedWorkerStatus>(External.Name);
            var until = DateTime.UtcNow.AddSeconds(30);
            while (!await status.IsHeldAsync(External.Name, Ct) && DateTime.UtcNow < until)
            {
                await Task.Delay(100, Ct);
            }

            // The module's counter holds the lease the core's counter always held, so a replica of the core build can't count beside it in a rolling upgrade.
            Assert.True(await status.IsHeldAsync(External.Name, Ct));
            await using var db = database.Context();
            Assert.True(await WorkerLease.IsHeldAsync(db, "slos", Ct));
            Assert.False(await WorkerLease.IsHeldAsync(db, "module:slos", Ct));
            await using var core = new WorkerLease(database.ConnectionString, "slos", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.False(await core.TryHoldAsync(Ct));
        }

        [Fact]
        public async Task Ensure_restores_the_documented_rollback_shape_and_only_that()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            Dictionary<string, string> hashes;
            await using (var db = database.Context())
            {
                await SloBurnAlerts.EnsureRulesAsync(db, await TenantAsync(database), DateTimeOffset.UtcNow, [], Ct);
                await db.SaveChangesAsync(Ct);
                hashes = await db.Rules.AsNoTracking().ToDictionaryAsync(r => r.Key, r => r.DefinitionHash, Ct);
                // docs/deployment.md, rolling back: template ErrorRate, disabled, still platform-managed. Two of the three; the third is an enabled ErrorRate rule.
                foreach (var rule in await db.Rules.Where(r => r.Key != SloBurnRules.SlowBurn3d).ToListAsync(Ct))
                {
                    (rule.Template, rule.Enabled) = (RuleTemplate.ErrorRate, false);
                }
                (await db.Rules.SingleAsync(r => r.Key == SloBurnRules.SlowBurn3d, Ct)).Template = RuleTemplate.ErrorRate;
                // A disabled ErrorRate platform rule under a key that isn't a burn key.
                db.Rules.Add(new Rule { TenantId = await TenantAsync(database), Key = "slo-other", Name = "o", Template = RuleTemplate.ErrorRate, Definition = "{}", DefinitionHash = "o", ManagedBy = ManagedBy.Platform, Enabled = false });
                await db.SaveChangesAsync(Ct);
            }
            await using var host = await HostAsync(database);
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var specs = Burns().Append(Burns()[0] with { Key = "slo-other" }).ToList();
                var result = await Rules(scope, Burn).EnsureAsync(specs, Ct);
                // The two set aside are put back; the enabled one and the one under another key are conflicts.
                Assert.Equal((0, 2, 2), (result.Created, result.Updated, result.Conflicts.Count));
                Assert.Equal(new[] { SloBurnRules.SlowBurn3d, "slo-other" }.Order(), result.ConflictKeys.Order());
                await Writes(scope).SaveAsync(Ct);
            }
            await using var after = database.Context();
            var rules = await after.Rules.AsNoTracking().ToDictionaryAsync(r => r.Key, Ct);
            foreach (var key in new[] { SloBurnRules.FastBurn, SloBurnRules.SlowBurn })
            {
                Assert.Equal((RuleTemplate.SloBurn, true, hashes[key]), (rules[key].Template, rules[key].Enabled, rules[key].DefinitionHash));
            }
            Assert.Equal((RuleTemplate.ErrorRate, true), (rules[SloBurnRules.SlowBurn3d].Template, rules[SloBurnRules.SlowBurn3d].Enabled));
            Assert.Equal((RuleTemplate.ErrorRate, false, "o"), (rules["slo-other"].Template, rules["slo-other"].Enabled, rules["slo-other"].DefinitionHash));
        }

        [Fact]
        public async Task Ensure_platform_rule_of_another_template_is_a_conflict_untouched()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            string hash;
            await using (var db = database.Context())
            {
                // The core's own platform rule of another template, under a key the holder of SloBurn is asked to ensure.
                var rule = new Rule { TenantId = await TenantAsync(database), Key = IntegrationHealthRule.Key, Name = "ih", Template = RuleTemplate.IntegrationHealth, Definition = "{}", DefinitionHash = "ih", ManagedBy = ManagedBy.Platform };
                db.Rules.Add(rule);
                await db.SaveChangesAsync(Ct);
                hash = rule.DefinitionHash;
            }
            await using var host = await HostAsync(database);
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var spec = Burns()[0] with { Key = IntegrationHealthRule.Key };
                var result = await Rules(scope, Burn).EnsureAsync([spec], Ct);
                Assert.Equal((0, 0, 1), (result.Created, result.Updated, result.Conflicts.Count));
                Assert.Equal([IntegrationHealthRule.Key], result.ConflictKeys);
                await Writes(scope).SaveAsync(Ct);
            }
            await using var after = database.Context();
            var kept = await after.Rules.AsNoTracking().SingleAsync(r => r.Key == IntegrationHealthRule.Key, Ct);
            Assert.Equal((RuleTemplate.IntegrationHealth, hash, "ih"), (kept.Template, kept.DefinitionHash, kept.Name));
            Assert.Equal(0, await after.AuditRecords.CountAsync(a => a.Operation == "rule.update", Ct));
        }
    }
}
