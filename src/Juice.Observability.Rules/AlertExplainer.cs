using System.Globalization;
using Juice.Observability.Data;

namespace Juice.Observability.Rules
{
    /// <summary>Why an alert fired and what ends it, in a sentence a person can read; <paramref name="Resolves"/> says when it resolves.</summary>
    public sealed record AlertExplanation(string Why, string Resolves);

    /// <summary>
    /// Says in English what <see cref="AlertLifecycle"/> and the template's query decided. Numbers come from the alert's evidence (what the evaluator used),
    /// durations and <see cref="RuleDefinition.MinimumSamples"/> from the rule. One row per template in <see cref="Rows"/>: a template without one gets the
    /// generic sentence, and the guard test fails.
    /// </summary>
    public static class AlertExplainer
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        private sealed class Facts(RuleDefinition rule, IReadOnlyDictionary<string, string>? evidence, string subject)
        {
            public RuleDefinition Rule { get; } = rule;
            // Evidence null: the rule's own condition, with N and M standing for what an evaluation would find.
            public bool Preview { get; } = evidence is null;
            public Func<double, string> Format { get; set; } = Count;
            public string Subject { get; } = Clean(subject);

            public string Detail(string key, string placeholder = "")
                => evidence is not null && evidence.TryGetValue(key, out var v) ? Clean(v) : placeholder;

            public double? Num(string key) => evidence is not null && evidence.TryGetValue(key, out var v) && double.TryParse(v, Invariant, out var n) ? n : null;

            public double T => Num("threshold") ?? Rule.Threshold;
            public double R => Num("recoveryThreshold") ?? Rule.Recovery;
            public string Value => Num("value") is { } v ? Show(v) : Preview ? "N" : "no value";
            public string Samples => Preview ? "M" : Detail("samples", "?");

            /// <summary>What the evaluation found: the evidence's <c>condition</c>, a breach when it has none (the rule page, a module's alert).</summary>
            public Condition Phase => Enum.TryParse<Condition>(Detail("condition"), out var phase) ? phase : Condition.Breach;

            public string Window => Span(DateTimeOffset.TryParse(Detail("from"), Invariant, DateTimeStyles.None, out var from)
                && DateTimeOffset.TryParse(Detail("to"), Invariant, DateTimeStyles.None, out var to) ? to - from : Rule.Window);

            // A metric's unit is its own, from the evidence; every other template's is its row's.
            public string Show(double v) => Rule.Template == RuleTemplate.MetricThreshold ? Unit(v, Detail("unit")) : Format(v);

            private string Beyond => $"{(Rule.FiresAbove ? "above" : "at most")} {Show(T)}";
            private string Safe => $"{(Rule.FiresAbove ? "at or below" : "more than")} {Show(R)}";

            /// <summary>Where the value was, said as the evaluation found it: only a breach is "above" the threshold.</summary>
            public string Side => Phase switch
            {
                Condition.Band => $"not {Beyond}, but not yet {Safe}",
                Condition.Recovered => $"back to {Safe}",
                _ => Beyond,
            };
        }

        private sealed record Row(Func<double, string> Format, string Noun, Func<Facts, string> Clause, Func<Facts, string>? Resolves = null, Func<Facts, string>? Held = null);

        // One row per template. The clause says what the evaluator measured and ends with f.Side; Noun is what recovery waits on.
        private static readonly Dictionary<RuleTemplate, Row> Rows = new()
        {
            [RuleTemplate.ErrorRate] = new(Ratio, "rate", f => $"{f.Subject} failed {f.Value} of {f.Samples} requests in the last {f.Window}, {f.Side}"),
            [RuleTemplate.DeliveryFailureRate] = new(Ratio, "rate", f => $"{f.Subject} failed {f.Value} of {f.Samples} deliveries in the last {f.Window}, {f.Side}"),
            [RuleTemplate.LatencyP95] = new(Millis, "latency", f => $"{f.Subject}'s p95 latency was {f.Value} over {f.Samples} requests in the last {f.Window}, {f.Side}"),
            [RuleTemplate.MediatorErrors] = new(Count, "count", f => $"{f.Value} of {f.Samples} mediator requests failed in the last {f.Window}, {f.Side}"),
            [RuleTemplate.ConsumerFailures] = new(Count, "count", f => $"{f.Value} of {f.Samples} consumed messages failed in the last {f.Window}, {f.Side}"),
            [RuleTemplate.HostMemory] = new(Ratio, "usage", f => $"{f.Subject} used {f.Value} of its memory, {f.Side}"),
            [RuleTemplate.HostCpu] = new(Ratio, "usage", f => $"{f.Subject} used {f.Value} of its CPU, {f.Side}"),
            [RuleTemplate.HostDisk] = new(Ratio, "usage", f => $"{f.Subject} used {f.Value} of its disk{(f.Detail("mount") is { Length: > 0 } mount ? " " + mount : "")}, {f.Side}"),
            [RuleTemplate.MetricThreshold] = new(Count, "value", MetricClause),
            [RuleTemplate.ThroughputAbsent] = new(Count, "count",
                f => $"{f.Subject} received {f.Value} requests in the last {f.Window} ({f.Side}) after {f.Samples} in the hour before",
                f => (f.R == 0 ? "It resolves when a request arrives" : $"It resolves when more than {f.Show(f.R)} arrive in a window")
                    + (f.Rule.RecoveryDuration > TimeSpan.Zero ? $" and it stays so for {Span(f.Rule.RecoveryDuration)}" : "")
                    + ". Services with no traffic in the hour before aren't checked; past that, it is no data and the alert stays as it is"),
            // The value is 1 (Offline) or 0, so the evaluation is a breach or a recovery, never the band; it is no data when health is held (ServiceDown in RuleTemplates).
            [RuleTemplate.ServiceDown] = new(Count, "state", ServiceDownClause,
                f => "It resolves when telemetry returns" + (f.Rule.RecoveryDuration > TimeSpan.Zero ? $" and stays for {Span(f.Rule.RecoveryDuration)}" : "")
                    + (f.Detail("scope") == "environment"
                        ? ". The services or the telemetry pipeline (Collector, ClickHouse) are down, and alerts for single services there are held while it is open" : ""),
                f => f.Detail("held") switch
                {
                    "health_stale" => $"Health was not evaluated in the last {f.Window}: the alert keeps its state.",
                    "environment_silent" => $"Every service in {f.Detail("environment")} is silent: see the environment alert.",
                    "offline_over_1d" when f.Detail("scope") == "environment" => $"No service in {f.Detail("environment")} has sent telemetry, and the Offline ones have been Offline for more than {Span(RuleTemplates.StaleOffline)}: "
                        + "no new environment alert opens, and an open one keeps its state.",
                    "offline_over_1d" => $"{f.Subject} has been Offline for more than {Span(RuleTemplates.StaleOffline)}: no new alert opens for it, and an open one keeps its state.",
                    _ => $"No health state was found for {f.Subject}: the alert keeps its state.",
                }),
            // The value is 1 (a scrape worked in the window) or 0 (none did). No data is a target with no points at all: no longer scraped, or the Collector is down.
            [RuleTemplate.ScrapeTargetDown] = new(Count, "scrape", ScrapeTargetClause,
                f => "It resolves when a scrape succeeds" + (f.Rule.RecoveryDuration > TimeSpan.Zero ? $" and keeps succeeding for {Span(f.Rule.RecoveryDuration)}" : ""),
                f => $"{f.Subject} had no scrape result in the last {f.Window}: it is no longer scraped, or the Collector is down. The alert keeps its state."),
            // The value is the age in minutes of the last successful health pass, so it is a breach, the band or a recovery; no data is no state yet.
            [RuleTemplate.HealthStalled] = new(Minutes, "age of the last evaluation", HealthStalledClause, null, _ => "No health state yet: nothing to judge."),
            [RuleTemplate.IntegrationHealth] = new(Count, "", f => $"{f.Detail("instance", "An integration instance")} ({f.Detail("plugin", "plugin")}) failed "
                + $"{f.Detail("consecutiveFailures", "N")} checks in a row: {Cut(f.Detail("failure", "the failure"), 200)}", _ => "It resolves at its next successful check"),
        };

        // fired is false for an alert that cleared while pending: no cooldown follows it.
        public static AlertExplanation Explain(RuleDefinition rule, IReadOnlyDictionary<string, string>? evidence, AlertState? state, string subject, bool fired = true)
        {
            var f = new Facts(rule, evidence, subject);
            if (!Rows.TryGetValue(rule.Template, out var row))
            {
                var at = f.Detail("value") is { Length: > 0 } ? $" at {f.Detail("value")}" : "";
                return new($"{Clean(rule.Name)} fired for {f.Subject}{at}{(f.Detail("threshold") is { Length: > 0 } t ? $", threshold {t}" : "")}.",
                    "It resolves when its source reports recovery.");
            }
            f.Format = row.Format;
            // "For 5 min" is only true of a breach with a ForDuration, and an integration alert has no duration.
            var timed = f.Phase == Condition.Breach && rule.Template != RuleTemplate.IntegrationHealth && rule.ForDuration > TimeSpan.Zero;
            var source = f.Detail("thresholdSource") is { Length: > 0 } s ? $" (threshold from {s})" : "";
            var why = f.Phase == Condition.NoData
                ? row.Held?.Invoke(f) ?? $"The last evaluation had no usable data (no value or threshold{(rule.UsesSamples ? $", or fewer than {rule.MinimumSamples} samples" : "")}): the alert keeps its state. No data is never read as zero."
                : Baseline(f, state) is { } normal ? normal + (state == AlertState.Pending && timed ? $" It fires if this lasts {Span(rule.ForDuration)}." : "")
                : state == AlertState.Pending && timed ? $"{row.Clause(f)}{source}. It fires if this lasts {Span(rule.ForDuration)}."
                : $"{row.Clause(f)}{source}{(timed ? $", for {Span(rule.ForDuration)}" : "")}.";
            var resolves = row.Resolves is { } own ? own(f) + "."
                : $"It resolves when the {row.Noun} {(rule.RecoveryDuration > TimeSpan.Zero ? "stays " : "is ")}{(rule.FiresAbove ? "at or below" : "more than")} {f.Show(f.R)}"
                    + (rule.RecoveryDuration > TimeSpan.Zero ? $" for {Span(rule.RecoveryDuration)}" : "") + ".";
            if (state == AlertState.Resolved)
            {
                resolves = fired && rule.Cooldown > TimeSpan.Zero ? $"A new alert can't fire until {Span(rule.Cooldown)} after it resolved." : "It has resolved.";
            }
            return new(why, resolves);
        }

        private static readonly Dictionary<RuleTemplate, string> BaselineNouns = new()
        {
            [RuleTemplate.ErrorRate] = "Error rate", [RuleTemplate.LatencyP95] = "The p95 latency", [RuleTemplate.ThroughputAbsent] = "Traffic",
            [RuleTemplate.HostCpu] = "CPU use", [RuleTemplate.HostDisk] = "Disk use",
        };

        private static readonly Dictionary<string, string> Weekdays = new()
        {
            ["Mon"] = "Mondays", ["Tue"] = "Tuesdays", ["Wed"] = "Wednesdays", ["Thu"] = "Thursdays", ["Fri"] = "Fridays", ["Sat"] = "Saturdays", ["Sun"] = "Sundays",
        };

        /// <summary>
        /// A baseline alert's value against its learned normal range (W-53, console design §4), or null when a key is missing, so the template's sentence
        /// stands and never half a sentence. Names are cut so the email and inbox (600 characters) always carry it whole.
        /// </summary>
        private static string? Baseline(Facts f, AlertState? state)
        {
            if (f.Detail("thresholdSource") != BaselineSettings.Provider || f.Num("value") is not { } value || f.Num("centre") is not { } centre
                || f.Num("spread") is not { } spread || spread <= 0 || f.Num("k") is not { } k || f.Num("history") is not { } days)
            {
                return null;
            }
            var noun = f.Rule.Template == RuleTemplate.MetricThreshold ? Cut(f.Detail("metric", f.Rule.Metric?.Name ?? ""), 64) : BaselineNouns.GetValueOrDefault(f.Rule.Template);
            if (string.IsNullOrEmpty(noun)) return null;
            var normal = $"{f.Show(centre)} ± {f.Show(spread)}";
            if (state == AlertState.Resolved && f.Phase == Condition.Recovered) return $"{noun} is back to normal: {f.Show(value)} (normal {normal}).";

            var when = "";
            if (f.Detail("bucket") != "all")
            {
                if (f.Detail("bucket").Split(' ') is not [var day, var hour] || !Weekdays.TryGetValue(day, out var weekday) || f.Detail("timeZone") is not { Length: > 0 } zone) return null;
                when = $" for {weekday} at {Cut(hour, 5)} ({Cut(zone, 40)})";
            }
            var spreads = Math.Abs(value - centre) / spread;
            var now = f.Rule.Template == RuleTemplate.ThroughputAbsent ? $"{Count(value)} requests in {f.Window}" : f.Show(value);
            // Above, the threshold is max(centre + k·spread, floor): equal to the floor, the floor decided it.
            var floor = f.Rule.FiresAbove && f.Num("floor") is { } at && f.Num("threshold") == at ? $" It fires only above {f.Show(at)}, the rule's floor." : "";
            return $"{noun} is {now}. Normal{when} is {normal}, learned over {Count(days)} day{(days == 1 ? "" : "s")}. That is "
                + $"{(spreads >= 1e15 ? Significant(spreads) : Math.Round(spreads, spreads > 10 ? 0 : 1).ToString("0.#", Invariant))} spreads {(value >= centre ? "above" : "below")} normal; "
                + $"the rule fires at {Count(k)}.{floor}";
        }

        private static string ScrapeTargetClause(Facts f)
        {
            if (f.Detail("state") == "retired") return $"{f.Subject} is retired: its job has sent nothing for long enough that discovery retired it";
            var target = $"{f.Detail("instance", f.Subject)} (job {f.Detail("job", "?")})";
            return f.Phase == Condition.Breach ? $"{target} could not be scraped (up = 0) in the last {f.Window}" : $"{target} was scraped successfully in the last {f.Window}";
        }

        private static string HealthStalledClause(Facts f)
        {
            var since = DateTimeOffset.TryParse(f.Detail("lastSuccess"), Invariant, DateTimeStyles.None, out var at) ? $" since {at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", Invariant)} UTC" : "";
            return f.Phase == Condition.Breach
                ? $"Health has not completed an evaluation{since} (last successful evaluation {f.Value} ago, {f.Side}): ClickHouse is unreadable or the health worker is stopped. "
                    + "Service down alerts are held until it completes"
                : $"Health completed an evaluation {f.Value} ago ({f.Side})";
        }

        private static string Minutes(double v) => $"{Count(v)} min";

        private static string ServiceDownClause(Facts f)
        {
            var environment = f.Detail("environment", "its environment");
            var last = DateTimeOffset.TryParse(f.Detail("lastEvidence"), Invariant, DateTimeStyles.None, out var at) ? $" since {at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", Invariant)} UTC" : "";
            if (f.Detail("scope") == "environment")
            {
                return f.Phase == Condition.Breach
                    ? $"No service in {environment} has sent telemetry{last} ({f.Detail("services", "N")} Offline)"
                    : $"{environment} is not silent: it has a service with telemetry, or none Offline";
            }
            var grace = TimeSpan.TryParse(f.Detail("grace"), Invariant, out var span) ? $" (grace {Span(span)})" : "";
            return f.Phase == Condition.Breach ? $"{f.Subject} is Offline: no telemetry{last}{grace}" : $"{f.Subject} is {f.Detail("state", "not Offline")}";
        }

        private static string MetricClause(Facts f)
        {
            var filters = f.Detail("filters");
            var name = f.Detail("metric", f.Rule.Metric?.Name ?? "The metric");
            var aggregation = f.Detail("aggregation", f.Rule.Metric?.Aggregation.ToString() ?? "");
            var bucket = f.Detail("bucketLower") is { Length: > 0 } lower ? $" (estimated within {lower}–{f.Detail("bucketUpper")})" : "";
            return $"{name} ({aggregation}{(filters.Length > 0 ? "; " + filters : "")}) was {f.Value}{bucket} in the last {f.Window}, {f.Side}";
        }

        // 3 significant digits, like the Console's formatValue; the two can round differently at the edge.
        private static string Significant(double v)
        {
            if (v == 0 || !double.IsFinite(v)) return v == 0 ? "0" : "?";
            // Spelled out, 1e300 would be some 400 characters.
            if (Math.Abs(v) >= 1e15) return v.ToString("0.##E+0", Invariant);
            var digits = 2 - (int)Math.Floor(Math.Log10(Math.Abs(v)));
            return (digits >= 0 ? Math.Round(v, Math.Min(digits, 15)) : Math.Round(v / Math.Pow(10, -digits)) * Math.Pow(10, -digits)).ToString("#,0.###############", Invariant);
        }

        private static string Ratio(double v) => $"{Significant(v * 100)} %";

        private static string Count(double v) => v == Math.Floor(v) && Math.Abs(v) < 1e15 ? v.ToString("N0", Invariant) : Significant(v);

        private static string Millis(double v) => v < 1000 ? $"{Math.Round(v, 1).ToString(Invariant)} ms"
            : v < 60_000 ? $"{(v / 1000).ToString("0.00", Invariant)} s" : $"{(int)(v / 60_000)} m {Math.Round(v % 60_000 / 1000):00} s";

        private static string Unit(double v, string unit) => unit switch
        {
            "" or "1" => Significant(v),
            "By" => $"{Significant(v)} bytes",
            _ => $"{Significant(v)} {Cut(unit.Replace("{", "").Replace("}", ""), 16)}",
        };

        private static string Span(TimeSpan t) => t == TimeSpan.Zero ? "0 s"
            : t.TotalSeconds < 1 ? $"{t.TotalMilliseconds:0} ms"
            : t.TotalSeconds % 86_400 == 0 ? $"{t.TotalDays:0} d"
            : t.TotalSeconds % 3600 == 0 ? $"{t.TotalHours:0} h"
            : t.TotalSeconds % 60 == 0 ? $"{t.TotalMinutes:0} min"
            : $"{t.TotalSeconds.ToString("0.##", Invariant)} s";

        // Evidence and names are tenant data, possibly an attacker's: control characters out, one line.
        private static string Clean(string text) => string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c)).Trim();

        // Never between the halves of a surrogate pair.
        private static string Cut(string text, int max) => text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)] + "…";
    }
}
