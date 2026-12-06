using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules;

namespace Juice.Observability.Tests.Baselines
{
    /// <summary>Phase 2a slice A, §7 acceptance without the stack: PP3 on stored samples, the time zone, non-canonical subjects and the provider's presence.</summary>
    [Trait("Milestone", "2a")]
    public sealed class BaselineAcceptanceTests
    {
        /// <summary>Monday 7 December 2026, 00:00 UTC: the end of 14 learned days.</summary>
        internal static readonly DateTimeOffset To = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);

        /// <summary>Latency around 200 ms (jitter 0 to 4 ms), three times higher on Mondays 09:00 to 11:59 UTC.</summary>
        internal static double Latency(DateTimeOffset at)
        {
            var normal = 200 + at.Minute / 5 % 5;
            return at.DayOfWeek == DayOfWeek.Monday && at.Hour is >= 9 and < 12 ? normal * 3 : normal;
        }

        /// <summary>The day rows of <paramref name="days"/> days before <see cref="To"/>.</summary>
        internal static List<(DateOnly Day, double[] Values)> Days(int days, Func<DateTimeOffset, double> value)
            => [.. Enumerable.Range(1, days).Select(d =>
            {
                var start = To.AddDays(-d);
                return (DateOnly.FromDateTime(start.UtcDateTime), Enumerable.Range(0, 288).Select(i => value(start + i * BaselineSettings.Window)).ToArray());
            })];

        internal static RuleDefinition WeeklyLatency(string key = "checkout-latency")
            => BaselineMathTests.Rule("""{"seasonality":"weekly","floor":100}""", r =>
            {
                r.Key = key;
                r.Template = RuleTemplate.LatencyP95;
                r.Threshold = 400;
                r.ForDuration = TimeSpan.FromMinutes(5);
            });

        private static List<RuleBaseline> Rows(string subject, BaselineLearned learned, DateTimeOffset computedAt)
            => [.. learned.Buckets.Select(b => new RuleBaseline
            {
                SubjectKey = subject, Bucket = b.Bucket, Centre = b.Centre, Mad = b.Mad, Count = b.Count, LearnedDays = learned.LearnedDays, ComputedAt = computedAt,
            })];

        private static RuleThreshold? At(RuleDefinition rule, List<RuleBaseline> rows, DateTimeOffset at, string subject = "s")
        {
            var bucket = BaselineMath.HourOfWeek(at, TimeZoneInfo.Utc);
            var result = BaselineThresholdProvider.Resolve(rule, BaselineSettings.Read(rule).Settings!, rows.Where(r => r.Bucket == bucket), at, TimeSpan.FromDays(30), "UTC");   // staleness is not what this checks
            return result.TryGetValue(subject, out var threshold) ? threshold : null;
        }

        [Fact]
        public void PP3_weekly_peak_is_normal_an_anomaly_fires_within_two_windows_and_a_new_subject_stays_learning()
        {
            var rule = WeeklyLatency();
            var learned = BaselineMath.Learn(Days(14, Latency), [], To.AddDays(-14), To, true, TimeZoneInfo.Utc);
            Assert.Equal(14, learned.LearnedDays);
            var rows = Rows("s", learned, To);

            // The Monday peak: normal for the weekly rule, a breach for a fixed rule at the usual level.
            var monday = To.AddHours(10);
            var peak = Latency(monday);
            Assert.NotEqual(Condition.Breach, AlertLifecycle.Classify(rule, At(rule, rows, monday)!.Value, peak, 100));
            Assert.Equal(Condition.Breach, AlertLifecycle.Classify(WeeklyLatency(), RuleThresholds.Fixed(WeeklyLatency()), peak, 100));

            // Ten times normal on Tuesday at 10:00 opens on the first window and fires on the second (ForDuration 5 min).
            var tuesday = To.AddDays(1).AddHours(10);
            var threshold = At(rule, rows, tuesday)!.Value;
            var condition = AlertLifecycle.Classify(rule, threshold, Latency(tuesday) * 10, 100);
            Assert.Equal(Condition.Breach, condition);
            Assert.Equal(AlertState.Pending, AlertLifecycle.Next(rule, null, tuesday, null, condition, tuesday, null).To);
            Assert.Equal(AlertState.Firing, AlertLifecycle.Next(rule, AlertState.Pending, tuesday, null, condition, tuesday + BaselineSettings.Window, null).To);

            // A subject first seen on day 13 has one day of history: silent (no threshold), not judged on what little it has.
            var fresh = BaselineMath.Learn(Days(1, Latency), [], To.AddDays(-14), To, true, TimeZoneInfo.Utc);
            Assert.Equal(1, fresh.LearnedDays);
            Assert.Null(At(rule, Rows("s", fresh, To), tuesday));
        }

        [Fact]
        public void Timezone_change_rebuckets_without_relearning()
        {
            var samples = Days(14, Latency);
            var utc = BaselineMath.Learn(samples, [], To.AddDays(-14), To, true, TimeZoneInfo.Utc);
            var berlin = BaselineMath.Learn(samples, [], To.AddDays(-14), To, true, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));

            // The same stored samples, the same count; Monday 09:00 UTC is 10:00 in Berlin in December.
            Assert.Equal(utc.Buckets.Sum(b => b.Count), berlin.Buckets.Sum(b => b.Count));
            Assert.Equal(utc.LearnedDays, berlin.LearnedDays);
            Assert.Equal(utc.Buckets.Single(b => b.Bucket == 9).Centre, berlin.Buckets.Single(b => b.Bucket == 10).Centre);
            Assert.NotEqual(utc.Buckets.Single(b => b.Bucket == 9).Centre, berlin.Buckets.Single(b => b.Bucket == 9).Centre);
        }

        [Fact]
        public void Non_canonical_subject_keys_resolve_exactly()
        {
            var rule = BaselineMathTests.Rule();
            string[] keys =
            [
                "service:Shop/Orders@production", "service:shop/orders@production", "service:shop/ordérs/ü-日本@production",
                "service:" + new string('x', 512 - "service:@production".Length) + "@production",
            ];
            Assert.Equal(512, keys[^1].Length);
            double[] centres = [0.01, 0.02, 0.03, 0.04];
            var rows = keys.Select((k, i) => new RuleBaseline
            {
                SubjectKey = k, Bucket = -1, Centre = centres[i], Mad = 0.001, Count = 288, LearnedDays = 14, ComputedAt = To,
            }).ToList();

            var result = BaselineThresholdProvider.Resolve(rule, BaselineSettings.Read(rule).Settings!, rows, To, TimeSpan.FromHours(3), "UTC");

            // Keys match ordinally: case is not folded, so a differently cased subject never borrows another's range.
            Assert.Equal(keys.Order(StringComparer.Ordinal), result.Keys.Order(StringComparer.Ordinal));
            Assert.NotEqual(result[keys[0]], result[keys[1]]);
            Assert.Equal("0.03", ((IThresholdDetail)result).Detail(keys[2])!["centre"]);
        }

        /// <summary>
        /// <c>Unregistered_baseline_provider_holds_rule_as_provider_missing</c>, on this binary: the core always registers <c>baseline</c>, in the runtime
        /// registry and in the one that only validates, so the scheduler never holds a baseline rule here. A 2.0 binary on a 2.x database, which lacks the
        /// provider and holds such a rule as <c>provider_missing</c> (RuleScheduler), is checked in the live run.
        /// </summary>
        [Fact]
        public void Baseline_provider_is_registered_in_every_registry()
        {
            var rule = BaselineMathTests.Rule();
            Assert.True(RuleThresholds.Default.HasProvider(rule));
            Assert.True(new RuleThresholds(new RuleTemplateRegistry(BuiltInTemplates.Create(null))).HasProvider(rule));
            Assert.True(RuleTemplateRegistry.BuiltInOnly.TryGetProvider("baseline", out _));
            // A module can't take the key: a module's provider key is '<module>.<name>'.
            Assert.NotNull(RuleTemplateKeys.Error("pro", "baseline"));
        }
    }
}
