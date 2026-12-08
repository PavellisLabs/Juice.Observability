using System.Net;
using System.Text.Json;
using Juice.MediatR;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Rules;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Juice.Observability.Tests.Baselines
{
    /// <summary>Phase 2a slice A against PostgreSQL (and ClickHouse holding nothing for these rules): edits, the cap, tenancy, the migration and the worker's cursor.</summary>
    [Trait("Milestone", "2a")]
    public sealed class BaselineStoreTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        internal const string Subject = "service:shop/orders@production";

        internal sealed class Clock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }

        internal static RuleDefinition Baseline(string key = "orders-baseline", string settings = "{}", Action<RuleDefinition>? configure = null)
            => BaselineMathTests.Rule(settings, r =>
            {
                r.Key = key;
                configure?.Invoke(r);
            });

        private static RuleDefinition Fixed(string key = "orders-baseline") => Baseline(key, configure: r => r.ThresholdSource = null);

        internal static async Task<(Guid Tenant, Rule Rule)> AddRuleAsync(ScratchDatabase database, RuleDefinition definition, string managedBy = ManagedBy.Api, Guid? tenant = null)
        {
            await using var db = database.Context();
            var rule = new Rule
            {
                TenantId = tenant ?? (await db.Tenants.SingleAsync(t => t.Key == LocalStack.TenantKey, Ct)).Id, Key = definition.Key, Name = definition.Name,
                Template = definition.Template, Severity = definition.Severity, Definition = definition.ToJson(), DefinitionHash = definition.Hash(),
                Enabled = definition.Enabled, LoadedAt = DateTimeOffset.UtcNow, ManagedBy = managedBy,
            };
            db.Rules.Add(rule);
            await db.SaveChangesAsync(Ct);
            return (rule.TenantId, rule);
        }

        private static async Task<Alert> FiringAsync(ScratchDatabase database, Rule rule)
        {
            await using var db = database.Context();
            var now = DateTimeOffset.UtcNow;
            var alert = new Alert
            {
                TenantId = rule.TenantId, RuleId = rule.Id, DedupKey = EvaluateRuleHandler.DedupKey(rule.Key, Subject), SubjectKey = Subject, SubjectType = HealthSubject.Service,
                Severity = rule.Severity, State = AlertState.Firing, BreachStartedAt = now, FiredAt = now, LastEvaluatedAt = now, LastValue = 0.3,
            };
            db.Alerts.Add(alert);
            await db.SaveChangesAsync(Ct);
            return alert;
        }

        private static async Task<(AlertState State, string Reason)> AlertAsync(ScratchDatabase database, Guid id)
        {
            await using var db = database.Context();
            var alert = await db.Alerts.AsNoTracking().SingleAsync(a => a.Id == id, Ct);
            var reason = (await db.AlertTransitions.AsNoTracking().OrderByDescending(t => t.At).FirstOrDefaultAsync(t => t.AlertId == id, Ct))?.Reason ?? "";
            return (alert.State, reason);
        }

        internal static async Task<int> ProvisionAsync(ServiceProvider services, params RuleDefinition[] definitions)
        {
            using var context = PlatformMessageContext.Begin("rule-provisioning");
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new ProvisionRules(definitions), Ct);
        }

        // ─── the runtime provider ───

        [Fact]
        public void The_runtime_baseline_provider_has_a_store()
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Rules:Enabled"] = "false" }).Build();
            var services = new ServiceCollection();
            services.AddSingleton(new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = "Host=localhost" })));
            services.AddPlatformRules(configuration);
            using var provider = services.BuildServiceProvider();
            Assert.True(provider.GetRequiredService<RuleTemplateRegistry>().TryGetProvider("baseline", out var runtime));
            Assert.True(((BaselineThresholdProvider)runtime).HasStore);
            Assert.True(RuleTemplateRegistry.BuiltInOnly.TryGetProvider("baseline", out var validating));
            Assert.False(((BaselineThresholdProvider)validating).HasStore);
        }

        // ─── edits that close open alerts ───

        [Theory]
        [InlineData("fixed-to-baseline")]
        [InlineData("baseline-to-fixed")]
        [InlineData("minimum-samples")]
        public async Task Provisioner_closes_open_alerts_when_the_source_or_what_it_learns_changes_Async(string change)
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (before, after) = change switch
            {
                "fixed-to-baseline" => (Fixed(), Baseline()),
                "baseline-to-fixed" => (Baseline(), Fixed()),
                _ => (Baseline(), Baseline(configure: r => r.MinimumSamples = 20)),
            };
            var (_, rule) = await AddRuleAsync(database, before, ManagedBy.Configuration);
            var alert = await FiringAsync(database, rule);
            await using var services = PlatformServices.Build(database);

            await ProvisionAsync(services, after);

            Assert.Equal((AlertState.Resolved, RuleProvisioner.ClosedRuleChanged), await AlertAsync(database, alert.Id));
        }

        [Fact]
        public async Task Provisioner_keeps_open_alerts_on_a_deviations_edit_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (_, rule) = await AddRuleAsync(database, Baseline(), ManagedBy.Configuration);
            var alert = await FiringAsync(database, rule);
            await using var services = PlatformServices.Build(database);
            await ProvisionAsync(services, Baseline(settings: """{"deviations":5}"""));
            Assert.Equal(AlertState.Firing, (await AlertAsync(database, alert.Id)).State);
        }

        [Theory]
        [InlineData("fixed-to-baseline")]
        [InlineData("baseline-to-fixed")]
        [InlineData("minimum-samples")]
        public async Task Api_save_closes_open_alerts_when_the_source_or_what_it_learns_changes_Async(string change)
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (before, after) = change switch
            {
                "fixed-to-baseline" => (Fixed(), Baseline()),
                "baseline-to-fixed" => (Baseline(), Fixed()),
                _ => (Baseline(), Baseline(configure: r => r.MinimumSamples = 20)),
            };
            var (tenant, rule) = await AddRuleAsync(database, before);
            var alert = await FiringAsync(database, rule);
            await using var factory = new ApiTests.ApiFactory(database);
            using var client = factory.CreateClient();
            var (_, _, admin, _) = await Caller.AllAsync(client, database);
            // The whole definition in the API's camelCase, with the source named either way (an explicit null switches to fixed).
            var sent = JsonSerializer.SerializeToNode(after, JsonSerializerOptions.Web)!.AsObject();
            if (after.ThresholdSource is null) sent["thresholdSource"] = null;   // explicitly: the serializer leaves a null source out

            await Caller.JsonAsync(await admin.PutAsync($"/api/v1/tenants/{tenant}/rules/{rule.Key}", sent));

            Assert.Equal((AlertState.Resolved, RuleProvisioner.ClosedRuleChanged), await AlertAsync(database, alert.Id));
        }

        // ─── the cap ───

        [Fact]
        public async Task Provisioner_refuses_101st_baseline_rule_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var services = PlatformServices.Build(database);
            var hundred = Enumerable.Range(0, 100).Select(i => Baseline($"b-{i:000}")).ToArray();
            Assert.Equal(100, await ProvisionAsync(services, hundred));

            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => ProvisionAsync(services, [.. hundred, Baseline("b-100")]));
            Assert.Contains("at most 100 enabled baseline rules", e.Message);
            // A disabled one, or a fixed one, is not counted; nor are the API's disabled ones.
            await ProvisionAsync(services, [.. hundred, Baseline("b-100", configure: r => r.Enabled = false), Fixed("f-1")]);
            await using var db = database.Context();
            Assert.Equal(102, await db.Rules.CountAsync(Ct));
            var tenant = (await db.Tenants.SingleAsync(Ct)).Id;
            Assert.NotNull(await BaselineCap.RefusalAsync(db, tenant, Baseline("b-new"), 100, Ct));
            Assert.Null(await BaselineCap.RefusalAsync(db, tenant, Baseline("b-000"), 100, Ct));   // a save of one already counted
        }

        [Fact]
        public async Task A_refused_provisioning_leaves_no_transaction_for_the_next_command_in_its_scope_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var services = PlatformServices.Build(database);
            using var context = PlatformMessageContext.Begin("rule-provisioning");
            await using var scope = services.CreateAsyncScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

            // The handler begins its own transaction for the cap lock, then refuses the file.
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await mediator.Send(new ProvisionRules([.. Enumerable.Range(0, 101).Select(i => Baseline($"b-{i:000}"))]), Ct));
            Assert.Equal(1, await mediator.Send(new ProvisionRules([Baseline("b-000")]), Ct));

            await using var db = database.Context();
            Assert.Equal(1, await db.Rules.CountAsync(Ct));
        }

        [Fact]
        public async Task Summary_counts_subjects_ready_fewest_days_and_last_computed_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var now = DateTimeOffset.UtcNow;
            var definition = Baseline();
            var (tenant, rule) = await AddRuleAsync(database, definition);
            RuleBaseline Row(string subject, short bucket, int count, int days, DateTimeOffset at)
                => new() { TenantId = tenant, RuleId = rule.Id, SubjectKey = subject, Bucket = bucket, Centre = 0.05, Mad = 0.01, Count = count, LearnedDays = days, ComputedAt = at };
            await using (var db = database.Context())
            {
                db.RuleBaselineCursors.Add(new RuleBaselineCursor { TenantId = tenant, RuleId = rule.Id, SourceHash = BaselineSettings.SourceHash(definition), LearningFrom = now, SampledTo = now });
                // a: one bucket ready, one too few samples; b: learning (3 days), computed later; c: stale.
                db.RuleBaselines.AddRange(Row("a", 1, 4000, 14, now), Row("a", 2, 2, 14, now), Row("b", 1, 4000, 3, now.AddMinutes(1)),
                    Row("c", 1, 4000, 14, now.AddDays(-1)));
                await db.SaveChangesAsync(Ct);
            }

            await using var scope = PlatformServices.Build(database).CreateAsyncScope();
            var reads = new BaselineReads(scope.ServiceProvider.GetRequiredService<PlatformDbContext>(), Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }),
                Options.Create(new BaselineOptions()));
            var summary = (await reads.SummaryAsync(tenant, rule, now, Ct))!;

            Assert.Equal((3, 1, 3), (summary.Subjects, summary.Ready, summary.LearnedDays));
            Assert.Equal(now.AddMinutes(1).ToUnixTimeMilliseconds(), summary.ComputedAt!.Value.ToUnixTimeMilliseconds());
        }

        // ─── tenancy ───

        [Fact]
        public async Task Another_tenants_rows_are_never_read_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var other = new PlatformTenant { Key = "0193f0aa-0000-7000-8000-0000000000b2", DisplayName = "other" };
            await using (var db = database.Context())
            {
                db.Tenants.Add(other);
                await db.SaveChangesAsync(Ct);
            }
            var now = DateTimeOffset.UtcNow;
            var definition = Baseline();
            // Only tenant B has learned rows, under the same rule key and subject.
            var (_, mine) = await AddRuleAsync(database, definition);
            var (_, theirs) = await AddRuleAsync(database, definition, tenant: other.Id);
            await using (var db = database.Context())
            {
                db.RuleBaselineCursors.Add(new RuleBaselineCursor { TenantId = other.Id, RuleId = theirs.Id, SourceHash = BaselineSettings.SourceHash(definition), LearningFrom = now, SampledTo = now });
                db.RuleBaselines.Add(new RuleBaseline { TenantId = other.Id, RuleId = theirs.Id, SubjectKey = Subject, Bucket = -1, Centre = 0.05, Mad = 0.01, Count = 4000, LearnedDays = 14, ComputedAt = now });
                db.RuleBaselineSamples.Add(new RuleBaselineSample { TenantId = other.Id, RuleId = theirs.Id, SubjectKey = Subject, Day = DateOnly.FromDateTime(now.UtcDateTime), Values = [0.05] });
                await db.SaveChangesAsync(Ct);
            }
            await using var services = PlatformServices.Build(database);

            Assert.True(services.GetRequiredService<RuleTemplates>().Registry.TryGetProvider("baseline", out var provider));
            Assert.Empty(await provider.ResolveAsync(definition.ToSpec(), definition.ThresholdSource!.Settings, [Subject], now, Ct));
            await using (var scope = services.CreateAsyncScope())
            {
                var reads = new BaselineReads(scope.ServiceProvider.GetRequiredService<PlatformDbContext>(), Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }),
                    Options.Create(new BaselineOptions()));
                Assert.Empty(await reads.BandsAsync(mine.TenantId, Subject, null, now.AddHours(-1), now, now, Ct));
                Assert.Equal(0, (await reads.SummaryAsync(mine.TenantId, mine, now, Ct))!.Subjects);
            }
            // The worker of tenant A neither reads nor sweeps B's rows.
            await Worker(database, new Clock(now)).PassAsync(Ct);
            await using var check = database.Context();
            Assert.Equal(1, await check.RuleBaselines.CountAsync(b => b.TenantId == other.Id, Ct));
            Assert.Equal(1, await check.RuleBaselineSamples.CountAsync(b => b.TenantId == other.Id, Ct));
        }

        // ─── the migration ───

        [Fact]
        public async Task Migration_applies_on_database_with_3a_rules_and_alerts_and_down_drops_only_baseline_tables_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateEmptyDatabaseAsync();
            await using var db = database.Context();
            var migrator = db.GetService<IMigrator>();
            const string Before = "20261206114444_Phase3aAssessments";
            await migrator.MigrateAsync(Before, Ct);
            db.Tenants.Add(new PlatformTenant { Key = LocalStack.TenantKey, DisplayName = "t" });
            await db.SaveChangesAsync(Ct);
            var (_, rule) = await AddRuleAsync(database, Baseline());
            await FiringAsync(database, rule);

            await migrator.MigrateAsync(null, Ct);
            Assert.Equal(3, await TablesAsync(database));
            await migrator.MigrateAsync(Before, Ct);
            Assert.Equal(0, await TablesAsync(database));
            Assert.Equal(1, await db.Alerts.CountAsync(Ct));
            Assert.Equal(1, await db.Rules.CountAsync(Ct));
        }

        private static async Task<long> TablesAsync(ScratchDatabase database)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_tables WHERE schemaname = 'public' AND tablename LIKE 'rule_baseline%'", connection);
            return (long)(await command.ExecuteScalarAsync(Ct))!;
        }

        [Fact]
        public async Task Pending_migration_with_migrate_false_stops_host_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using (var db = database.Context())
            {
                await db.GetService<IMigrator>().MigrateAsync("20261206114444_Phase3aAssessments", Ct);
            }
            await using var factory = new ApiTests.ApiFactory(database, settings: new Dictionary<string, string>
            {
                ["Database:Migrate"] = "false", ["Notifications:Database:Migrate"] = "false", ["Rules:Enabled"] = "true",
            });
            var e = await Assert.ThrowsAnyAsync<InvalidOperationException>(async () =>
            {
                using var client = factory.CreateClient();
                await client.GetAsync("/health/ready", Ct);
            });
            Assert.Contains("RuleBaselines", e.Message);
        }

        // ─── the worker's cursor (ClickHouse holds nothing for these subjects) ───

        internal static BaselineWorker Worker(ScratchDatabase database, TimeProvider clock, string? clickHouse = null, BaselineOptions? options = null,
            string timeZone = "UTC", Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null)
        {
            var services = new ServiceCollection().AddDbContext<PlatformDbContext>(o =>
            {
                PlatformDbContext.Configure(o, database.ConnectionString);
                if (interceptor is not null) o.AddInterceptors(interceptor);
            }).BuildServiceProvider();
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            var templates = new RuleTemplates(new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = clickHouse ?? LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile })),
                scopes: scopes) { Started = DateTimeOffset.MinValue };
            return new BaselineWorker(scopes, templates, Options.Create(options ?? new BaselineOptions { WindowsPerPass = 100 }), Options.Create(new RulesOptions()),
                Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey, TimeZone = timeZone }), clock, NullLogger<BaselineWorker>.Instance);
        }

        internal static async Task<RuleBaselineCursor?> CursorAsync(ScratchDatabase database, Guid ruleId)
        {
            await using var db = database.Context();
            return await db.RuleBaselineCursors.AsNoTracking().SingleOrDefaultAsync(c => c.RuleId == ruleId, Ct);
        }

        internal static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        [Fact]
        public async Task Backfill_moves_the_cursor_within_budget_and_rerun_is_idempotent_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (_, rule) = await AddRuleAsync(database, Baseline());
            var clock = new Clock(Start);
            var worker = Worker(database, clock);

            Assert.Equal(100, await worker.PassAsync(Ct));
            var cursor = (await CursorAsync(database, rule.Id))!;
            Assert.Equal(Start.AddDays(-14), cursor.LearningFrom);
            Assert.Equal(Start.AddDays(-14).AddMinutes(500), cursor.SampledTo);
            Assert.Equal(100, await worker.PassAsync(Ct));
            Assert.Equal(Start.AddDays(-14).AddMinutes(1000), (await CursorAsync(database, rule.Id))!.SampledTo);
        }

        [Fact]
        public async Task A_deployment_renamed_to_its_id_keeps_its_old_tenant_row_and_still_learns_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var renamed = Guid.NewGuid();
            await using (var db = database.Context())
            {
                await db.Tenants.Where(t => t.Key == LocalStack.TenantKey).ExecuteDeleteAsync(Ct);
                db.Tenants.Add(new PlatformTenant { Id = renamed, Key = LocalStack.TenantKey, DisplayName = "Renamed" });
                await db.SaveChangesAsync(Ct);
            }
            var (tenant, rule) = await AddRuleAsync(database, Baseline());
            Assert.Equal(renamed, tenant);
            Assert.NotEqual(PlatformOptions.TenantId(LocalStack.TenantKey), tenant);

            await Worker(database, new Clock(Start)).PassAsync(Ct);
            Assert.Equal(tenant, (await CursorAsync(database, rule.Id))!.TenantId);
        }

        [Fact]
        public async Task ClickHouse_down_keeps_cursor_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (_, rule) = await AddRuleAsync(database, Baseline());
            await Worker(database, new Clock(Start)).PassAsync(Ct);
            var before = (await CursorAsync(database, rule.Id))!.SampledTo;

            await Assert.ThrowsAnyAsync<Exception>(() => Worker(database, new Clock(Start), LocalStack.ClickHouseDown).PassAsync(Ct));
            Assert.Equal(before, (await CursorAsync(database, rule.Id))!.SampledTo);
        }

        [Fact]
        public async Task Scope_edit_resets_k_edit_does_not_and_a_fixed_rule_is_swept_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (_, rule) = await AddRuleAsync(database, Baseline());
            var clock = new Clock(Start);
            var worker = Worker(database, clock);
            await worker.PassAsync(Ct);
            var learned = (await CursorAsync(database, rule.Id))!.SampledTo;

            async Task SaveAsync(RuleDefinition definition)
            {
                await using var db = database.Context();
                await db.Rules.Where(r => r.Id == rule.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Definition, definition.ToJson()), Ct);
            }

            await SaveAsync(Baseline(settings: """{"deviations":5,"floor":0.2}"""));
            await worker.PassAsync(Ct);
            Assert.True((await CursorAsync(database, rule.Id))!.SampledTo > learned);

            await SaveAsync(Baseline(configure: r => r.Service = "shop/billing"));
            await worker.PassAsync(Ct);
            Assert.Equal(Start.AddDays(-14).AddMinutes(500), (await CursorAsync(database, rule.Id))!.SampledTo);

            await SaveAsync(Fixed());
            await worker.PassAsync(Ct);
            Assert.Null(await CursorAsync(database, rule.Id));
        }

        [Fact]
        public async Task Disabled_then_enabled_catches_up_within_history_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (_, rule) = await AddRuleAsync(database, Baseline());
            await Worker(database, new Clock(Start)).PassAsync(Ct);
            await using (var db = database.Context())
            {
                await db.Rules.Where(r => r.Id == rule.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Enabled, false), Ct);
            }
            var later = new Clock(Start.AddDays(30));
            await Worker(database, later).PassAsync(Ct);
            Assert.NotNull(await CursorAsync(database, rule.Id));   // a disabled rule keeps its rows
            await using (var db = database.Context())
            {
                await db.Rules.Where(r => r.Id == rule.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Enabled, true), Ct);
            }
            await Worker(database, later).PassAsync(Ct);
            Assert.Equal(later.Now.AddDays(-14).AddMinutes(500), (await CursorAsync(database, rule.Id))!.SampledTo);
        }

        [Fact]
        public async Task Stored_baseline_reaches_the_evaluator_and_its_evidence_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var definition = Baseline();
            var (tenant, rule) = await AddRuleAsync(database, definition);
            var now = DateTimeOffset.UtcNow;
            await using (var db = database.Context())
            {
                db.RuleBaselineCursors.Add(new RuleBaselineCursor { TenantId = tenant, RuleId = rule.Id, SourceHash = BaselineSettings.SourceHash(definition), LearningFrom = now, SampledTo = now });
                db.RuleBaselines.Add(new RuleBaseline { TenantId = tenant, RuleId = rule.Id, SubjectKey = Subject, Bucket = -1, Centre = 0.05, Mad = 0.01, Count = 4000, LearnedDays = 14, ComputedAt = now });
                await db.SaveChangesAsync(Ct);
            }
            await using var services = PlatformServices.Build(database);
            Assert.True(services.GetRequiredService<RuleTemplates>().Registry.TryGetProvider("baseline", out var provider));
            var resolved = await provider.ResolveAsync(definition.ToSpec(), definition.ThresholdSource!.Settings, [Subject, "service:other@production"], now, Ct);
            Assert.Equal([Subject], resolved.Keys);
            Assert.Equal("0.05", ((IThresholdDetail)resolved).Detail(Subject)!["centre"]);
            // Stale, or learned from another definition: no data.
            Assert.Empty(await provider.ResolveAsync(definition.ToSpec(), definition.ThresholdSource!.Settings, [Subject], now.AddHours(4), Ct));
            var edited = Baseline(configure: r => r.MinimumSamples = 20);
            Assert.Empty(await provider.ResolveAsync(edited.ToSpec(), edited.ThresholdSource!.Settings, [Subject], now, Ct));
        }
    }
}
