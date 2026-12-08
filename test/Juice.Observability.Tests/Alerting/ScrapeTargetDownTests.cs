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
    /// ScrapeTargetDown reads the Prometheus receiver's <c>up</c> gauge: one subject per target, the highest <c>up</c> in the window (0 only when every scrape
    /// of the window failed). The tests write <c>up</c> through the test Collector under the receiver's scope and read it back through the template; the
    /// lifecycle runs through <c>EvaluateRuleHandler</c> as of chosen times.
    /// </summary>
    public class ScrapeTargetDownTests
    {
        private const string ReceiverScope = "github.com/open-telemetry/opentelemetry-collector-contrib/receiver/prometheusreceiver";
        private readonly string _job = $"scrape-{Guid.NewGuid():N}"[..14];

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        // Minute-aligned and in the past, so evaluations "as of" a later minute read points that are already stored.
        private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
        private static readonly DateTimeOffset Start = new DateTimeOffset(Now.Year, Now.Month, Now.Day, Now.Hour, Now.Minute, 0, TimeSpan.Zero).AddMinutes(-30);

        private static readonly RuleTemplates Templates = new(new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile })));

        // Scoped to this test's own job, so other `up` data in the tenant and window (a stack's demo target, other tests) never reaches it.
        private RuleDefinition Definition() => new()
        {
            Key = "scrape-target-down", Name = "Scrape target down", Template = RuleTemplate.ScrapeTargetDown, Severity = AlertSeverity.Warning, Service = _job,
            Window = TimeSpan.FromMinutes(1), ForDuration = TimeSpan.FromMinutes(3), RecoveryDuration = TimeSpan.FromMinutes(1),
        };

        private string Key(string instance) => $"service:{_job}@unspecified#{instance}";

        // up samples of one target every 15 s from minute `from` (inclusive) to `to` (exclusive).
        private static IEnumerable<(DateTimeOffset, double)> Scrapes(double up, double from, double to)
            => Enumerable.Range(0, (int)((to - from) * 4)).Select(i => (Start.AddMinutes(from).AddSeconds(15 * i), up));

        private async Task SendAsync(string instance, IEnumerable<(DateTimeOffset At, double Value)> points, string scope = ReceiverScope, string? job = null)
        {
            job ??= _job;
            await LocalStack.SendAsync("metrics", OtlpMetrics.Gauge([("service.name", job), ("service.instance.id", instance)], "up", [], scope, [.. points]));
        }

        private async Task WaitAsync(int rows, string? job = null)
        {
            for (var i = 0; i < 100; i++)
            {
                if (int.Parse(await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_metrics_gauge WHERE ServiceName = '{job ?? _job}' AND MetricName = 'up'")) >= rows) return;
                await Task.Delay(200, Ct);
            }
            Assert.Fail($"{rows} points of {job ?? _job} did not reach otel_metrics_gauge");
        }

        private Task<IReadOnlyList<RuleObservation>> ObserveAsync(double fromMinute = 0, string tenant = LocalStack.TenantKey, int limit = 100)
            => Templates.ObserveAsync(Definition(), new TelemetryWindow(tenant, Start.AddMinutes(fromMinute), Start.AddMinutes(fromMinute + 1), limit), Ct);

        // ─── the rule, without the stack ───

        [Fact]
        public void Validation_refuses_thresholds_and_a_host()
        {
            string Errors(Action<RuleDefinition> configure)
            {
                var rule = new RuleDefinition { Key = "scrape-down", Name = "n", Template = RuleTemplate.ScrapeTargetDown };
                configure(rule);
                return string.Join("\n", rule.Validate());
            }

            Assert.Equal("", Errors(_ => { }));
            Assert.Contains("scrape target down thresholds are 0; set ForDuration", Errors(r => r.Threshold = 1));
            Assert.Contains("scrape target down thresholds are 0; set ForDuration", Errors(r => r.RecoveryThreshold = 0.5));
            Assert.Contains("only host rules take Host", Errors(r => r.Host = "h"));
            Assert.False(Definition().FiresAbove);
        }

        [Fact]
        public void The_shipped_rules_json_has_scrape_target_down_enabled_and_Warning()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) dir = dir.Parent!;
            var rule = Assert.Single(new ConfigurationBuilder().AddJsonFile(Path.Combine(dir.FullName, "deploy", "local", "rules.json")).Build()
                .GetSection("Rules").Get<RulesOptions>()!.Definitions, r => r.Key == "scrape-target-down");

            Assert.Empty(rule.Validate());
            Assert.Equal((RuleTemplate.ScrapeTargetDown, AlertSeverity.Warning, true, 0d, 0d), (rule.Template, rule.Severity, rule.Enabled, rule.Threshold, rule.Recovery));
            Assert.Equal((TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1)), (rule.Window, rule.ForDuration, rule.RecoveryDuration));
        }

        [Fact]
        public void The_query_is_tenant_scoped_receiver_only_and_ignores_staleness_markers()
        {
            Assert.Contains("JuiceTenant = {tenant:String}", RuleTemplates.ScrapeTargetUp);
            Assert.Contains("endsWith(ScopeName, 'prometheusreceiver')", RuleTemplates.ScrapeTargetUp);
            Assert.Contains("bitAnd(Flags, 1) = 0", RuleTemplates.ScrapeTargetUp);   // a NoRecordedValue point has value 0 but is not a failed scrape
        }

        [Fact]
        public void The_subject_key_is_cut_as_a_whole_and_names_the_job_and_instance()
        {
            var cut = RuleTemplates.ScrapeTarget(new string('n', 200), new string('s', 200), "prod", new string('i', 256), 0, 4);
            var plain = RuleTemplates.ScrapeTarget("team", "api", "prod", "host:9100", 1, 4);

            Assert.Equal(512, cut.SubjectKey.Length);
            Assert.Equal(("service:team/api@prod#host:9100", "team/api", "host:9100"), (plain.SubjectKey, plain.Detail!["job"], plain.Detail["instance"]));
        }

        // ─── what a target reads ───

        [Fact]
        public void A_working_scrape_is_a_recovery_and_a_failed_one_a_breach_with_the_shipped_thresholds()
        {
            var rule = Definition();   // Threshold 0, Recovery 0, as shipped

            Assert.Equal(Condition.Breach, AlertLifecycle.Classify(rule, 0, 4));
            Assert.Equal(Condition.Recovered, AlertLifecycle.Classify(rule, 1, 4));
            var retired = RuleTemplates.Retired("service:gone@prod#h:1", "", "gone", "prod");   // what a retired job's open alert reads
            Assert.Equal((Condition.Recovered, "retired"), (AlertLifecycle.Classify(rule, retired.Value, retired.Samples), retired.Detail!["state"]));
        }

        [Fact]
        public async Task An_open_alert_of_a_retired_job_resolves_after_RecoveryDuration_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var now = DateTimeOffset.UtcNow;
            var definition = Definition();
            Rule rule;
            await using (var db = database.Context())
            {
                var tenant = await db.Tenants.SingleAsync(Ct);
                var gone = db.Services.Add(new Service { TenantId = tenant.Id, Namespace = "", Name = "gone", FirstSeen = now, LastSeen = now, RetiredAt = now }).Entity;
                var live = db.Services.Add(new Service { TenantId = tenant.Id, Namespace = "", Name = "live", FirstSeen = now, LastSeen = now }).Entity;
                var env = db.Environments.Add(new DeploymentEnvironment { TenantId = tenant.Id, Key = "unspecified", Type = EnvironmentType.Other, FirstSeen = now, LastSeen = now }).Entity;
                rule = db.Rules.Add(new Rule { TenantId = tenant.Id, Key = definition.Key, Name = definition.Name, Template = definition.Template, Severity = definition.Severity,
                    Definition = definition.ToJson(), DefinitionHash = definition.Hash(), LoadedAt = now }).Entity;
                foreach (var s in new[] { gone, live })
                {
                    db.Alerts.Add(new Alert { TenantId = tenant.Id, RuleId = rule.Id, DedupKey = $"{definition.Key}|service:{s.Name}@unspecified#h:1", SubjectKey = $"service:{s.Name}@unspecified#h:1",
                        SubjectType = HealthSubject.Service, SubjectId = s.Id, EnvironmentId = env.Id, Severity = AlertSeverity.Warning, State = AlertState.Firing, BreachStartedAt = now - TimeSpan.FromHours(1), FiredAt = now - TimeSpan.FromHours(1) });
                }
                await db.SaveChangesAsync(Ct);
            }
            var evaluator = PlatformServices.Evaluator(database, rules: new RulesOptions { Lag = TimeSpan.Zero });
            var at = now - TimeSpan.FromMinutes(10);

            async Task<Dictionary<string, AlertState>> StepAsync(int minute)
            {
                await evaluator.EvaluateAsync(rule, at.AddMinutes(minute), Ct);
                await using var db = database.Context();
                return await db.Alerts.ToDictionaryAsync(a => a.SubjectKey, a => a.State, Ct);
            }

            Assert.Equal(AlertState.Firing, (await StepAsync(0))["service:gone@unspecified#h:1"]);   // recovery starts
            var states = await StepAsync(1);                                                       // RecoveryDuration 1 min
            Assert.Equal((AlertState.Resolved, AlertState.Firing), (states["service:gone@unspecified#h:1"], states["service:live@unspecified#h:1"]));   // the live job's target has no points: held
        }

        [Fact]
        public async Task A_flagged_staleness_marker_is_not_a_failed_scrape_Async()
        {
            LocalStack.RequireAvailable();
            var marker = OtlpMetrics.Gauge([("service.name", _job), ("service.instance.id", "host-a:9100")], "up", [], ReceiverScope, (Start.AddSeconds(50), 0));
            marker["resourceMetrics"]![0]!["scopeMetrics"]![0]!["metrics"]![0]!["gauge"]!["dataPoints"]![0]!["flags"] = 1;   // NoRecordedValue: a removed healthy target
            await LocalStack.SendAsync("metrics", marker);
            await WaitAsync(1);

            Assert.Empty(await ObserveAsync());
        }

        // ─── what a target reads (cont.) ───

        [Fact]
        public async Task A_down_target_reads_0_beside_its_working_siblings_Async()
        {
            LocalStack.RequireAvailable();
            await SendAsync("host-a:9100", Scrapes(1, 0, 1));
            await SendAsync("host-b:9100", Scrapes(0, 0, 1));
            await SendAsync("host-c:9100", [(Start.AddSeconds(5), 0), (Start.AddSeconds(20), 1)]);   // one failed scrape among good ones
            await WaitAsync(10);

            var observed = (await ObserveAsync()).ToDictionary(o => o.SubjectKey);

            Assert.Equal(new[] { Key("host-a:9100"), Key("host-b:9100"), Key("host-c:9100") }, observed.Keys.Order());
            Assert.Equal((1d, 0d, 1d), (observed[Key("host-a:9100")].Value, observed[Key("host-b:9100")].Value, observed[Key("host-c:9100")].Value));
            var down = observed[Key("host-b:9100")];
            Assert.Equal((4L, _job, "host-b:9100", _job), (down.Samples, down.ServiceName, down.Detail!["instance"], down.Detail["job"]));
        }

        [Fact]
        public async Task A_target_that_is_no_longer_scraped_has_no_observation_Async()
        {
            LocalStack.RequireAvailable();
            await SendAsync("host-b:9100", Scrapes(0, 0, 1));
            await WaitAsync(4);

            Assert.Single(await ObserveAsync());
            Assert.Empty(await ObserveAsync(fromMinute: 1));   // no points in the window: no data, which holds an open alert
        }

        [Fact]
        public async Task Only_the_receivers_up_in_this_tenant_counts_Async()
        {
            LocalStack.RequireAvailable();
            await SendAsync("app-1", Scrapes(0, 0, 1), scope: "Juice.Observability.Tests");   // an application's own gauge named up
            await SendAsync("host-a:9100", Scrapes(1, 0, 1));
            await WaitAsync(8);

            Assert.Equal([Key("host-a:9100")], (await ObserveAsync()).Select(o => o.SubjectKey));
            Assert.Empty(await ObserveAsync(tenant: "another-tenant"));
        }

        [Fact]
        public async Task Instances_are_kept_verbatim_and_cut_at_256_Async()
        {
            LocalStack.RequireAvailable();
            var long300 = new string('x', 300);
            foreach (var instance in new[] { "Shop-Exporter:9100", "shop-exporter:9100", "a<b>\u0007:1", long300 }) await SendAsync(instance, Scrapes(1, 0, 1));
            await WaitAsync(16);

            var keys = (await ObserveAsync()).Select(o => o.SubjectKey).ToList();

            Assert.Equal(4, keys.Count);
            Assert.Contains(Key("Shop-Exporter:9100"), keys);
            Assert.Contains(Key("shop-exporter:9100"), keys);
            Assert.Contains(Key(new string('x', 256)), keys);
        }

        [Fact]
        public async Task More_targets_than_the_limit_are_cut_and_counted_Async()
        {
            LocalStack.RequireAvailable();
            foreach (var instance in new[] { "a:1", "b:1", "c:1" }) await SendAsync(instance, Scrapes(1, 0, 1));
            await WaitAsync(12);
            using var probe = new TruncationProbe();

            var observed = await ObserveAsync(limit: 2);

            Assert.Equal([Key("a:1"), Key("b:1")], observed.Select(o => o.SubjectKey));
            Assert.True(probe.Count("ScrapeTargetDown") >= 1);
        }

        // ─── the alert's life ───

        // Scrapes every 15 s. A: works to minute 3, fails from 3 to 8, works again. B: one failed scrape alone in the window of minute 4. C: always works.
        [Fact]
        public async Task A_target_fires_after_ForDuration_resolves_on_good_scrapes_and_a_single_failure_never_fires_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SendAsync("a:9100", [.. Scrapes(1, 0, 3), .. Scrapes(0, 3, 8), .. Scrapes(1, 8, 12)]);
            await SendAsync("b:9100", [.. Scrapes(1, 0, 4), (Start.AddMinutes(4), 0), .. Scrapes(1, 5, 12)]);
            await SendAsync("c:9100", Scrapes(1, 0, 12));
            await SendAsync("d:9100", Scrapes(0, 4, 12));   // a new series that is down from its first scrape: it needs ForDuration too
            await WaitAsync(48 + 45 + 48 + 32);
            var definition = Definition();
            Rule rule;
            await using (var db = database.Context())
            {
                rule = new Rule
                {
                    TenantId = (await db.Tenants.SingleAsync(Ct)).Id, Key = definition.Key, Name = definition.Name, Template = definition.Template, Severity = definition.Severity,
                    Definition = definition.ToJson(), DefinitionHash = definition.Hash(), LoadedAt = DateTimeOffset.UtcNow,
                };
                db.Rules.Add(rule);
                await db.SaveChangesAsync(Ct);
            }
            var evaluator = PlatformServices.Evaluator(database, rules: new RulesOptions { Lag = TimeSpan.Zero });

            async Task<Dictionary<string, AlertState>> StepAsync(int minute)
            {
                await evaluator.EvaluateAsync(rule, Start.AddMinutes(minute), Ct);
                await using var db = database.Context();
                return await db.Alerts.ToDictionaryAsync(a => a.SubjectKey, a => a.State, Ct);
            }

            Assert.Empty(await StepAsync(3));
            Assert.Equal(AlertState.Pending, (await StepAsync(4))[Key("a:9100")]);      // the window of minute 3 is all failures
            Assert.Equal(AlertState.Pending, (await StepAsync(5))[Key("a:9100")]);
            var pending = await StepAsync(6);
            Assert.Equal((AlertState.Pending, AlertState.Pending), (pending[Key("a:9100")], pending[Key("d:9100")]));
            var fired = await StepAsync(7);                                              // 3 min of failed windows
            Assert.Equal(AlertState.Pending, fired[Key("d:9100")]);                      // its breach began a minute later
            Assert.Equal(AlertState.Firing, fired[Key("a:9100")]);
            Assert.Equal(AlertState.Resolved, fired[Key("b:9100")]);                     // the single failed scrape cleared at the next good window
            Assert.DoesNotContain(Key("c:9100"), fired.Keys);
            var later = await StepAsync(8);
            Assert.Equal((AlertState.Firing, AlertState.Firing), (later[Key("a:9100")], later[Key("d:9100")]));
            Assert.Equal(AlertState.Firing, (await StepAsync(9))[Key("a:9100")]);       // the first good window starts the recovery
            Assert.Equal(AlertState.Resolved, (await StepAsync(10))[Key("a:9100")]);
        }
    }
}
