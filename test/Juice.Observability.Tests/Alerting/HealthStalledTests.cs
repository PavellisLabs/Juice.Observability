using Juice.MediatR;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Rules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.Alerting
{
    /// <summary>
    /// HealthStalled reads the age of the newest health state in PostgreSQL. What a missing state reads is a pure function and runs without the stack;
    /// the lifecycle, tenancy and seeding run against a scratch database through <c>EvaluateRuleHandler</c> (ClickHouse is unused).
    /// </summary>
    public class HealthStalledTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        // An hour back, on the minute: the evaluator never reads a time ahead of its clock (EvaluateRule.AsOf is clamped to now), so a future At would put every state ahead of it.
        private static readonly DateTimeOffset At = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.AddHours(-1).Ticks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, TimeSpan.Zero);

        private static RuleDefinition Stalled(Action<RuleDefinition>? configure = null)
        {
            var rule = new RuleDefinition { Key = "platform-health-stalled", Name = "Platform health stalled", Template = RuleTemplate.HealthStalled, Severity = AlertSeverity.Critical,
                Threshold = 5, RecoveryThreshold = 1, ForDuration = TimeSpan.Zero };   // as shipped
            configure?.Invoke(rule);
            return rule;
        }

        private static IReadOnlyList<RuleDefinition> ShippedRules()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) dir = dir.Parent!;
            return new ConfigurationBuilder().AddJsonFile(Path.Combine(dir.FullName, "deploy", "local", "rules.json")).Build().GetSection("Rules").Get<RulesOptions>()!.Definitions;
        }

        // ─── what the platform reads, without a database ───

        [Fact]
        public void The_age_is_the_value_and_classifies_with_the_shipped_thresholds()
        {
            var rule = Assert.Single(ShippedRules(), r => r.Key == "platform-health-stalled");
            Condition Read(RuleObservation o) => AlertLifecycle.Classify(rule, o.Value, o.Samples);

            Assert.Equal(Condition.Breach, Read(RuleTemplates.HealthStalled(At, At - TimeSpan.FromMinutes(6))));
            Assert.Equal(Condition.Breach, Read(RuleTemplates.HealthStalled(At, At - TimeSpan.FromMinutes(5.1))));
            Assert.Equal(Condition.Band, Read(RuleTemplates.HealthStalled(At, At - TimeSpan.FromMinutes(3))));
            Assert.Equal(Condition.Recovered, Read(RuleTemplates.HealthStalled(At, At - TimeSpan.FromSeconds(30))));
        }

        // The Console shows evidence keys other than from and to as written (ux2-alerts rejects a number with a long fraction): times are whole seconds.
        [Fact]
        public void Evidence_times_are_whole_seconds_and_nothing_reads_as_an_unformatted_number()
        {
            var at = At.AddTicks(1234567);
            var observation = RuleTemplates.HealthStalled(at, at - TimeSpan.FromMinutes(6) - TimeSpan.FromTicks(7654321));
            var rule = Stalled();

            var evidence = EvaluateRuleHandler.Evidence(rule, at - rule.Window, at, observation, Condition.Breach, RuleThresholds.Fixed(rule));

            var last = At - TimeSpan.FromMinutes(6) - TimeSpan.FromSeconds(1);   // the state's 0.64 s fraction is cut
            Assert.Equal(last.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), evidence["lastSuccess"]);
            Assert.DoesNotContain(evidence, e => e.Key is not ("from" or "to") && System.Text.RegularExpressions.Regex.IsMatch(e.Value, @"\d\.\d{4,}"));   // from and to are formatted by the Console
            Assert.Contains($"since {last:yyyy-MM-dd HH:mm} UTC", AlertExplainer.Explain(rule, evidence, AlertState.Firing, "platform:health").Why);
        }

        [Fact]
        public void No_state_is_no_data_never_an_age()
        {
            var observation = RuleTemplates.HealthStalled(At, null);

            Assert.Null(observation.Value);
            Assert.Equal("no_health_state", observation.Detail!["held"]);
            Assert.Equal(Condition.NoData, AlertLifecycle.Classify(Stalled(), observation.Value, observation.Samples));
        }

        [Fact]
        public void A_host_that_is_starting_holds_even_when_the_states_are_old()
        {
            var starting = RuleTemplates.HealthStalled(At, At - TimeSpan.FromHours(2), starting: true);

            Assert.Null(starting.Value);
            Assert.Equal(Condition.NoData, AlertLifecycle.Classify(Stalled(), starting.Value, starting.Samples));
        }

        // The hold runs on the host's own clock now, not on the evaluation's time (which a rule that catches up, or a test, puts in the past).
        [Fact]
        public void The_startup_hold_ends_a_health_interval_and_a_minute_after_the_host_clock_started()
        {
            var clock = new Clock(DateTimeOffset.Parse("2026-12-05T10:00:00Z"));
            var templates = new RuleTemplates(new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = "Host=none" })), clock: clock);

            Assert.True(templates.Starting);
            clock.Now += TimeSpan.FromSeconds(89);
            Assert.True(templates.Starting);
            clock.Now += TimeSpan.FromSeconds(2);
            Assert.False(templates.Starting);   // 30 s interval + 1 min = 90 s
        }

        private sealed class Clock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }

        [Fact]
        public void A_state_stamped_ahead_of_the_clock_reads_0_and_the_subject_is_the_deployment()
        {
            var ahead = RuleTemplates.HealthStalled(At, At + TimeSpan.FromMinutes(2));

            Assert.Equal(0, ahead.Value);
            Assert.Equal(Condition.Recovered, AlertLifecycle.Classify(Stalled(), ahead.Value, ahead.Samples));
            Assert.Equal(("platform:health", HealthSubject.Host, ""), (ahead.SubjectKey, ahead.SubjectType, ahead.Host));
        }

        [Fact]
        public void Validation_refuses_small_thresholds_and_a_scope()
        {
            string Errors(Action<RuleDefinition> configure) => string.Join("\n", Stalled(configure).Validate());

            Assert.Equal("", Errors(_ => { }));
            Assert.Contains("health stalled thresholds are minutes", Errors(r => r.Threshold = 0));
            Assert.Contains("health stalled thresholds are minutes", Errors(r => r.RecoveryThreshold = 5));
            Assert.Contains("health stalled thresholds are minutes", Errors(r => r.RecoveryThreshold = -1));
            Assert.Contains("takes no Service or Environment", Errors(r => r.Service = "web"));
            Assert.Contains("takes no Service or Environment", Errors(r => r.Environment = "prod"));
            Assert.Contains("only host rules take Host", Errors(r => r.Host = "h"));
        }

        [Fact]
        public void The_shipped_rules_json_has_platform_health_stalled_enabled_and_Critical()
        {
            var rule = Assert.Single(ShippedRules(), r => r.Key == "platform-health-stalled");

            Assert.Empty(rule.Validate());
            Assert.Equal((RuleTemplate.HealthStalled, AlertSeverity.Critical, true, 5d, 1d), (rule.Template, rule.Severity, rule.Enabled, rule.Threshold, rule.Recovery));
            Assert.Equal((TimeSpan.Zero, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)), (rule.ForDuration, rule.Window, rule.RecoveryDuration, rule.Cooldown));
        }

        // ─── against the scratch database ───

        [Fact]
        public async Task A_stalled_pass_fires_Critical_once_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var rule = await AddRuleAsync(database);
            var evaluator = Evaluator(database);
            await SetAsync(database, "web", At - TimeSpan.FromMinutes(6));
            await SetAsync(database, "api", At - TimeSpan.FromDays(3));   // a straggler the pass skips: max, not min

            Assert.Equal(1, (await evaluator.EvaluateAsync(rule, At, Ct)).Fired);
            Assert.Equal(0, (await evaluator.EvaluateAsync(rule, At + TimeSpan.FromMinutes(1), Ct)).Opened);
            await using (var db = database.Context())
            {
                var alert = await db.Alerts.SingleAsync(Ct);
                Assert.Equal(("platform:health", AlertState.Firing, AlertSeverity.Critical), (alert.SubjectKey, alert.State, alert.Severity));
                Assert.Contains("lastSuccess", alert.Evidence.Keys);
                Assert.Equal((0, 0), (await db.Environments.CountAsync(Ct), await db.Resources.CountAsync(Ct)));   // no "unspecified" environment, no host
            }
        }

        [Fact]
        public async Task A_recent_success_beside_stragglers_is_quiet_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var rule = await AddRuleAsync(database);
            await SetAsync(database, "web", At - TimeSpan.FromSeconds(30));
            await SetAsync(database, "api", At - TimeSpan.FromDays(3));

            Assert.Equal(0, (await Evaluator(database).EvaluateAsync(rule, At, Ct)).Opened);
        }

        [Fact]
        public async Task A_fresh_install_is_quiet_and_retiring_every_subject_holds_a_firing_alert_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var rule = await AddRuleAsync(database);
            var evaluator = Evaluator(database);

            Assert.Equal(0, (await evaluator.EvaluateAsync(rule, At, Ct)).Opened);

            await SetAsync(database, "web", At - TimeSpan.FromMinutes(6));
            await evaluator.EvaluateAsync(rule, At, Ct);
            await using (var db = database.Context()) await db.HealthSnapshots.ExecuteDeleteAsync(Ct);
            await evaluator.EvaluateAsync(rule, At + TimeSpan.FromMinutes(10), Ct);

            await using var after = database.Context();
            var alert = await after.Alerts.SingleAsync(Ct);
            Assert.Equal((AlertState.Firing, true, "no_health_state"), (alert.State, alert.NoData, alert.Evidence["held"]));
        }

        [Fact]
        public async Task It_resolves_after_RecoveryDuration_and_the_band_keeps_its_state_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var rule = await AddRuleAsync(database);
            var evaluator = Evaluator(database);

            async Task<AlertState> StepAsync(double minute, double ageMinutes)
            {
                var at = At + TimeSpan.FromMinutes(minute);
                await SetAsync(database, "web", at - TimeSpan.FromMinutes(ageMinutes));
                await evaluator.EvaluateAsync(rule, at, Ct);
                await using var db = database.Context();
                return (await db.Alerts.SingleAsync(Ct)).State;
            }

            Assert.Equal(AlertState.Firing, await StepAsync(0, 6));
            Assert.Equal(AlertState.Firing, await StepAsync(1, 3));   // between 1 and 5 min: not recovered
            await using (var db = database.Context()) Assert.Null((await db.Alerts.SingleAsync(Ct)).RecoveringSince);
            Assert.Equal(AlertState.Firing, await StepAsync(2, 0.5));   // recovery starts
            Assert.Equal(AlertState.Resolved, await StepAsync(4, 0.5)); // 2 min of recovery
        }

        [Fact]
        public async Task Other_tenants_states_never_keep_this_one_quiet_and_an_unknown_tenant_fails_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using (var db = database.Context())
            {
                db.Tenants.Add(new PlatformTenant { Key = "other", DisplayName = "other" });
                await db.SaveChangesAsync(Ct);
            }
            await SetAsync(database, "web", At - TimeSpan.FromMinutes(8));
            await SetAsync(database, "theirs", At - TimeSpan.FromSeconds(10), tenant: "other");
            var templates = new RuleTemplates(new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile })),
                scopes: new ServiceCollection().AddDbContext<PlatformDbContext>(o => PlatformDbContext.Configure(o, database.ConnectionString)).BuildServiceProvider()
                    .GetRequiredService<IServiceScopeFactory>()) { Started = DateTimeOffset.MinValue };
            var window = new TelemetryWindow(LocalStack.TenantKey, At - TimeSpan.FromMinutes(5), At, 1000);

            Assert.Equal(8, Assert.Single(await templates.ObserveHealthStalledAsync(window, Ct)).Value);
            var preview = new List<RuleObservation>();
            await RuleTemplates.AsPreviewAsync(async () => preview.AddRange(await templates.ObserveHealthStalledAsync(window, Ct)));
            Assert.Empty(preview);   // a preview has no history of the health states to read
            await Assert.ThrowsAsync<InvalidOperationException>(() => templates.ObserveHealthStalledAsync(window with { TenantKey = "missing" }, Ct));
        }

        [Fact]
        public async Task Seeding_creates_the_rule_once_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var definitions = ShippedRules();
            await using var services = PlatformServices.Build(database);

            async Task<int> ProvisionAsync()
            {
                using var context = PlatformMessageContext.Begin("rules");
                await using var scope = services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new ProvisionRules(definitions), Ct);
            }

            Assert.Equal(definitions.Count, await ProvisionAsync());
            Assert.Equal(0, await ProvisionAsync());
            await using var db = database.Context();
            var rule = await db.Rules.SingleAsync(r => r.Key == "platform-health-stalled", Ct);
            Assert.Equal((RuleTemplate.HealthStalled, AlertSeverity.Critical, true), (rule.Template, rule.Severity, rule.Enabled));
        }

        // ─── helpers ───

        private static RuleEvaluator Evaluator(ScratchDatabase database) => PlatformServices.Evaluator(database, rules: new RulesOptions { Lag = TimeSpan.Zero });

        private static async Task<Rule> AddRuleAsync(ScratchDatabase database, RuleDefinition? definition = null)
        {
            definition ??= Stalled();
            await using var db = database.Context();
            var rule = new Rule
            {
                TenantId = (await db.Tenants.SingleAsync(t => t.Key == LocalStack.TenantKey, Ct)).Id, Key = definition.Key, Name = definition.Name, Template = definition.Template,
                Severity = definition.Severity, Definition = definition.ToJson(), DefinitionHash = definition.Hash(), LoadedAt = DateTimeOffset.UtcNow,
            };
            db.Rules.Add(rule);
            await db.SaveChangesAsync(Ct);
            return rule;
        }

        /// <summary>What a health pass leaves for one service: a state evaluated at <paramref name="evaluatedAt"/>.</summary>
        private static async Task SetAsync(ScratchDatabase database, string name, DateTimeOffset evaluatedAt, string tenant = LocalStack.TenantKey)
        {
            await using var db = database.Context();
            var tenantId = (await db.Tenants.SingleAsync(t => t.Key == tenant, Ct)).Id;
            var service = await db.Services.SingleOrDefaultAsync(s => s.TenantId == tenantId && s.Name == name && s.Namespace == "", Ct)
                ?? db.Services.Add(new Service { TenantId = tenantId, Namespace = "", Name = name, FirstSeen = evaluatedAt, LastSeen = evaluatedAt }).Entity;
            var snapshot = await db.HealthSnapshots.SingleOrDefaultAsync(h => h.SubjectId == service.Id, Ct)
                ?? db.HealthSnapshots.Add(new HealthSnapshot { TenantId = tenantId, SubjectType = HealthSubject.Service, SubjectId = service.Id, PolicyVersion = "test" }).Entity;
            (snapshot.State, snapshot.Since, snapshot.EvaluatedAt, snapshot.LastEvidenceAt) = (HealthState.Healthy, evaluatedAt, evaluatedAt, evaluatedAt);
            (snapshot.EvidenceFrom, snapshot.EvidenceTo) = (evaluatedAt - TimeSpan.FromMinutes(5), evaluatedAt);
            await db.SaveChangesAsync(Ct);
        }
    }
}
