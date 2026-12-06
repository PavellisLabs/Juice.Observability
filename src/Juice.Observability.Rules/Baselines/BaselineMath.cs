using Juice.Observability.Extensibility;

namespace Juice.Observability.Rules
{
    /// <summary>One bucket of a subject's normal range: the median and MAD of its learned values. Bucket -1 is every hour; 0 to 167 an hour of the week.</summary>
    internal sealed record BaselineBucket(short Bucket, double Centre, double Mad, int Count);

    internal sealed record BaselineLearned(IReadOnlyList<BaselineBucket> Buckets, int LearnedDays);

    /// <summary>The statistics of baseline rules (W-53): deterministic, from stored 5-minute values only.</summary>
    internal static class BaselineMath
    {
        /// <summary>The MAD times this estimates the standard deviation of a normal distribution.</summary>
        public const double MadScale = 1.4826;

        /// <summary>A bucket of every hour is ready at a day of samples; an hour of the week at two thirds of one week's 12.</summary>
        public static int ReadyAt(bool weekly) => weekly ? 8 : 288;

        private static readonly string[] Days = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];

        /// <summary>The median of the values that are not NaN, or NaN when none are. For an even count, the mean of the two middle values.</summary>
        public static double Median(IEnumerable<double> values)
        {
            var sorted = values.Where(v => !double.IsNaN(v)).Order().ToArray();
            if (sorted.Length == 0) return double.NaN;
            var middle = sorted.Length / 2;
            return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
        }

        /// <summary>The median absolute deviation from <paramref name="median"/>.</summary>
        public static double Mad(IEnumerable<double> values, double median) => Median(values.Select(v => Math.Abs(v - median)));

        /// <summary>The hour of the week of <paramref name="at"/> in <paramref name="zone"/>, Monday 00:00 being 0.</summary>
        public static int HourOfWeek(DateTimeOffset at, TimeZoneInfo zone)
        {
            var local = TimeZoneInfo.ConvertTime(at, zone);
            return ((int)local.DayOfWeek + 6) % 7 * 24 + local.Hour;
        }

        /// <summary>"Tue 14:00", or "all" for the bucket of every hour.</summary>
        public static string BucketLabel(int bucket) => bucket < 0 ? "all" : $"{Days[bucket / 24]} {bucket % 24:00}:00";

        /// <summary>
        /// The value a window stores: NaN when the rule would read it as no data (no value, or fewer samples than MinimumSamples), so a 1-of-1 error
        /// never enters the median.
        /// </summary>
        public static double Sample(RuleDefinition rule, double? value, long samples)
            => value is { } v && !(rule.UsesSamples && samples < rule.MinimumSamples) ? v : double.NaN;

        /// <summary>
        /// The time a fired alert keeps out of learning: from 5 minutes before its breach began to when it resolved (or now), at most 24 hours, so a
        /// lasting shift is learned.
        /// </summary>
        public static (DateTimeOffset From, DateTimeOffset To) Exclusion(DateTimeOffset breachStartedAt, DateTimeOffset? resolvedAt, DateTimeOffset now)
        {
            var from = breachStartedAt - BaselineSettings.Window;
            var to = resolvedAt ?? now;
            return (from, to - from > TimeSpan.FromHours(24) ? from + TimeSpan.FromHours(24) : to);
        }

        /// <summary>
        /// The buckets of one subject from its day rows, over the windows that start in [<paramref name="from"/>, <paramref name="to"/>), leaving out
        /// NaN and the windows that overlap an exclusion. Learned days count from the subject's first stored value (the rows reach a day past the
        /// range), at most the range's whole days, so a quiet first window doesn't keep a subject a day short.
        /// </summary>
        public static BaselineLearned Learn(IEnumerable<(DateOnly Day, double[] Values)> rows, IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> excluded,
            DateTimeOffset from, DateTimeOffset to, bool weekly, TimeZoneInfo zone)
        {
            var buckets = new Dictionary<short, List<double>>();
            DateTimeOffset? first = null;
            foreach (var (day, values) in rows)
            {
                var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                for (var slot = 0; slot < values.Length; slot++)
                {
                    var at = start + slot * BaselineSettings.Window;
                    var value = values[slot];
                    if (double.IsNaN(value) || at >= to) continue;
                    if (first is null || at < first) first = at;
                    if (at < from || excluded.Any(e => at + BaselineSettings.Window > e.From && at < e.To)) continue;
                    var bucket = (short)(weekly ? HourOfWeek(at, zone) : -1);
                    if (!buckets.TryGetValue(bucket, out var list)) buckets[bucket] = list = [];
                    list.Add(value);
                }
            }
            var learned = buckets.OrderBy(b => b.Key).Select(b =>
            {
                var centre = Median(b.Value);
                return new BaselineBucket(b.Key, centre, Mad(b.Value, centre), b.Value.Count);
            }).ToList();
            var days = first is { } f ? (to - f < to - from ? to - f : to - from) : TimeSpan.Zero;
            return new BaselineLearned(learned, (int)(days / TimeSpan.FromDays(1)));
        }

        /// <summary>The effective spread: the MAD scaled, or the template's least spread, absolute or relative to the centre, whichever is larger.</summary>
        public static double Spread(double centre, double mad, BaselineSettings.Defaults defaults)
            => Math.Max(mad * MadScale, Math.Max(defaults.MinimumSpread, defaults.RelativeSpread * Math.Abs(centre)));

        /// <summary>
        /// Above: <c>T = max(c + k·s, floor)</c>, <c>R = T − s</c>. Below: none when the centre is under the floor (too little to judge), else
        /// <c>T = max(0, c − k·s)</c>, <c>R = T + s</c>.
        /// </summary>
        public static RuleThreshold? Threshold(bool firesAbove, double centre, double spread, double deviations, double floor)
        {
            if (firesAbove)
            {
                var above = Math.Max(centre + deviations * spread, floor);
                return new RuleThreshold(above, above - spread);
            }
            if (centre < floor) return null;
            var below = Math.Max(0, centre - deviations * spread);
            return new RuleThreshold(below, below + spread);
        }
    }
}
