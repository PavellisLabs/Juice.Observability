using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Rules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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

        private static readonly RuleTemplates Templates = new(new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader })));

        private static RuleDefinition Definition() => new()
        {
            Key = "scrape-target-down", Name = "Scrape target down", Template = RuleTemplate.ScrapeTargetDown, Severity = AlertSeverity.Warning,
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

        private static Task<IReadOnlyList<RuleObservation>> ObserveAsync(double fromMinute = 0, string tenant = LocalStack.TenantKey, int limit = 100)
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

        // ─── what a target reads ───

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
            await WaitAsync(48 + 45 + 48);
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
            Assert.Equal(AlertState.Pending, (await StepAsync(6))[Key("a:9100")]);
            var fired = await StepAsync(7);                                              // 3 min of failed windows
            Assert.Equal(AlertState.Firing, fired[Key("a:9100")]);
            Assert.Equal(AlertState.Resolved, fired[Key("b:9100")]);                     // the single failed scrape cleared at the next good window
            Assert.DoesNotContain(Key("c:9100"), fired.Keys);
            Assert.Equal(AlertState.Firing, (await StepAsync(8))[Key("a:9100")]);
            Assert.Equal(AlertState.Firing, (await StepAsync(9))[Key("a:9100")]);       // the first good window starts the recovery
            Assert.Equal(AlertState.Resolved, (await StepAsync(10))[Key("a:9100")]);
        }
    }
}
