using System.Text.Json;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.Baselines
{
    /// <summary>Phase 2a slice A: the statistics, the thresholds and the settings of baseline rules. No database.</summary>
    [Trait("Milestone", "2a")]
    public sealed class BaselineMathTests
    {
        private static readonly DateTimeOffset At = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);   // a Monday
        private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

        internal static RuleDefinition Rule(string settings = "{}", Action<RuleDefinition>? configure = null)
        {
            var rule = new RuleDefinition
            {
                Key = "orders-baseline", Name = "Orders errors", Template = RuleTemplate.ErrorRate, Service = "shop/orders", Threshold = 0.05,
                ThresholdSource = new RuleThresholdSource { Provider = "baseline", Settings = JsonDocument.Parse(settings).RootElement.Clone() },
            };
            configure?.Invoke(rule);
            return rule;
        }

        private static BaselineSettings Settings(RuleDefinition rule) => BaselineSettings.Read(rule).Settings!;

        private static RuleBaseline Row(double centre, double mad, int count = 288, int learnedDays = 14, short bucket = -1, string subject = "s", DateTimeOffset? computedAt = null)
            => new()
            {
                RuleId = Guid.Empty, SubjectKey = subject, Bucket = bucket, Centre = centre, Mad = mad, Count = count, LearnedDays = learnedDays, ComputedAt = computedAt ?? At,
            };

        private static BaselineThresholdResult Resolve(RuleDefinition rule, params RuleBaseline[] rows)
            => BaselineThresholdProvider.Resolve(rule, Settings(rule), rows, At, TimeSpan.FromHours(3), "UTC");

        private static double[] Day(Func<int, double> value) => [.. Enumerable.Range(0, 288).Select(value)];

        // ─── statistics ───

        [Fact]
        public void Median_and_mad_are_order_independent_and_skip_nan()
        {
            double[] values = [5, 1, double.NaN, 3, 2, 4];
            double[] shuffled = [2, double.NaN, 4, 5, 1, 3];

            Assert.Equal(3, BaselineMath.Median(values));
            Assert.Equal(BaselineMath.Median(values), BaselineMath.Median(shuffled));
            Assert.Equal(1, BaselineMath.Mad(values, 3));      // |x - 3| = 2, 2, 0, 1, 1
            Assert.Equal(BaselineMath.Mad(values, 3), BaselineMath.Mad(shuffled, 3));
            Assert.True(double.IsNaN(BaselineMath.Median([double.NaN])));
        }

        [Fact]
        public void Even_count_takes_mean_of_middle()
        {
            double[] values = [10, 1, 3, 2];
            Assert.Equal(2.5, BaselineMath.Median(values));
            Assert.Equal(1, BaselineMath.Mad(values, 2.5));    // |x - 2.5| = 7.5, 1.5, 0.5, 0.5: mean of 0.5 and 1.5
        }

        // ─── thresholds ───

        [Fact]
        public void Flat_series_uses_minimum_spread_and_jitter_never_fires()
        {
            var rule = Rule();
            // A day of exactly 5 %: the MAD is 0. The minimum spread (10 % of the centre for ErrorRate) keeps the threshold above the jitter.
            var learned = BaselineMath.Learn([(DateOnly.FromDateTime(At.UtcDateTime.AddDays(-1)), Day(_ => 0.05))], [], At.AddDays(-1).Date, At, false, Utc);
            var bucket = Assert.Single(learned.Buckets);
            Assert.Equal((0.05, 0.0, 288), (bucket.Centre, bucket.Mad, bucket.Count));

            var threshold = Resolve(rule, Row(bucket.Centre, bucket.Mad))["s"];
            foreach (var jitter in new[] { 0.046, 0.05, 0.054, 0.058 })
            {
                Assert.NotEqual(Condition.Breach, AlertLifecycle.Classify(rule, threshold, jitter, 100));
            }
            Assert.Equal(Condition.Breach, AlertLifecycle.Classify(rule, threshold, 0.5, 100));
        }

        [Fact]
        public void Floor_decides_above()
        {
            var rule = Rule("""{"floor":100}""", r => { r.Template = RuleTemplate.LatencyP95; r.Threshold = 500; });
            // Centre 20 ms, MAD 1: s = max(1.48, 5 ms, 5 %) = 5, so c + 3s = 35 ms; the floor (100 ms) decides.
            var threshold = Resolve(rule, Row(20, 1))["s"];
            Assert.Equal(new RuleThreshold(100, 95), threshold);
            Assert.Equal(Condition.Recovered, AlertLifecycle.Classify(rule, threshold, 60, 100));
        }

        [Fact]
        public void Below_skips_subject_when_normal_under_floor()
        {
            var rule = Rule(configure: r => { r.Template = RuleTemplate.ThroughputAbsent; r.Threshold = 0; r.MinimumSamples = 1; });
            // The floor (50 requests per 5 minutes) is the least normal worth judging.
            Assert.Empty(Resolve(rule, Row(30, 2)));
            // Centre 1000, MAD 50: s = max(74.1, 3, 100) = 100; T = 1000 - 300, R = T + s.
            Assert.Equal(new RuleThreshold(700, 800), Resolve(rule, Row(1000, 50))["s"]);
        }

        [Fact]
        public async Task Recovery_is_on_safe_side_and_seam_accepts_pair_Async()
        {
            var above = Rule();
            var below = Rule(configure: r => { r.Template = RuleTemplate.ThroughputAbsent; r.Threshold = 0; });
            foreach (var (rule, row) in new[] { (above, Row(0.05, 0.01)), (below, Row(1000, 50)) })
            {
                var given = Resolve(rule, row);
                var t = given["s"];
                Assert.True(rule.FiresAbove ? t.Recovery < t.Threshold : t.Recovery > t.Threshold);
                // Through the seam: the pair is usable, and the detail travels with it.
                var provider = new Templates.ThresholdSeamTests.Provider(_ => given);
                var thresholds = new RuleThresholds(new RuleTemplateRegistry(BuiltInTemplates.Create(null), null, [provider],
                    [new ModuleRuleContribution("demo", typeof(Templates.ThresholdSeamTests.Provider))]));
                rule.ThresholdSource = new RuleThresholdSource { Provider = "demo.p95" };
                var resolved = await thresholds.ResolveAsync(rule, ["s"], At, TestContext.Current.CancellationToken);
                Assert.Equal(t, resolved["s"]);
                Assert.Equal(rule.FiresAbove ? "above" : "below", ((IThresholdDetail)resolved).Detail("s")!["direction"]);
            }
        }

        [Fact]
        public void MetricThreshold_below_uses_comparison()
        {
            var rule = Rule("""{"floor":0}""", r =>
            {
                r.Template = RuleTemplate.MetricThreshold;
                r.Service = "";
                r.Threshold = 1;
                r.RecoveryThreshold = 2;
                r.Metric = new MetricSpec { Name = "queue.depth", Kind = MetricKind.Gauge, Aggregation = MetricAggregation.Last, Comparison = Comparison.Below };
            });
            Assert.Empty(rule.Validate());
            Assert.False(rule.FiresAbove);
            // Centre 200, MAD 0: s = 5 % = 10; T = 200 - 30.
            Assert.Equal(new RuleThreshold(170, 180), Resolve(rule, Row(200, 0))["s"]);
        }

        // ─── time zone ───

        [Fact]
        public void Hour_of_week_in_Europe_Berlin_across_both_DST_changes()
        {
            var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
            int Hour(int month, int day, int hour, int minute = 0) => BaselineMath.HourOfWeek(new DateTimeOffset(2026, month, day, hour, minute, 0, TimeSpan.Zero), berlin);

            // Spring (Sunday 29 March, 01:00 UTC): 01:59 CET is followed by 03:00 CEST, so Sunday 02:00 has no samples that week.
            Assert.Equal(6 * 24 + 1, Hour(3, 29, 0, 59));
            Assert.Equal(6 * 24 + 3, Hour(3, 29, 1));
            // Monday 00:00 local is bucket 0.
            Assert.Equal(0, Hour(3, 29, 22));
            // Autumn (Sunday 25 October, 01:00 UTC): 02:30 happens twice, both in the same bucket.
            Assert.Equal(6 * 24 + 2, Hour(10, 25, 0, 30));
            Assert.Equal(6 * 24 + 2, Hour(10, 25, 1, 30));
            Assert.Equal("Sun 02:00", BaselineMath.BucketLabel(6 * 24 + 2));
            Assert.Equal("Tue 14:00", BaselineMath.BucketLabel(24 + 14));
            Assert.Equal("all", BaselineMath.BucketLabel(-1));
        }

        [Fact]
        public void Utc_default_and_invalid_zone_fails_start()
        {
            Assert.Equal("UTC", new PlatformOptions().TimeZone);
            ServiceProvider Services(string? zone)
            {
                var settings = new Dictionary<string, string?> { ["Rules:Enabled"] = "false" };
                if (zone is not null) settings["Platform:TimeZone"] = zone;
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
                var services = new ServiceCollection();
                services.Configure<PlatformOptions>(configuration.GetSection(PlatformOptions.Section));
                services.AddPlatformRules(configuration);
                return services.BuildServiceProvider();
            }

            using (var ok = Services(null)) Assert.Equal("UTC", ok.GetRequiredService<IOptions<PlatformOptions>>().Value.TimeZone);
            using (var berlin = Services("Europe/Berlin")) Assert.Equal("Europe/Berlin", berlin.GetRequiredService<IOptions<PlatformOptions>>().Value.TimeZone);
            using var bad = Services("Mars/Olympus_Mons");
            var e = Assert.Throws<OptionsValidationException>(() => bad.GetRequiredService<Microsoft.Extensions.Options.IStartupValidator>().Validate());
            Assert.Contains("Platform:TimeZone", e.Message);
        }

        // ─── settings ───

        [Fact]
        public void A_baseline_rule_needs_no_threshold_but_a_fixed_one_still_does()
        {
            var p95 = Rule(configure: r => (r.Template, r.Threshold) = (RuleTemplate.LatencyP95, 0));
            Assert.Empty(p95.Validate());
            Assert.Contains(Rule(configure: r => (r.Template, r.Threshold, r.ThresholdSource!.Provider) = (RuleTemplate.LatencyP95, 0, "fixed")).Validate(),
                e => e.Contains("latency thresholds are positive", StringComparison.Ordinal));
            // A template's other checks still run.
            Assert.Contains(Rule(configure: r => (r.Template, r.Service) = (RuleTemplate.HealthStalled, "shop/orders")).Validate(),
                e => e.Contains("health stalled is per deployment", StringComparison.Ordinal));

            // The provisioner's path: a rule from configuration, with no Threshold at all.
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Rules:Definitions:0:Key"] = "orders-p95", ["Rules:Definitions:0:Name"] = "Orders p95", ["Rules:Definitions:0:Template"] = "LatencyP95",
                ["Rules:Definitions:0:Service"] = "shop/orders", ["Rules:Definitions:0:ThresholdSource:Provider"] = "baseline",
            }).Build();
            var bound = configuration.GetSection(RulesOptions.Section).Get<RulesOptions>()!.Definitions.Single();
            Assert.Equal((0, "baseline"), (bound.Threshold, bound.ThresholdSource!.Provider));
            Assert.Empty(bound.Validate());
        }

        [Fact]
        public void Valid_baseline_rule_has_no_errors()
        {
            Assert.Empty(Rule().Validate());
            Assert.Empty(Rule("""{"deviations":3,"seasonality":"weekly","floor":0.01,"history":14,"minimumHistory":7}""").Validate());
            Assert.Equal(new BaselineSettings(3, false, 0.01, 14, 7), Settings(Rule()));
        }

        public static TheoryData<string, string, string> Refused => new()
        {
            { """{"deviations":0.5}""", "", "deviations" },
            { """{"deviations":10.5}""", "", "deviations" },
            { """{"history":6}""", "", "history" },
            { """{"history":29}""", "", "history" },
            { """{"seasonality":"weekly","history":13}""", "", "weekly" },
            { """{"seasonality":"daily"}""", "", "seasonality" },
            { """{"minimumHistory":15,"history":14}""", "", "minimumHistory" },
            { """{"minimumHistory":0}""", "", "minimumHistory" },
            { """{"floor":"NaN"}""", "", "floor" },
            { """{"floor":1e400}""", "", "floor" },
            { """{"floor":-1}""", "", "floor" },
            { """{"colour":"red"}""", "", "colour" },
            { "[]", "", "object" },
            { "{}", "HostMemory", "template" },
            { "{}", "window", "00:05:00" },
            { "{}", "metric", "floor" },
            { "{}", "big", "4096 bytes" },
        };

        [Theory]
        [MemberData(nameof(Refused))]
        public void Settings_refused(string settings, string change, string expected)
        {
            var rule = Rule(settings, r =>
            {
                switch (change)
                {
                    case "HostMemory":
                        r.Template = RuleTemplate.HostMemory;
                        r.Service = "";
                        r.Threshold = 0.9;
                        break;
                    case "window":
                        r.Window = TimeSpan.FromMinutes(10);
                        break;
                    case "metric":
                        r.Template = RuleTemplate.MetricThreshold;
                        r.Service = "";
                        r.Metric = new MetricSpec { Name = "queue.depth", Kind = MetricKind.Gauge, Aggregation = MetricAggregation.Last };
                        break;
                    case "big":
                        r.ThresholdSource!.Settings = JsonDocument.Parse($$"""{"x":"{{new string('a', 5000)}}"}""").RootElement.Clone();
                        break;
                }
            });
            var errors = rule.Validate().ToList();
            Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
        }

        [Fact]
        public void SloBurn_is_never_a_baseline_rule()
            => Assert.Contains(Rule(configure: r => r.Template = RuleTemplate.SloBurn).Validate(), e => e.Contains("template", StringComparison.Ordinal));

        // ─── readiness, learning ───

        [Fact]
        public void Weekly_bucket_ready_at_8_of_12_and_silent_at_7()
        {
            var rule = Rule("""{"seasonality":"weekly"}""");
            var bucket = (short)BaselineMath.HourOfWeek(At, Utc);
            Assert.Contains("s", Resolve(rule, Row(0.05, 0.01, count: 8, bucket: bucket)));
            Assert.Empty(Resolve(rule, Row(0.05, 0.01, count: 7, bucket: bucket)));
            // Without seasonality one bucket holds all hours: it needs a whole day.
            Assert.Empty(Resolve(Rule(), Row(0.05, 0.01, count: 287)));
            // A subject with less history than minimumHistory is silent.
            Assert.Empty(Resolve(Rule(), Row(0.05, 0.01, learnedDays: 6)));
        }

        [Fact]
        public void No_data_windows_never_learned()
        {
            var rule = Rule();   // MinimumSamples 10
            Assert.True(double.IsNaN(BaselineMath.Sample(rule, 1.0, 1)));          // 1 of 1 request failed: no data
            Assert.True(double.IsNaN(BaselineMath.Sample(rule, null, 50)));
            Assert.Equal(0.02, BaselineMath.Sample(rule, 0.02, 50));
            // A host template has no sample count: its value is learned as it is.
            Assert.Equal(0.7, BaselineMath.Sample(Rule(configure: r => r.Template = RuleTemplate.HostCpu), 0.7, 1));

            var day = Day(i => BaselineMath.Sample(rule, i % 10 == 0 ? 1.0 : 0.02, i % 10 == 0 ? 1 : 50));
            var learned = BaselineMath.Learn([(DateOnly.FromDateTime(At.UtcDateTime.AddDays(-1)), day)], [], At.AddDays(-1).Date, At, false, Utc);
            var bucket = Assert.Single(learned.Buckets);
            Assert.Equal((0.02, 0.0), (bucket.Centre, bucket.Mad));
            Assert.Equal(288 - 29, bucket.Count);
        }

        [Fact]
        public void Firing_windows_left_out()
        {
            var from = new DateTimeOffset(At.UtcDateTime.Date.AddDays(-1), TimeSpan.Zero);
            // A day at 2 %, with an outage at 90 % from 10:00 to 16:00 that a firing alert covers (breach from 10:05: the exclusion starts 5 min before).
            var day = Day(i => i is >= 120 and < 192 ? 0.9 : 0.02);
            var exclusion = BaselineMath.Exclusion(from.AddHours(10).AddMinutes(5), from.AddHours(16), At);
            var learned = BaselineMath.Learn([(DateOnly.FromDateTime(from.UtcDateTime), day)], [exclusion], from, from.AddDays(1), false, Utc);
            Assert.Equal((0.02, 288 - 72), (learned.Buckets[0].Centre, learned.Buckets[0].Count));
        }

        [Fact]
        public void Shift_longer_than_24h_is_learned()
        {
            var breach = At.AddDays(-3);
            var exclusion = BaselineMath.Exclusion(breach, null, At);   // still firing after 3 days
            Assert.Equal((breach.AddMinutes(-5), breach.AddMinutes(-5).AddHours(24)), exclusion);
            var resolved = BaselineMath.Exclusion(breach, breach.AddHours(2), At);
            Assert.Equal(breach.AddHours(2), resolved.To);
        }

        [Fact]
        public void Exclusion_covers_the_slot_holding_the_breach_start()
        {
            var from = new DateTimeOffset(At.UtcDateTime.Date.AddDays(-1), TimeSpan.Zero);
            // 10:00, 10:05 and 10:10 are the outage; the breach began at 10:07, so the exclusion is 10:02 to 10:13 and overlaps all three.
            var day = Day(i => i is >= 120 and < 123 ? 0.9 : 0.02);
            var exclusion = BaselineMath.Exclusion(from.AddHours(10).AddMinutes(7), from.AddHours(10).AddMinutes(13), At);
            var learned = BaselineMath.Learn([(DateOnly.FromDateTime(from.UtcDateTime), day)], [exclusion], from, from.AddDays(1), false, Utc);
            Assert.Equal(288 - 3, learned.Buckets[0].Count);
        }

        [Fact]
        public void Learned_days_reach_history_when_the_edge_slot_is_nan()
        {
            // 15 stored days (samples are kept history + 1 day); the first slot of the learning range has no data.
            var to = new DateTimeOffset(At.UtcDateTime.Date, TimeSpan.Zero);
            var rows = Enumerable.Range(1, 15).Select(d => (DateOnly.FromDateTime(to.UtcDateTime.AddDays(-d)), Day(i => d == 14 && i == 0 ? double.NaN : 0.02))).ToList();
            var learned = BaselineMath.Learn(rows, [], to.AddDays(-14), to, false, Utc);
            Assert.Equal(14, learned.LearnedDays);
            // So a rule whose minimumHistory is its history stays ready.
            var rule = Rule("""{"history":14,"minimumHistory":14}""");
            Assert.Contains("s", Resolve(rule, Row(0.02, 0, learnedDays: learned.LearnedDays)));
        }

        [Fact]
        public void Learned_days_count_from_the_first_learned_sample()
        {
            var to = new DateTimeOffset(At.UtcDateTime.Date, TimeSpan.Zero);
            var rows = Enumerable.Range(1, 3).Select(d => (DateOnly.FromDateTime(to.UtcDateTime.AddDays(-d)), Day(_ => 0.02))).ToList();
            Assert.Equal(3, BaselineMath.Learn(rows, [], to.AddDays(-14), to, false, Utc).LearnedDays);
            Assert.Equal(0, BaselineMath.Learn([], [], to.AddDays(-14), to, false, Utc).LearnedDays);
        }

        // ─── rule JSON, hash, evidence ───

        [Fact]
        public void Fixed_rules_keep_json_and_hash()
        {
            var plain = Templates.ThresholdSeamTests.Rule();
            Assert.DoesNotContain("ThresholdSource", plain.ToJson(), StringComparison.Ordinal);
            var evidence = EvaluateRuleHandler.Evidence(plain, At.AddMinutes(-5), At, null, Condition.NoData, RuleThresholds.Fixed(plain), null);
            Assert.DoesNotContain("thresholdSource", evidence.Keys);
            Assert.DoesNotContain("centre", evidence.Keys);
            // Naming fixed explicitly watches the same thing as naming nothing.
            var named = Templates.ThresholdSeamTests.Rule(r => r.ThresholdSource = new RuleThresholdSource { Provider = "fixed" });
            Assert.False(RuleProvisioner.ChangesWhatItWatches(plain, named));
        }

        [Fact]
        public void Detail_cannot_override_core_keys()
        {
            var rule = Rule();
            var detail = new Dictionary<string, string> { ["threshold"] = "999", ["value"] = "999", ["centre"] = "0.05" };
            var observation = new RuleObservation("s", HealthSubject.Service, "shop", "orders", "production", "", 0.3, 100) { Detail = new Dictionary<string, string> { ["centre"] = "template" } };
            var evidence = EvaluateRuleHandler.Evidence(rule, At.AddMinutes(-5), At, observation, Condition.Breach, new RuleThreshold(0.1, 0.08), detail);
            Assert.Equal(("0.1", "0.3", "0.05", "baseline"), (evidence["threshold"], evidence["value"], evidence["centre"], evidence["thresholdSource"]));
        }

        [Fact]
        public void Evidence_carries_every_baseline_key()
        {
            var rule = Rule("""{"seasonality":"weekly","deviations":2.5}""");
            var bucket = (short)BaselineMath.HourOfWeek(At, Utc);
            var result = Resolve(rule, Row(0.05, 0.01, count: 24, bucket: bucket));
            var detail = ((IThresholdDetail)result).Detail("s")!;
            string[] keys = ["centre", "spread", "k", "floor", "direction", "seasonality", "bucket", "timeZone", "history", "baselineSamples", "baselineComputedAt"];
            Assert.Equal(keys.Order(), detail.Keys.Order());
            Assert.Equal(("0.05", "2.5", "above", "weekly", "Mon 12:00", "UTC", "14", "24"),
                (detail["centre"], detail["k"], detail["direction"], detail["seasonality"], detail["bucket"], detail["timeZone"], detail["history"], detail["baselineSamples"]));
            Assert.Equal(0.01 * BaselineMath.MadScale, double.Parse(detail["spread"], System.Globalization.CultureInfo.InvariantCulture));
            Assert.Null(((IThresholdDetail)result).Detail("other"));
        }

        [Fact]
        public void Source_hash_ignores_k_floor_seasonality_history()
        {
            var hash = BaselineSettings.SourceHash(Rule());
            Assert.Equal(64, hash.Length);
            Assert.Equal(hash, BaselineSettings.SourceHash(Rule("""{"deviations":5,"floor":0.2,"seasonality":"weekly","history":28,"minimumHistory":3}""",
                r => { r.Name = "Renamed"; r.Severity = AlertSeverity.Critical; r.ForDuration = TimeSpan.Zero; r.Threshold = 0.5; })));
            Assert.NotEqual(hash, BaselineSettings.SourceHash(Rule(configure: r => r.MinimumSamples = 20)));
            Assert.NotEqual(hash, BaselineSettings.SourceHash(Rule(configure: r => r.Window = TimeSpan.FromMinutes(10))));
            Assert.NotEqual(hash, BaselineSettings.SourceHash(Rule(configure: r => r.Service = "shop/billing")));
            Assert.NotEqual(hash, BaselineSettings.SourceHash(Rule(configure: r => r.Environment = "staging")));
        }

        [Fact]
        public void Stale_baseline_reads_as_no_data()
        {
            Assert.Contains("s", Resolve(Rule(), Row(0.05, 0.01, computedAt: At.AddHours(-3))));
            Assert.Empty(Resolve(Rule(), Row(0.05, 0.01, computedAt: At.AddHours(-3).AddSeconds(-1))));
        }

        // ─── edits that close open alerts ───

        [Fact]
        public void Switch_fixed_to_baseline_closes_open_alerts()
            => Assert.True(RuleProvisioner.ChangesWhatItWatches(Rule(configure: r => r.ThresholdSource = null), Rule()));

        [Fact]
        public void Switch_baseline_to_fixed_closes_open_alerts()
        {
            Assert.True(RuleProvisioner.ChangesWhatItWatches(Rule(), Rule(configure: r => r.ThresholdSource = null)));
            Assert.True(RuleProvisioner.ChangesWhatItWatches(Rule(), Rule(configure: r => r.ThresholdSource = new RuleThresholdSource { Provider = "pro.percentile" })));
        }

        [Fact]
        public void MinimumSamples_edit_on_baseline_rule_closes_open_alerts()
        {
            Assert.True(RuleProvisioner.ChangesWhatItWatches(Rule(), Rule(configure: r => r.MinimumSamples = 20)));
            // k, floor, seasonality and history don't change what it watches; nor does MinimumSamples on a fixed rule.
            Assert.False(RuleProvisioner.ChangesWhatItWatches(Rule(), Rule("""{"deviations":5,"floor":0.2}""")));
            Assert.False(RuleProvisioner.ChangesWhatItWatches(Templates.ThresholdSeamTests.Rule(), Templates.ThresholdSeamTests.Rule(r => r.MinimumSamples = 20)));
        }

        // ─── the pass budget ───

        [Fact]
        public void Backfill_shares_budget_and_never_falls_behind()
        {
            // 50 new rules (4,032 windows each behind) beside 50 steady ones (12 each): the steady keep up, the new share the rest.
            var pending = Enumerable.Repeat(4032, 50).Concat(Enumerable.Repeat(12, 50)).ToList();
            var takes = BaselineWorker.Budget(pending, accrued: 12, windowsPerPass: 2000);
            Assert.All(takes.Skip(50), t => Assert.Equal(12, t));
            Assert.All(takes.Take(50), t => Assert.True(t >= 12));
            Assert.True(takes.Sum() <= Math.Max(2000, 100 * 12));
        }

        [Fact]
        public void Pass_total_never_exceeds_cap()
        {
            var pending = Enumerable.Repeat(4032, 100).ToList();
            var takes = BaselineWorker.Budget(pending, accrued: 12, windowsPerPass: 2000);
            Assert.Equal(2000, takes.Sum());
            Assert.All(takes, t => Assert.Equal(20, t));
            Assert.Equal([3, 0, 12], BaselineWorker.Budget([3, 0, 12], 12, 2000));
        }

        [Fact]
        public void Backfill_catches_up_when_accrued_windows_take_the_whole_budget()
        {
            // 180 rules (more than 166, so 180 × 12 > 2,000): a rule that is behind still gains on its cursor every pass.
            var pending = Enumerable.Repeat(4032, 90).Concat(Enumerable.Repeat(12, 90)).ToList();
            var takes = BaselineWorker.Budget(pending, accrued: 12, windowsPerPass: 2000);
            Assert.All(takes.Take(90), t => Assert.True(t > 12, $"{t}"));
            Assert.All(takes.Skip(90), t => Assert.Equal(12, t));
            Assert.All(BaselineWorker.Budget(Enumerable.Repeat(4032, 200).ToList(), 12, 2000), t => Assert.True(t > 12, $"{t}"));
        }
    }
}
