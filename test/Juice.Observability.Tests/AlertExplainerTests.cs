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
            foreach (var (rule, name) in Templates.Where(t => t is not RuleTemplate.IntegrationHealth).Select(t => (RuleOf(t), t.ToString()))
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

        [Fact]
        public void A_one_day_window_reads_as_a_day()
        {
            var rule = RuleOf(RuleTemplate.ErrorRate);
            rule.Window = TimeSpan.FromDays(1);

            Assert.Contains("in the last 1 d,", Explain(rule, EvidenceOf(rule)).Why);
        }
    }
}
