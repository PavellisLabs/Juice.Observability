using System.Text.RegularExpressions;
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
    /// ServiceDown reads the health states in PostgreSQL. The decisions (what is held, what reads 0 or 1) are a pure function and run without the stack;
    /// the lifecycle, tenancy, concurrency and seeding run against a scratch database through <c>EvaluateRuleHandler</c> (ClickHouse is unused).
    /// </summary>
    public class ServiceDownTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly DateTimeOffset At = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        private static readonly TimeSpan Window = TimeSpan.FromMinutes(5), Grace = TimeSpan.FromMinutes(5);

        private static RuleTemplates.ServiceHealth Service(string name, string env, HealthState state, TimeSpan? offlineFor = null, DateTimeOffset? evaluatedAt = null)
            => new("", name, env, state, At - (offlineFor ?? TimeSpan.FromMinutes(6)), At - (offlineFor ?? TimeSpan.FromMinutes(6)), evaluatedAt ?? At, ["no_telemetry"]);

        private static IReadOnlyList<RuleObservation> Observe(params RuleTemplates.ServiceHealth[] states) => RuleTemplates.ServiceDown(At, Window, Grace, states, []);

        private static RuleObservation Of(IReadOnlyList<RuleObservation> observations, string subject) => Assert.Single(observations, o => o.SubjectKey == subject);

        // ─── what a service reads, without a database ───

        [Fact]
        public void An_Offline_service_reads_1_and_says_why()
        {
            var down = Of(Observe(Service("web", "prod", HealthState.Offline), Service("api", "prod", HealthState.Healthy)), "service:web@prod");

            var since = (At - Grace - TimeSpan.FromMinutes(1)).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
            Assert.Equal(1, down.Value);
            Assert.Equal(new[] { "Offline", since, since, "00:05:00", "no_telemetry" },
                new[] { "state", "offlineSince", "lastEvidence", "grace", "reasons" }.Select(k => down.Detail![k]));
        }

        // The Console shows evidence keys other than from and to as written (ux2-alerts rejects a number with a long fraction): times are whole seconds.
        [Fact]
        public void Evidence_times_are_whole_seconds_and_nothing_reads_as_an_unformatted_number()
        {
            var fraction = new Regex(@"d.d{4,}");
            var at = At.AddTicks(1234567);
            var down = Of(RuleTemplates.ServiceDown(at, Window, Grace, [new("", "web", "prod", HealthState.Offline, at - Grace, at - Grace, at, ["no_telemetry"]),
                Service("api", "prod", HealthState.Healthy)], []), "service:web@prod");
            var rule = new RuleDefinition { Key = "service-down", Name = "n", Template = RuleTemplate.ServiceDown };

            var evidence = EvaluateRuleHandler.Evidence(rule, at - Window, at, down, Condition.Breach, RuleThresholds.Fixed(rule));

            Assert.Equal("2026-12-04T09:55:00Z", evidence["offlineSince"]);
            Assert.Equal("2026-12-04T09:55:00Z", evidence["lastEvidence"]);
            Assert.DoesNotContain(evidence, e => e.Key is not ("from" or "to") && fraction.IsMatch(e.Value));   // from and to are formatted by the Console
        }

        public static IEnumerable<object[]> NotOffline => Enum.GetValues<HealthState>().Where(s => s != HealthState.Offline).Select(s => new object[] { s });

        // Only the literal Offline breaches: a state added later (Idle, Terminated) reads 0 until someone decides otherwise.
        [Theory]
        [MemberData(nameof(NotOffline))]
        public void Every_other_state_reads_0(HealthState state)
        {
            var observations = Observe(Service("web", "prod", state, TimeSpan.Zero), Service("api", "prod", HealthState.Healthy));

            Assert.Equal(0, Of(observations, "service:web@prod").Value);
            Assert.Equal(0, Of(observations, "environment:prod").Value);
        }

        [Fact]
        public void Stale_health_holds_everything()
        {
            var stale = At - Window - TimeSpan.FromSeconds(1);

            var observations = Observe(Service("web", "prod", HealthState.Offline, evaluatedAt: stale), Service("api", "prod", HealthState.Healthy, evaluatedAt: At));

            Assert.All(observations, o => Assert.Null(o.Value));
            Assert.All(observations, o => Assert.Equal("health_stale", o.Detail!["held"]));
            Assert.Equal(3, observations.Count);   // both services and the environment
            Assert.Null(Of(RuleTemplates.ServiceDown(At, Window, Grace, [Service("web", "prod", HealthState.Offline, evaluatedAt: stale)], [("", "gone", "prod")]), "service:gone@prod").Value);
        }

        [Fact]
        public void A_silent_environment_is_one_observation_and_holds_its_services()
        {
            var silent = Enumerable.Range(0, 30).Select(i => Service($"svc{i}", "a", HealthState.Offline)).ToArray();
            var other = new[] { Service("web", "b", HealthState.Offline), Service("api", "b", HealthState.Healthy) };

            var observations = Observe([.. silent, .. other]);

            Assert.Equal(30, observations.Count(o => o.Detail!.TryGetValue("held", out var h) && h == "environment_silent" && o.Value is null));
            var environment = Of(observations, "environment:a");
            Assert.Equal(1, environment.Value);
            Assert.Equal(("environment", "30", (At - TimeSpan.FromMinutes(6)).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")), (environment.Detail!["scope"], environment.Detail["services"], environment.Detail["lastEvidence"]));
            Assert.Equal(1, Of(observations, "service:web@b").Value);   // environment b is unaffected
            Assert.Equal(0, Of(observations, "environment:b").Value);

            // A fresh service in a: the environment alert reads 0 and the services are read again.
            var recovered = Observe([.. silent, Service("fresh", "a", HealthState.Healthy), .. other]);
            Assert.Equal(0, Of(recovered, "environment:a").Value);
            Assert.Equal(30, recovered.Count(o => o.Value == 1 && o.SubjectKey.StartsWith("service:svc", StringComparison.Ordinal)));
        }

        [Fact]
        public void A_service_scope_reports_that_service_only_and_silence_is_the_environments()
        {
            var fresh = RuleTemplates.ServiceDown(At, Window, Grace, [Service("web", "prod", HealthState.Offline), Service("api", "prod", HealthState.Healthy)], [], "web", "");
            Assert.Equal(["service:web@prod"], fresh.Select(o => o.SubjectKey));
            Assert.Equal(1, fresh[0].Value);

            // Nothing in the environment has telemetry: a rule that names the service still reads it (one alert per rule, no storm), and raises no environment alert.
            var lone = RuleTemplates.ServiceDown(At, Window, Grace, [Service("web", "prod", HealthState.Offline), Service("api", "prod", HealthState.Offline)], [], "web", "");
            Assert.Equal(1, Assert.Single(lone).Value);
            Assert.Equal(1, Assert.Single(RuleTemplates.ServiceDown(At, Window, Grace, [Service("web", "prod", HealthState.Offline)], [], "web", "")).Value);
        }

        [Fact]
        public void An_environment_whose_Offline_services_are_all_past_the_day_is_held_not_resolved()
        {
            var dead = new[] { Service("a", "prod", HealthState.Offline, TimeSpan.FromDays(2)), Service("b", "prod", HealthState.Offline, TimeSpan.FromDays(13)) };

            var observations = Observe(dead);

            var environment = Of(observations, "environment:prod");
            Assert.Null(environment.Value);   // an open environment alert keeps its state, and none opens
            Assert.Equal(("offline_over_1d", "environment"), (environment.Detail!["held"], environment.Detail["scope"]));
            Assert.All(observations, o => Assert.Null(o.Value));
            Assert.Equal(0, Of(Observe([.. dead, Service("ok", "prod", HealthState.Healthy)]), "environment:prod").Value);   // a fresh service is a real recovery
        }

        [Fact]
        public void An_open_environment_alert_whose_services_are_all_retired_reads_0()
        {
            var gone = RuleTemplates.ServiceDown(At, Window, Grace, [Service("api", "other", HealthState.Healthy)], [], openEnvironments: ["prod", "other"]);

            var prod = Of(gone, "environment:prod");
            Assert.Equal(0, prod.Value);   // no state of prod is left: the alert closes
            Assert.Equal("environment", prod.Detail!["scope"]);
            Assert.Single(gone, o => o.SubjectKey == "environment:other");   // an environment with states is observed once
            Assert.Null(Of(RuleTemplates.ServiceDown(At, Window, Grace, [Service("api", "other", HealthState.Offline, evaluatedAt: At - Window - TimeSpan.FromSeconds(1))], [], openEnvironments: ["prod"]), "environment:prod").Value);   // stale health still holds
        }

        [Fact]
        public void A_service_past_the_day_beside_one_inside_it_is_held_while_the_other_reads()
        {
            var mixed = new[] { Service("old", "prod", HealthState.Offline, TimeSpan.FromHours(25)), Service("new", "prod", HealthState.Offline, TimeSpan.FromHours(2)) };

            var silent = Observe(mixed);
            Assert.Equal(1, Of(silent, "environment:prod").Value);   // nothing fresh, one Offline within the day
            Assert.Equal("offline_over_1d", Of(silent, "service:old@prod").Detail!["held"]);
            Assert.Equal("environment_silent", Of(silent, "service:new@prod").Detail!["held"]);

            var fresh = Observe([.. mixed, Service("ok", "prod", HealthState.Healthy)]);
            Assert.Equal(1, Of(fresh, "service:new@prod").Value);
            Assert.Equal("offline_over_1d", Of(fresh, "service:old@prod").Detail!["held"]);
            Assert.Equal(0, Of(fresh, "environment:prod").Value);
        }

        [Fact]
        public void An_environment_with_nothing_Offline_is_not_silent()
        {
            Assert.Equal(0, Of(Observe(Service("web", "prod", HealthState.Unknown), Service("api", "prod", HealthState.Unknown)), "environment:prod").Value);
        }

        [Theory]
        [InlineData(3)]
        [InlineData(13)]
        public void A_service_Offline_for_more_than_a_day_is_held_and_opens_nothing(int days)
        {
            var observations = Observe(Service("old", "prod", HealthState.Offline, TimeSpan.FromDays(days)), Service("api", "prod", HealthState.Healthy));

            var old = Of(observations, "service:old@prod");
            Assert.Null(old.Value);
            Assert.Equal("offline_over_1d", old.Detail!["held"]);
            Assert.Equal(0, Of(observations, "environment:prod").Value);
        }

        [Fact]
        public void The_day_is_inclusive_and_a_service_that_crosses_it_is_held()
        {
            var edge = Observe(Service("web", "prod", HealthState.Offline, TimeSpan.FromDays(1)), Service("api", "prod", HealthState.Healthy));
            var past = Observe(Service("web", "prod", HealthState.Offline, TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1)), Service("api", "prod", HealthState.Healthy));

            Assert.Equal(1, Of(edge, "service:web@prod").Value);
            Assert.Null(Of(past, "service:web@prod").Value);
        }

        [Fact]
        public void The_namespace_is_kept_and_missing_evidence_reads_empty()
        {
            var observation = Of(RuleTemplates.ServiceDown(At, Window, Grace,
                [new("shop", "orders", "prod", HealthState.Offline, At - Grace, null, At, []), Service("api", "prod", HealthState.Healthy)], []), "service:shop/orders@prod");

            Assert.Equal(("shop", "orders"), (observation.ServiceNamespace, observation.ServiceName));
            Assert.Equal(1, observation.Value);
            Assert.Equal("", observation.Detail!["lastEvidence"]);
        }

        [Fact]
        public void A_retired_service_reads_0_so_its_alert_closes()
        {
            var observations = RuleTemplates.ServiceDown(At, Window, Grace, [Service("api", "prod", HealthState.Healthy)], [("", "gone", "prod")]);

            var gone = Of(observations, "service:gone@prod");
            Assert.Equal(0, gone.Value);
            Assert.Equal("retired", gone.Detail!["state"]);
        }

        // ─── validation and the shipped rule ───

        [Fact]
        public void Validation_refuses_thresholds_and_a_host()
        {
            string Errors(Action<RuleDefinition> configure)
            {
                var rule = new RuleDefinition { Key = "service-down", Name = "n", Template = RuleTemplate.ServiceDown };
                configure(rule);
                return string.Join("\n", rule.Validate());
            }

            Assert.Equal("", Errors(_ => { }));
            Assert.Contains("service down thresholds are 0; set ForDuration", Errors(r => r.Threshold = 1));
            Assert.Contains("service down thresholds are 0; set ForDuration", Errors(r => r.RecoveryThreshold = 0.5));
            Assert.Contains("only host rules take Host", Errors(r => r.Host = "h"));
        }

        [Fact]
        public void The_shipped_rules_json_has_service_down_enabled_and_Critical()
        {
            var rule = Assert.Single(ShippedRules(), r => r.Key == "service-down");

            Assert.Empty(rule.Validate());
            Assert.Equal((RuleTemplate.ServiceDown, AlertSeverity.Critical, true, TimeSpan.FromMinutes(5), 0d), (rule.Template, rule.Severity, rule.Enabled, rule.ForDuration, rule.Threshold));
            Assert.Equal((0d, "00:05:00"), (rule.Recovery, rule.ForDuration.ToString("c")));
            Assert.Equal((TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)), (rule.Window, rule.RecoveryDuration, rule.Cooldown));   // the defaults
        }

        private static IReadOnlyList<RuleDefinition> ShippedRules()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) dir = dir.Parent!;
            return new ConfigurationBuilder().AddJsonFile(Path.Combine(dir.FullName, "deploy", "local", "rules.json")).Build().GetSection("Rules").Get<RulesOptions>()!.Definitions;
        }

        // ─── against the scratch database ───

        [Fact]
        public async Task Offline_service_fires_after_ForDuration_Critical_one_alert_per_service_and_environment_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var clock = new FixedClock(DateTimeOffset.UtcNow);
            var all = await AddRuleAsync(database, Down());
            var scoped = await AddRuleAsync(database, Down(r => (r.Key, r.Service, r.Environment) = ("down-web-prod", "web", "prod")));
            var evaluator = PlatformServices.Evaluator(database, clock);

            async Task SeedAsync(HealthState web)
            {
                foreach (var env in new[] { "prod", "staging" })
                {
                    await SetAsync(database, clock.Now, "web", env, web, clock.Now - TimeSpan.FromMinutes(6));
                    await SetAsync(database, clock.Now, "ok", env, HealthState.Healthy, clock.Now);
                }
            }

            await SeedAsync(HealthState.Offline);
            Assert.Equal(2, (await evaluator.EvaluateAsync(all, Ct)).Opened);
            Assert.Equal(1, (await evaluator.EvaluateAsync(scoped, Ct)).Opened);   // the rule's service and environment scope
            await using (var db = database.Context())
            {
                Assert.All(await db.Alerts.ToListAsync(Ct), a => Assert.Equal((AlertState.Pending, AlertSeverity.Critical), (a.State, a.Severity)));
            }

            clock.Now += TimeSpan.FromMinutes(5);
            await SeedAsync(HealthState.Offline);
            Assert.Equal(2, (await evaluator.EvaluateAsync(all, Ct)).Fired);
            await using (var db = database.Context())
            {
                Assert.Equal(new[] { "service:web@prod", "service:web@staging" }, await db.Alerts.Where(a => a.DedupKey.StartsWith("service-down|")).Select(a => a.SubjectKey).OrderBy(k => k).ToListAsync(Ct));
                Assert.Equal(["service:web@prod"], await db.Alerts.Where(a => a.DedupKey.StartsWith("down-web-prod|")).Select(a => a.SubjectKey).ToListAsync(Ct));
                Assert.Contains("grace", (await db.Alerts.FirstAsync(a => a.State == AlertState.Firing, Ct)).Evidence.Keys);
            }
        }

        [Fact]
        public async Task A_flap_is_damped_and_the_cooldown_holds_a_new_alert_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var clock = new FixedClock(DateTimeOffset.UtcNow);
            var rule = await AddRuleAsync(database, Down());
            var evaluator = PlatformServices.Evaluator(database, clock);
            var start = clock.Now;

            async Task<Alert> StepAsync(int minute, HealthState web)
            {
                clock.Now = start + TimeSpan.FromMinutes(minute);
                await SetAsync(database, clock.Now, "web", "prod", web, clock.Now - TimeSpan.FromMinutes(6));
                await SetAsync(database, clock.Now, "ok", "prod", HealthState.Healthy, clock.Now);
                await evaluator.EvaluateAsync(rule, Ct);
                await using var db = database.Context();
                return await db.Alerts.OrderByDescending(a => a.BreachStartedAt).FirstAsync(Ct);
            }

            await StepAsync(0, HealthState.Offline);
            Assert.Equal(AlertState.Firing, (await StepAsync(5, HealthState.Offline)).State);
            Assert.Equal(AlertState.Firing, (await StepAsync(6, HealthState.Healthy)).State);       // recovering, not resolved
            Assert.Null((await StepAsync(7, HealthState.Offline)).RecoveringSince);                 // the flap restarts recovery
            await StepAsync(8, HealthState.Healthy);
            Assert.Equal(AlertState.Resolved, (await StepAsync(10, HealthState.Healthy)).State);    // 2 min of recovery
            Assert.Equal(AlertState.Pending, (await StepAsync(11, HealthState.Offline)).State);
            Assert.Equal(AlertState.Pending, (await StepAsync(17, HealthState.Offline)).State);     // ForDuration met, cooldown (10 min after the resolve) not over
            Assert.Equal(AlertState.Firing, (await StepAsync(20, HealthState.Offline)).State);
        }

        [Fact]
        public async Task Silent_environment_raises_one_alert_and_a_fresh_service_resolves_it_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var clock = new FixedClock(DateTimeOffset.UtcNow);
            var rule = await AddRuleAsync(database, Down());
            var evaluator = PlatformServices.Evaluator(database, clock);

            async Task SeedAsync(bool fresh)
            {
                for (var i = 0; i < 30; i++) await SetAsync(database, clock.Now, $"svc{i}", "a", HealthState.Offline, clock.Now - TimeSpan.FromMinutes(6));
                await SetAsync(database, clock.Now, "web", "b", HealthState.Offline, clock.Now - TimeSpan.FromMinutes(6));
                await SetAsync(database, clock.Now, "ok", "b", HealthState.Healthy, clock.Now);
                if (fresh) await SetAsync(database, clock.Now, "fresh", "a", HealthState.Healthy, clock.Now);
            }

            await SeedAsync(fresh: false);
            await evaluator.EvaluateAsync(rule, Ct);
            clock.Now += TimeSpan.FromMinutes(5);
            await SeedAsync(fresh: false);
            await evaluator.EvaluateAsync(rule, Ct);
            await using (var db = database.Context())
            {
                var open = await db.Alerts.Where(a => a.State == AlertState.Firing).Select(a => a.SubjectKey).OrderBy(k => k).ToListAsync(Ct);
                Assert.Equal(new[] { "environment:a", "service:web@b" }, open);   // 30 services in a: one alert; b is unaffected
                Assert.Equal(2, await db.Alerts.CountAsync(Ct));
            }

            clock.Now += TimeSpan.FromMinutes(1);
            await SeedAsync(fresh: true);
            await evaluator.EvaluateAsync(rule, Ct);
            clock.Now += TimeSpan.FromMinutes(2);
            await SeedAsync(fresh: true);
            await evaluator.EvaluateAsync(rule, Ct);
            await using var after = database.Context();
            Assert.Equal(AlertState.Resolved, (await after.Alerts.SingleAsync(a => a.SubjectKey == "environment:a", Ct)).State);
        }

        [Fact]
        public async Task The_environment_alert_stays_open_past_a_day_and_a_scoped_rule_fires_for_a_lone_service_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var clock = new FixedClock(DateTimeOffset.UtcNow);
            var all = await AddRuleAsync(database, Down());
            var scoped = await AddRuleAsync(database, Down(r => (r.Key, r.Service) = ("down-lone", "lone")));
            var evaluator = PlatformServices.Evaluator(database, clock);
            var since = clock.Now - TimeSpan.FromMinutes(6);

            await SetAsync(database, clock.Now, "lone", "prod", HealthState.Offline, since);   // alone, so its environment is silent
            await evaluator.EvaluateAsync(all, Ct);
            await evaluator.EvaluateAsync(scoped, Ct);
            clock.Now += TimeSpan.FromMinutes(5);
            await SetAsync(database, clock.Now, "lone", "prod", HealthState.Offline, since);
            await evaluator.EvaluateAsync(all, Ct);
            await evaluator.EvaluateAsync(scoped, Ct);
            await using (var db = database.Context())
            {
                var firing = await db.Alerts.Where(a => a.State == AlertState.Firing).Select(a => a.DedupKey).OrderBy(k => k).ToListAsync(Ct);
                Assert.Equal(new[] { "down-lone|service:lone@prod", "service-down|environment:prod" }, firing);   // the scoped rule alerts for the service itself
            }

            // The outage goes past a day: the environment's alert is held, not resolved.
            clock.Now += TimeSpan.FromDays(1);
            await SetAsync(database, clock.Now, "lone", "prod", HealthState.Offline, since);
            await evaluator.EvaluateAsync(all, Ct);
            clock.Now += TimeSpan.FromMinutes(3);
            await SetAsync(database, clock.Now, "lone", "prod", HealthState.Offline, since);
            await evaluator.EvaluateAsync(all, Ct);
            await using var after = database.Context();
            var held = await after.Alerts.SingleAsync(a => a.DedupKey == "service-down|environment:prod", Ct);
            Assert.Equal((AlertState.Firing, true), (held.State, held.NoData));
        }

        [Fact]
        public async Task A_held_environment_alert_closes_when_its_services_are_retired_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var clock = new FixedClock(DateTimeOffset.UtcNow);
            var rule = await AddRuleAsync(database, Down());
            var evaluator = PlatformServices.Evaluator(database, clock);
            var since = clock.Now - TimeSpan.FromMinutes(6);
            await SetAsync(database, clock.Now, "lone", "prod", HealthState.Offline, since);
            await evaluator.EvaluateAsync(rule, Ct);
            clock.Now += TimeSpan.FromMinutes(5);
            await SetAsync(database, clock.Now, "lone", "prod", HealthState.Offline, since);
            await evaluator.EvaluateAsync(rule, Ct);
            clock.Now += TimeSpan.FromDays(15);   // past the day, then retired: discovery retires it and the health pass deletes its states
            await SetAsync(database, clock.Now, "lone", "prod", HealthState.Offline, since);
            await evaluator.EvaluateAsync(rule, Ct);
            await using (var db = database.Context())
            {
                Assert.True((await db.Alerts.SingleAsync(Ct)).NoData);   // held while the state exists
                await db.Services.Where(s => s.Name == "lone").ExecuteUpdateAsync(s => s.SetProperty(x => x.RetiredAt, clock.Now), Ct);
                await db.HealthSnapshots.ExecuteDeleteAsync(Ct);
            }
            await evaluator.EvaluateAsync(rule, Ct);
            clock.Now += TimeSpan.FromMinutes(2);
            await evaluator.EvaluateAsync(rule, Ct);
            await using var after = database.Context();
            Assert.Equal(AlertState.Resolved, (await after.Alerts.SingleAsync(Ct)).State);
        }

        [Fact]
        public async Task Upgrade_with_long_dead_services_is_quiet_and_a_retired_service_closes_its_alert_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var clock = new FixedClock(DateTimeOffset.UtcNow);
            var rule = await AddRuleAsync(database, Down());
            var evaluator = PlatformServices.Evaluator(database, clock);
            var web = clock.Now - TimeSpan.FromMinutes(6);

            async Task SeedAsync()
            {
                await SetAsync(database, clock.Now, "ok", "prod", HealthState.Healthy, clock.Now);
                await SetAsync(database, clock.Now, "dead3", "prod", HealthState.Offline, clock.Now - TimeSpan.FromDays(3));
                await SetAsync(database, clock.Now, "dead13", "prod", HealthState.Offline, clock.Now - TimeSpan.FromDays(13));
                await SetAsync(database, clock.Now, "web", "prod", HealthState.Offline, web);
            }

            await SeedAsync();
            Assert.Equal(1, (await evaluator.EvaluateAsync(rule, Ct)).Opened);   // web only
            clock.Now += TimeSpan.FromMinutes(5);
            await SeedAsync();
            await evaluator.EvaluateAsync(rule, Ct);

            // The service passes a day Offline: the alert holds.
            clock.Now += TimeSpan.FromDays(1);
            await SeedAsync();
            await evaluator.EvaluateAsync(rule, Ct);
            await using (var db = database.Context())
            {
                var held = await db.Alerts.SingleAsync(Ct);
                Assert.Equal((AlertState.Firing, true, "offline_over_1d"), (held.State, held.NoData, held.Evidence["held"]));
            }

            // Retired: its states are deleted, the alert reads 0 and closes after RecoveryDuration.
            await using (var db = database.Context())
            {
                await db.Services.Where(s => s.Name == "web").ExecuteUpdateAsync(s => s.SetProperty(x => x.RetiredAt, clock.Now), Ct);
                await db.HealthSnapshots.Where(h => db.Services.Any(s => s.Id == h.SubjectId && s.Name == "web")).ExecuteDeleteAsync(Ct);
            }
            await SetAsync(database, clock.Now, "ok", "prod", HealthState.Healthy, clock.Now);
            await evaluator.EvaluateAsync(rule, Ct);
            clock.Now += TimeSpan.FromMinutes(2);
            await SetAsync(database, clock.Now, "ok", "prod", HealthState.Healthy, clock.Now);
            await evaluator.EvaluateAsync(rule, Ct);
            await using var after = database.Context();
            Assert.Equal(AlertState.Resolved, (await after.Alerts.SingleAsync(Ct)).State);
        }

        [Fact]
        public async Task Stale_health_holds_an_open_alert_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var clock = new FixedClock(DateTimeOffset.UtcNow);
            var rule = await AddRuleAsync(database, Down());
            var evaluator = PlatformServices.Evaluator(database, clock);
            var seededAt = clock.Now;
            await SetAsync(database, seededAt, "web", "prod", HealthState.Offline, seededAt - TimeSpan.FromMinutes(6));
            await SetAsync(database, seededAt, "ok", "prod", HealthState.Healthy, seededAt);
            await evaluator.EvaluateAsync(rule, Ct);
            clock.Now += TimeSpan.FromMinutes(5);
            await SetAsync(database, clock.Now, "web", "prod", HealthState.Offline, seededAt - TimeSpan.FromMinutes(6));
            await SetAsync(database, clock.Now, "ok", "prod", HealthState.Healthy, clock.Now);
            await evaluator.EvaluateAsync(rule, Ct);

            clock.Now += TimeSpan.FromMinutes(30);   // the health pass has not run since: nothing fires or resolves
            await evaluator.EvaluateAsync(rule, Ct);

            await using var db = database.Context();
            var alert = await db.Alerts.SingleAsync(Ct);
            Assert.Equal((AlertState.Firing, true, "health_stale"), (alert.State, alert.NoData, alert.Evidence["held"]));
        }

        [Fact]
        public async Task A_cut_environment_is_left_out_whole_and_a_preview_reads_nothing_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var now = DateTimeOffset.UtcNow;
            await SetAsync(database, now, "a1", "a", HealthState.Healthy, now);
            await SetAsync(database, now, "b1", "b", HealthState.Offline, now - TimeSpan.FromMinutes(6));
            await SetAsync(database, now, "b2", "b", HealthState.Offline, now - TimeSpan.FromMinutes(6));
            var templates = Templates(database);
            var scope = RuleTemplates.Scope(Down());

            // Limit 2: three rows read, b is cut midway (b1 alone would look silent), so b isn't observed at all.
            var cut = (await templates.ObserveServiceDownAsync(new TelemetryWindow(LocalStack.TenantKey, now - Window, now, 2), scope, Ct)).Select(o => o.SubjectKey).Order();
            Assert.Equal(new[] { "environment:a", "service:a1@a" }, cut);

            var preview = new List<RuleObservation>();
            await RuleTemplates.AsPreviewAsync(async () => preview.AddRange(await templates.ObserveServiceDownAsync(new TelemetryWindow(LocalStack.TenantKey, now - Window, now, 1000), scope, Ct)));
            Assert.Empty(preview);
        }

        [Fact]
        public void A_service_named_star_does_not_hide_its_silent_environment()
        {
            var observations = Observe(Service("*", "prod", HealthState.Offline));

            Assert.Equal(1, Of(observations, "environment:prod").Value);   // the environment's key is its own: the service's observation can't shadow it
            Assert.Null(Of(observations, "service:*@prod").Value);   // the service itself is held by the silent environment
        }

        [Fact]
        public void An_alert_open_under_the_previous_environment_key_closes_and_a_held_one_stays_held()
        {
            var states = new[] { Service("web", "prod", HealthState.Offline) };

            var closed = RuleTemplates.ServiceDown(At, Window, Grace, states, [], legacyEnvironments: ["prod"]);
            Assert.Equal(0, Of(closed, "service:*@prod").Value);
            Assert.Equal(1, Of(closed, "environment:prod").Value);   // the environment's alert opens under the new key

            var held = RuleTemplates.ServiceDown(At, Window, Grace, [Service("web", "prod", HealthState.Offline, evaluatedAt: At - Window - TimeSpan.FromSeconds(1))], [], legacyEnvironments: ["prod"]);
            Assert.Null(Of(held, "service:*@prod").Value);
        }

        [Fact]
        public async Task Other_tenant_invisible_and_an_unknown_tenant_fails_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var now = DateTimeOffset.UtcNow;
            await using (var db = database.Context())
            {
                db.Tenants.Add(new PlatformTenant { Key = "other", DisplayName = "other" });
                await db.SaveChangesAsync(Ct);
            }
            await SetAsync(database, now, "web", "prod", HealthState.Offline, now - TimeSpan.FromMinutes(6), tenant: "other");
            await SetAsync(database, now, "mine", "prod", HealthState.Healthy, now);
            var templates = Templates(database);
            var window = new TelemetryWindow(LocalStack.TenantKey, now - Window, now, 1000);
            var scope = RuleTemplates.Scope(Down());

            Assert.Equal(new[] { "environment:prod", "service:mine@prod" }, (await templates.ObserveServiceDownAsync(window, scope, Ct)).Select(o => o.SubjectKey).Order());
            await Assert.ThrowsAsync<InvalidOperationException>(() => templates.ObserveServiceDownAsync(window with { TenantKey = "missing" }, scope, Ct));
        }

        [Fact]
        public async Task A_health_pass_committing_during_reads_is_seen_whole_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 10; i++) await SetAsync(database, now, $"svc{i}", "prod", HealthState.Healthy, now);
            var templates = Templates(database);
            var scope = RuleTemplates.Scope(Down());
            using var stop = new CancellationTokenSource();
            var writer = Task.Run(async () =>
            {
                for (var state = HealthState.Offline; !stop.IsCancellationRequested; state = state == HealthState.Offline ? HealthState.Healthy : HealthState.Offline)
                {
                    await using var db = database.Context();
                    await db.HealthSnapshots.ExecuteUpdateAsync(s => s.SetProperty(x => x.State, state).SetProperty(x => x.Since, now - TimeSpan.FromMinutes(6)), Ct);
                }
            }, Ct);

            for (var i = 0; i < 40; i++)
            {
                var read = (await templates.ObserveServiceDownAsync(new TelemetryWindow(LocalStack.TenantKey, now - Window, now, 1000), scope, Ct))
                    .Where(o => o.SubjectKey.StartsWith("service:svc", StringComparison.Ordinal)).Select(o => o.Detail!.TryGetValue("held", out var held) ? held : $"{o.Value}").Distinct().ToList();
                Assert.True(read.Count == 1, $"a mix of states in one environment: {string.Join(",", read)}");   // never half of a pass
            }
            await stop.CancelAsync();
            await writer;
        }

        [Fact]
        public async Task Seeding_creates_the_rule_once_and_leaves_an_edited_or_disabled_one_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var definitions = ShippedRules();
            await using var services = PlatformServices.Build(database);

            async Task<int> ProvisionAsync(IReadOnlyList<RuleDefinition> rules)
            {
                using var context = PlatformMessageContext.Begin("rules");
                await using var scope = services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new ProvisionRules(rules), Ct);
            }

            Assert.Equal(definitions.Count, await ProvisionAsync(definitions));
            await using (var db = database.Context())
            {
                var rule = await db.Rules.SingleAsync(r => r.Key == "service-down", Ct);
                Assert.Equal((RuleTemplate.ServiceDown, AlertSeverity.Critical, true, ManagedBy.Configuration), (rule.Template, rule.Severity, rule.Enabled, rule.ManagedBy));
                rule.Enabled = false;   // an operator's disable, kept: the file's hash has not changed
                await db.SaveChangesAsync(Ct);
            }

            Assert.Equal(0, await ProvisionAsync(definitions));   // a rerun is a no-op
            await using var after = database.Context();
            Assert.False((await after.Rules.SingleAsync(r => r.Key == "service-down", Ct)).Enabled);
        }

        // ─── helpers ───

        private static RuleTemplates Templates(ScratchDatabase database)
            => new(new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile })),
                scopes: new ServiceCollection().AddDbContext<PlatformDbContext>(o => PlatformDbContext.Configure(o, database.ConnectionString)).BuildServiceProvider()
                    .GetRequiredService<IServiceScopeFactory>());

        /// <summary>The shipped rule's definition, with the file's own key.</summary>
        private static RuleDefinition Down(Action<RuleDefinition>? configure = null)
        {
            var rule = new RuleDefinition { Key = "service-down", Name = "Service down", Template = RuleTemplate.ServiceDown, Severity = AlertSeverity.Critical, ForDuration = TimeSpan.FromMinutes(5) };
            configure?.Invoke(rule);
            Assert.Empty(rule.Validate());
            return rule;
        }

        private static async Task<Rule> AddRuleAsync(ScratchDatabase database, RuleDefinition definition)
        {
            await using var db = database.Context();
            var rule = new Rule
            {
                TenantId = (await db.Tenants.SingleAsync(Ct)).Id, Key = definition.Key, Name = definition.Name, Template = definition.Template,
                Severity = definition.Severity, Definition = definition.ToJson(), DefinitionHash = definition.Hash(), LoadedAt = DateTimeOffset.UtcNow,
            };
            db.Rules.Add(rule);
            await db.SaveChangesAsync(Ct);
            return rule;
        }

        /// <summary>What a health pass leaves for one service in one environment: evaluated at <paramref name="evaluatedAt"/>, in <paramref name="state"/> since <paramref name="since"/>.</summary>
        private static async Task SetAsync(ScratchDatabase database, DateTimeOffset evaluatedAt, string name, string environment, HealthState state, DateTimeOffset since,
            string tenant = LocalStack.TenantKey)
        {
            await using var db = database.Context();
            var tenantId = (await db.Tenants.SingleAsync(t => t.Key == tenant, Ct)).Id;
            var service = await db.Services.SingleOrDefaultAsync(s => s.TenantId == tenantId && s.Name == name && s.Namespace == "", Ct)
                ?? db.Services.Add(new Service { TenantId = tenantId, Namespace = "", Name = name, FirstSeen = evaluatedAt, LastSeen = evaluatedAt }).Entity;
            var env = await db.Environments.SingleOrDefaultAsync(e => e.TenantId == tenantId && e.Key == environment, Ct)
                ?? db.Environments.Add(new DeploymentEnvironment { TenantId = tenantId, Key = environment, Type = EnvironmentType.Other, FirstSeen = evaluatedAt, LastSeen = evaluatedAt }).Entity;
            var snapshot = await db.HealthSnapshots.SingleOrDefaultAsync(h => h.SubjectId == service.Id && h.EnvironmentId == env.Id, Ct)
                ?? db.HealthSnapshots.Add(new HealthSnapshot { TenantId = tenantId, SubjectType = HealthSubject.Service, SubjectId = service.Id, EnvironmentId = env.Id, PolicyVersion = "test" }).Entity;
            (snapshot.State, snapshot.Since, snapshot.EvaluatedAt, snapshot.LastEvidenceAt) = (state, since, evaluatedAt, state == HealthState.Offline ? since : evaluatedAt);
            (snapshot.EvidenceFrom, snapshot.EvidenceTo, snapshot.ReasonCodes) = (evaluatedAt - Window, evaluatedAt, state == HealthState.Offline ? ["no_telemetry"] : []);
            await db.SaveChangesAsync(Ct);
        }

        private sealed class FixedClock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}
