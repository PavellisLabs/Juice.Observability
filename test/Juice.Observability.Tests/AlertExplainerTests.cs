using Juice.Observability.Data;
using Juice.Observability.Rules;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// The sentence an alert shows says what the evaluator did. Table-driven over <see cref="RuleTemplate"/> with evidence from the evaluator's own
    /// <c>Evidence</c>, so a change to a template, to <c>AlertLifecycle.Classify</c> or to the evidence keys fails here.
    /// </summary>
    public class AlertExplainerTests
    {
        private static readonly DateTimeOffset To = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        private const string Subject = "hd-contents-demo";

        private static RuleDefinition RuleOf(RuleTemplate template, bool below = false)
        {
            var rule = new RuleDefinition
            {
                Key = "r", Name = "Sentinel rule", Template = template, Window = TimeSpan.FromMinutes(10), ForDuration = TimeSpan.FromMinutes(5),
                RecoveryDuration = TimeSpan.FromMinutes(2), Cooldown = TimeSpan.Zero, MinimumSamples = 10, Threshold = 0.1, RecoveryThreshold = 0.05,
            };
            if (template == RuleTemplate.ThroughputAbsent) (rule.Threshold, rule.RecoveryThreshold) = (2, 5);
            if (template == RuleTemplate.MetricThreshold)
            {
                rule.Metric = new MetricSpec { Name = "queue.depth", Kind = MetricKind.Gauge, Aggregation = MetricAggregation.Last, Comparison = below ? Comparison.Below : Comparison.Above };
                if (below) (rule.Threshold, rule.RecoveryThreshold) = (2, 5);
            }
            return rule;
        }

        private static Dictionary<string, string> EvidenceOf(RuleDefinition rule, double? value = 0.2, long samples = 412, Condition condition = Condition.Breach,
            Dictionary<string, string>? detail = null)
            => EvaluateRuleHandler.Evidence(rule, To - rule.Window, To, new RuleObservation("s", HealthSubject.Service, "", Subject, "", "", value, samples) { Detail = detail },
                condition, RuleThresholds.Fixed(rule));

        private static AlertExplanation Explain(RuleDefinition rule, Dictionary<string, string>? evidence = null, AlertState? state = AlertState.Firing)
            => AlertExplainer.Explain(rule, evidence ?? EvidenceOf(rule), state, Subject);

        private static IEnumerable<RuleTemplate> Templates => Enum.GetValues<RuleTemplate>().Where(t => !CoreMovedTemplates.All.Contains(t.ToString()));

        [Fact]
        public void Every_template_has_its_own_sentence()
        {
            foreach (var template in Templates)
            {
                var rule = RuleOf(template);
                foreach (var condition in new[] { Condition.Breach, Condition.Band, Condition.Recovered, Condition.NoData })
                {
                    var evidence = template == RuleTemplate.IntegrationHealth
                        ? new Dictionary<string, string> { ["plugin"] = "grafana", ["instance"] = "main", ["failure"] = "refused", ["consecutiveFailures"] = "3" }
                        : EvidenceOf(rule, condition: condition);
                    var explanation = Explain(rule, evidence);

                    // The generic sentence names the rule; a template's own does not.
                    Assert.DoesNotContain("Sentinel", explanation.Why);
                    Assert.NotEqual("It resolves when its source reports recovery.", explanation.Resolves);
                }
                // The rule page's condition (no evidence) has one too.
                Assert.DoesNotContain("Sentinel", AlertExplainer.Explain(rule, null, null, "a service").Why);
            }
        }

        [Fact]
        public void Sentence_side_matches_Classify()
        {
            // IntegrationHealth has no threshold, and ServiceDown's and ScrapeTargetDown's are 0 and 0 (a value of 1 or 0): none says "above" or "at or below".
            foreach (var (rule, name) in Templates.Where(t => t is not (RuleTemplate.IntegrationHealth or RuleTemplate.ServiceDown or RuleTemplate.ScrapeTargetDown)).Select(t => (RuleOf(t), t.ToString()))
                .Append((RuleOf(RuleTemplate.MetricThreshold, below: true), "MetricThreshold below")))
            {
                var fixedThreshold = RuleThresholds.Fixed(rule);
                var (breach, recovered) = rule.FiresAbove ? (rule.Threshold + 1, rule.Recovery) : (rule.Threshold, rule.Recovery + 1);
                Assert.True(Condition.Breach == AlertLifecycle.Classify(rule, fixedThreshold, breach, 1000), name);
                Assert.True(Condition.Recovered == AlertLifecycle.Classify(rule, fixedThreshold, recovered, 1000), name);

                var explanation = Explain(rule);
                var (breachWord, recoveryWord) = rule.FiresAbove ? ("above", "at or below") : ("at most", "more than");
                Assert.True(explanation.Why.Contains(breachWord) && explanation.Resolves.Contains(recoveryWord), $"{name}: {explanation}");
            }
        }

        [Fact]
        public void ThroughputAbsent_owner_example()
        {
            var rule = RuleOf(RuleTemplate.ThroughputAbsent);
            (rule.Threshold, rule.RecoveryThreshold, rule.RecoveryDuration) = (0, 0, TimeSpan.Zero);

            var zero = Explain(rule, EvidenceOf(rule, 0, 412));

            Assert.Equal("hd-contents-demo received 0 requests in the last 10 min (at most 0) after 412 in the hour before, for 5 min.", zero.Why);
            Assert.Equal("It resolves when a request arrives. Services with no traffic in the hour before aren't checked; past that, it is no data and the alert stays as it is.", zero.Resolves);

            (rule.Threshold, rule.RecoveryThreshold, rule.RecoveryDuration) = (0, 5, TimeSpan.FromMinutes(2));
            Assert.StartsWith("It resolves when more than 5 arrive in a window and it stays so for 2 min.", Explain(rule, EvidenceOf(rule, 0, 412)).Resolves);
        }

        // The evaluation found a breach, the hysteresis band or a recovery: only a breach is "above" the threshold, and only a breach lasts "for" a duration.
        [Theory]
        [InlineData(RuleTemplate.ErrorRate, false, 0.07, Condition.Band, "failed 7 % of 412 requests in the last 10 min, not above 10 %, but not yet at or below 5 %.")]
        [InlineData(RuleTemplate.ErrorRate, false, 0.01, Condition.Recovered, "failed 1 % of 412 requests in the last 10 min, back to at or below 5 %.")]
        [InlineData(RuleTemplate.ThroughputAbsent, false, 4, Condition.Band, "received 4 requests in the last 10 min (not at most 2, but not yet more than 5) after 412 in the hour before.")]
        [InlineData(RuleTemplate.ThroughputAbsent, false, 8, Condition.Recovered, "received 8 requests in the last 10 min (back to more than 5) after 412 in the hour before.")]
        [InlineData(RuleTemplate.MetricThreshold, true, 3, Condition.Band, "was 3 in the last 10 min, not at most 2, but not yet more than 5.")]
        [InlineData(RuleTemplate.MetricThreshold, true, 9, Condition.Recovered, "was 9 in the last 10 min, back to more than 5.")]
        public void A_non_breach_evaluation_is_not_described_as_a_breach(RuleTemplate template, bool below, double value, Condition condition, string expected)
        {
            var rule = RuleOf(template, below);

            var why = Explain(rule, EvidenceOf(rule, value, condition: condition)).Why;

            Assert.EndsWith(expected, why);
            Assert.DoesNotContain(" for 5 min", why);
        }

        [Fact]
        public void Numbers_come_from_the_evidence_not_the_rule_now()
        {
            var rule = RuleOf(RuleTemplate.ErrorRate);
            var evidence = EvidenceOf(rule);
            rule.Threshold = 0.5;

            Assert.Contains("above 10 %", Explain(rule, evidence).Why);

            rule.ThresholdSource = new RuleThresholdSource { Provider = "baselines.weekly" };
            Assert.Contains("(threshold from baselines.weekly)", Explain(rule, EvidenceOf(rule)).Why);
        }

        [Fact]
        public void Pending_resolved_cooldown_and_NoData_wording()
        {
            var rule = RuleOf(RuleTemplate.ErrorRate);
            rule.Cooldown = TimeSpan.FromMinutes(10);

            Assert.EndsWith("It fires if this lasts 5 min.", Explain(rule, state: AlertState.Pending).Why);
            Assert.Equal("A new alert can't fire until 10 min after it resolved.", Explain(rule, state: AlertState.Resolved).Resolves);

            var noData = Explain(rule, EvidenceOf(rule, value: null, samples: 3, Condition.NoData));
            Assert.Equal("The last evaluation had no usable data (no value or threshold, or fewer than 10 samples): the alert keeps its state. No data is never read as zero.", noData.Why);

            // An alert that cleared while pending never fired: no cooldown follows it.
            Assert.Equal("It has resolved.", AlertExplainer.Explain(rule, EvidenceOf(rule), AlertState.Resolved, Subject, fired: false).Resolves);
            var host = RuleOf(RuleTemplate.HostCpu);
            Assert.DoesNotContain("samples", Explain(host, EvidenceOf(host, null, 0, Condition.NoData)).Why);
        }

        // What ServiceDown can produce: a breach (Offline, or the environment's), a recovery (any other state, retired), no data when health is held. Never the band.
        private static readonly DateTimeOffset DownAt = new(2026, 12, 4, 10, 20, 0, TimeSpan.Zero);

        private static (RuleDefinition Rule, Dictionary<string, string> Detail) Down(string subject, string env, HealthState state, params HealthState[] others)
        {
            var rule = RuleOf(RuleTemplate.ServiceDown);
            (rule.Threshold, rule.RecoveryThreshold) = (0, 0);
            var last = new DateTimeOffset(2026, 12, 4, 10, 10, 0, TimeSpan.Zero);
            var states = new[] { new RuleTemplates.ServiceHealth("", subject, env, state, last + TimeSpan.FromMinutes(5), state == HealthState.Offline ? last : DownAt, DownAt, []) }
                .Concat(others.Select((o, i) => new RuleTemplates.ServiceHealth("", $"other{i}", env, o, DownAt, DownAt, DownAt, []))).ToArray();
            var observed = RuleTemplates.ServiceDown(DownAt, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), states, []);
            return (rule, observed.Single(o => o.ServiceName == subject).Detail!.ToDictionary(d => d.Key, d => d.Value));
        }

        [Fact]
        public void ServiceDown_owner_example_and_its_environment_variant()
        {
            var (rule, detail) = Down(Subject, "prod", HealthState.Offline, HealthState.Healthy);

            var offline = AlertExplainer.Explain(rule, EvidenceOf(rule, 1, 1, detail: detail), AlertState.Firing, Subject);

            Assert.Equal("hd-contents-demo is Offline: no telemetry since 2026-12-04 10:10 UTC (grace 5 min), for 5 min.", offline.Why);
            Assert.Equal("It resolves when telemetry returns and stays for 2 min.", offline.Resolves);
            Assert.EndsWith("It fires if this lasts 5 min.", AlertExplainer.Explain(rule, EvidenceOf(rule, 1, 1, detail: detail), AlertState.Pending, Subject).Why);

            var environment = RuleTemplates.ServiceDown(DownAt, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5),
                [new("", Subject, "prod", HealthState.Offline, DownAt, DownAt - TimeSpan.FromMinutes(10), DownAt, [])], []).Single(o => o.ServiceName == "*").Detail!;
            var explained = AlertExplainer.Explain(rule, EvidenceOf(rule, 1, 1, detail: environment.ToDictionary(d => d.Key, d => d.Value)), AlertState.Firing, "service:*@prod");
            Assert.Equal("No service in prod has sent telemetry since 2026-12-04 10:10 UTC (1 Offline), for 5 min.", explained.Why);
            Assert.Equal("It resolves when telemetry returns and stays for 2 min. The services or the telemetry pipeline (Collector, ClickHouse) are down, "
                + "and alerts for single services there are held while it is open.", explained.Resolves);
        }

        [Fact]
        public void ServiceDown_recovery_and_held_variants_say_what_happened()
        {
            var (rule, healthy) = Down(Subject, "prod", HealthState.Healthy);
            Assert.Equal("hd-contents-demo is Healthy.", AlertExplainer.Explain(rule, EvidenceOf(rule, 0, 1, Condition.Recovered, healthy), AlertState.Firing, Subject).Why);

            string Held(string reason) => AlertExplainer.Explain(rule, EvidenceOf(rule, null, 1, Condition.NoData, new() { ["held"] = reason, ["environment"] = "prod" }), AlertState.Firing, Subject).Why;
            Assert.Equal("Health was not evaluated in the last 10 min: the alert keeps its state.", Held("health_stale"));
            Assert.Equal("Every service in prod is silent: see the environment alert.", Held("environment_silent"));
            Assert.Equal("hd-contents-demo has been Offline for more than 1 d: no new alert opens for it, and an open one keeps its state.", Held("offline_over_1d"));
            Assert.Equal("No service in prod has sent telemetry, and the Offline ones have been Offline for more than 1 d: no new environment alert opens, and an open one keeps its state.",
                AlertExplainer.Explain(rule, EvidenceOf(rule, null, 1, Condition.NoData, new() { ["held"] = "offline_over_1d", ["environment"] = "prod", ["scope"] = "environment" }), AlertState.Firing, "service:*@prod").Why);
            Assert.Equal("No health state was found for hd-contents-demo: the alert keeps its state.", Explain(rule, EvidenceOf(rule, null, 1, Condition.NoData)).Why);
        }

        [Fact]
        public void ServiceDown_names_are_one_line_text()
        {
            var (rule, detail) = Down(Subject, "prod", HealthState.Offline, HealthState.Healthy);

            var why = AlertExplainer.Explain(rule, EvidenceOf(rule, 1, 1, detail: detail), AlertState.Firing, "a<b>\u0007\r\nx").Why;

            Assert.StartsWith("a<b>   x is Offline: no telemetry since", why);
            Assert.DoesNotContain(why, char.IsControl);
        }

        // What ScrapeTargetDown can produce: a breach (every scrape of the window failed), a recovery, no data (the target has no points). Never the band.
        private static (RuleDefinition Rule, Dictionary<string, string> Evidence) Scrape(double? value, Condition condition, string instance = "prom-demo:9100")
        {
            var rule = RuleOf(RuleTemplate.ScrapeTargetDown);
            (rule.Threshold, rule.RecoveryThreshold, rule.Window, rule.ForDuration, rule.RecoveryDuration) = (0, 0, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1));
            return (rule, EvidenceOf(rule, value, 4, condition, new() { ["job"] = "shop", ["instance"] = instance }));
        }

        [Fact]
        public void ScrapeTargetDown_names_the_job_and_target_and_says_when_it_resolves()
        {
            var (rule, down) = Scrape(0, Condition.Breach);

            var firing = AlertExplainer.Explain(rule, down, AlertState.Firing, "service:shop@unspecified#prom-demo:9100");

            Assert.Equal("prom-demo:9100 (job shop) could not be scraped (up = 0) in the last 1 min, for 3 min.", firing.Why);
            Assert.Equal("It resolves when a scrape succeeds and keeps succeeding for 1 min.", firing.Resolves);
            Assert.EndsWith("It fires if this lasts 3 min.", AlertExplainer.Explain(rule, down, AlertState.Pending, Subject).Why);

            var (_, up) = Scrape(1, Condition.Recovered);
            Assert.Equal("prom-demo:9100 (job shop) was scraped successfully in the last 1 min.", AlertExplainer.Explain(rule, up, AlertState.Firing, Subject).Why);
        }

        [Fact]
        public void ScrapeTargetDown_no_data_says_the_target_is_not_scraped_and_names_are_one_line_text()
        {
            var (rule, none) = Scrape(null, Condition.NoData);
            Assert.Equal("hd-contents-demo had no scrape result in the last 1 min: it is no longer scraped, or the Collector is down. The alert keeps its state.",
                AlertExplainer.Explain(rule, none, AlertState.Firing, Subject).Why);

            var retired = EvidenceOf(rule, 0, 1, Condition.Recovered, new() { ["state"] = "retired" });
            Assert.Equal("hd-contents-demo is retired: its job has sent nothing for long enough that discovery retired it.", AlertExplainer.Explain(rule, retired, AlertState.Firing, Subject).Why);

            var (_, odd) = Scrape(0, Condition.Breach, "a<b>\u0007\r\nx:1");
            var why = AlertExplainer.Explain(rule, odd, AlertState.Firing, Subject).Why;
            Assert.StartsWith("a<b>   x:1 (job shop) could not be scraped", why);
            Assert.DoesNotContain(why, char.IsControl);
        }

        [Fact]
        public void Integration_failure_text_is_cleaned_and_cut()
        {
            var rule = RuleOf(RuleTemplate.IntegrationHealth);
            var evidence = new Dictionary<string, string>
            {
                ["plugin"] = "grafana", ["instance"] = "main\u0007\r\nx", ["failure"] = "boom\u0000\n" + new string('y', 400), ["consecutiveFailures"] = "3",
            };

            var why = Explain(rule, evidence).Why;

            Assert.StartsWith("main   x (grafana) failed 3 checks in a row: boom  ", why);
            Assert.DoesNotContain(why, char.IsControl);
            Assert.True(why.Length < 260, why);
        }

        [Fact]
        public void Other_sources_get_the_generic_sentence()
        {
            foreach (var template in new[] { RuleTemplate.SloBurn, (RuleTemplate)99 })
            {
                var rule = RuleOf(template);
                var explanation = Explain(rule, new Dictionary<string, string> { ["value"] = "14.4", ["threshold"] = "14" });

                Assert.Equal("Sentinel rule fired for hd-contents-demo at 14.4, threshold 14.", explanation.Why);
                Assert.Equal("It resolves when its source reports recovery.", explanation.Resolves);
            }
        }

        [Theory]
        [InlineData(RuleTemplate.ErrorRate, 0.05, "failed 5 % of 412 requests")]
        [InlineData(RuleTemplate.LatencyP95, 1234.5, "p95 latency was 1.23 s over 412")]
        [InlineData(RuleTemplate.MediatorErrors, 1234, "1,234 of 412 mediator requests failed")]
        public void Values_are_written_by_unit(RuleTemplate template, double value, string expected)
            => Assert.Contains(expected, Explain(RuleOf(template), EvidenceOf(RuleOf(template), value)).Why);

        [Theory]
        [InlineData("By", "was 1,230 bytes")]
        [InlineData("{request}", "was 1,230 request")]
        public void Metric_units_read_as_text(string unit, string expected)
        {
            var rule = RuleOf(RuleTemplate.MetricThreshold);

            Assert.Contains(expected, Explain(rule, EvidenceOf(rule, 1234, detail: new() { ["unit"] = unit })).Why);
        }

        // What HealthStalled can produce: the age is a breach, the band or a recovery; no data when there is no state (or the worker is off).
        private static (RuleDefinition Rule, Dictionary<string, string> Evidence) Stalled(double? value, Condition condition, Dictionary<string, string>? detail = null)
        {
            var rule = RuleOf(RuleTemplate.HealthStalled);
            (rule.Threshold, rule.RecoveryThreshold, rule.ForDuration) = (5, 1, TimeSpan.Zero);
            return (rule, EvidenceOf(rule, value, 1, condition, detail ?? new() { ["lastSuccess"] = new DateTimeOffset(2026, 12, 4, 10, 10, 0, TimeSpan.Zero).ToString("O") }));
        }

        [Fact]
        public void HealthStalled_says_when_health_last_completed_and_what_is_held()
        {
            var (rule, stalled) = Stalled(6, Condition.Breach);

            var firing = AlertExplainer.Explain(rule, stalled, AlertState.Firing, "platform:health");

            Assert.Equal("Health has not completed an evaluation since 2026-12-04 10:10 UTC (last successful evaluation 6 min ago, above 5 min): ClickHouse is unreadable "
                + "or the health worker is stopped. Service down alerts are held until it completes.", firing.Why);
            Assert.Equal("It resolves when the age of the last evaluation stays at or below 1 min for 2 min.", firing.Resolves);
            Assert.Equal("Health completed an evaluation 0.5 min ago (back to at or below 1 min).", AlertExplainer.Explain(rule, Stalled(0.5, Condition.Recovered).Evidence, AlertState.Firing, "platform:health").Why);
            Assert.Equal("No health state yet: nothing to judge.", AlertExplainer.Explain(rule, Stalled(null, Condition.NoData, new() { ["held"] = "no_health_state" }).Evidence, AlertState.Firing, "platform:health").Why);
            Assert.Contains("Health:Enabled", AlertExplainer.Explain(rule, Stalled(null, Condition.NoData, new() { ["held"] = "health_disabled" }).Evidence, AlertState.Firing, "platform:health").Why);
        }

        [Fact]
        public void A_one_day_window_reads_as_a_day()
        {
            var rule = RuleOf(RuleTemplate.ErrorRate);
            rule.Window = TimeSpan.FromDays(1);

            Assert.Contains("in the last 1 d,", Explain(rule, EvidenceOf(rule)).Why);
        }
    }
}
