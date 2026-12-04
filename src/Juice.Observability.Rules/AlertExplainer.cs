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

        private sealed class Facts(RuleDefinition rule, IReadOnlyDictionary<string, string>? evidence, AlertState? state, string subject)
        {
            public RuleDefinition Rule { get; } = rule;
            public AlertState? State { get; } = state;
            // Evidence null: the rule's own condition, with N and M standing for what an evaluation would find.
            public bool Condition { get; } = evidence is null;
            public Func<double, string> Format { get; set; } = Count;
            public string Subject { get; } = Clean(subject);

            public string Detail(string key, string placeholder = "")
                => evidence is not null && evidence.TryGetValue(key, out var v) ? Clean(v) : placeholder;

            private double? Num(string key) => evidence is not null && evidence.TryGetValue(key, out var v) && double.TryParse(v, Invariant, out var n) ? n : null;

            public double T => Num("threshold") ?? Rule.Threshold;
            public double R => Num("recoveryThreshold") ?? Rule.Recovery;
            public string Value => Num("value") is { } v ? Show(v) : Condition ? "N" : "no value";
            public string Samples => Condition ? "M" : Detail("samples", "?");

            public string Window => Span(DateTimeOffset.TryParse(Detail("from"), Invariant, DateTimeStyles.None, out var from)
                && DateTimeOffset.TryParse(Detail("to"), Invariant, DateTimeStyles.None, out var to) ? to - from : Rule.Window);

            // A metric's unit is its own, from the evidence; every other template's is its row's.
            public string Show(double v) => Rule.Template == RuleTemplate.MetricThreshold ? Unit(v, Detail("unit")) : Format(v);

            public string Breach => $"{(Rule.FiresAbove ? "above" : "at most")} {Show(T)}"
                + (Detail("thresholdSource") is { Length: > 0 } source ? $" (threshold from {source})" : "");
        }

        private sealed record Row(Func<double, string> Format, string Noun, Func<Facts, string> Clause, Func<Facts, string>? Resolves = null);

        // One row per template. The clause says what the evaluator measured and ends with f.Breach; Noun is what recovery waits on.
        private static readonly Dictionary<RuleTemplate, Row> Rows = new()
        {
            [RuleTemplate.ErrorRate] = new(Ratio, "rate", f => $"{f.Subject} failed {f.Value} of {f.Samples} requests in the last {f.Window}, {f.Breach}"),
            [RuleTemplate.DeliveryFailureRate] = new(Ratio, "rate", f => $"{f.Subject} failed {f.Value} of {f.Samples} deliveries in the last {f.Window}, {f.Breach}"),
            [RuleTemplate.LatencyP95] = new(Millis, "latency", f => $"{f.Subject}'s p95 latency was {f.Value} over {f.Samples} requests in the last {f.Window}, {f.Breach}"),
            [RuleTemplate.MediatorErrors] = new(Count, "count", f => $"{f.Value} of {f.Samples} mediator requests failed in the last {f.Window}, {f.Breach}"),
            [RuleTemplate.ConsumerFailures] = new(Count, "count", f => $"{f.Value} of {f.Samples} consumed messages failed in the last {f.Window}, {f.Breach}"),
            [RuleTemplate.HostMemory] = new(Ratio, "usage", f => $"{f.Subject} used {f.Value} of its memory, {f.Breach}"),
            [RuleTemplate.HostCpu] = new(Ratio, "usage", f => $"{f.Subject} used {f.Value} of its CPU, {f.Breach}"),
            [RuleTemplate.HostDisk] = new(Ratio, "usage", f => $"{f.Subject} used {f.Value} of its disk{(f.Detail("mount") is { Length: > 0 } mount ? " " + mount : "")}, {f.Breach}"),
            [RuleTemplate.MetricThreshold] = new(Count, "value", MetricClause),
            [RuleTemplate.ThroughputAbsent] = new(Count, "count",
                f => $"{f.Subject} received {f.Value} requests in the last {f.Window} (at most {f.Show(f.T)}) after {f.Samples} in the hour before",
                f => (f.R == 0 ? "It resolves when a request arrives" : $"It resolves when more than {f.Show(f.R)} arrive in a window")
                    + (f.Rule.RecoveryDuration > TimeSpan.Zero ? $" and it stays so for {Span(f.Rule.RecoveryDuration)}" : "")
                    + ". Services with no traffic in the hour before aren't checked; past that, it is no data and the alert stays as it is."),
            [RuleTemplate.IntegrationHealth] = new(Count, "", f => $"{f.Detail("instance", "An integration instance")} ({f.Detail("plugin", "plugin")}) failed "
                + $"{f.Detail("consecutiveFailures", "N")} checks in a row: {Cut(f.Detail("failure", "the failure"), 200)}", _ => "It resolves at its next successful check"),
        };

        public static AlertExplanation Explain(RuleDefinition rule, IReadOnlyDictionary<string, string>? evidence, AlertState? state, string subject)
        {
            var f = new Facts(rule, evidence, state, subject);
            if (!Rows.TryGetValue(rule.Template, out var row))
            {
                var at = f.Detail("value") is { Length: > 0 } ? $" at {f.Detail("value")}" : "";
                return new($"{Clean(rule.Name)} fired for {f.Subject}{at}{(f.Detail("threshold") is { Length: > 0 } t ? $", threshold {t}" : "")}.",
                    "It resolves when its source reports recovery.");
            }
            f.Format = row.Format;
            var recovery = rule.Template == RuleTemplate.IntegrationHealth ? "" : $", for {Span(rule.ForDuration)}";
            var why = f.Detail("condition") == nameof(Condition.NoData)
                ? $"The last evaluation had no data{(rule.UsesSamples ? $" (fewer than {rule.MinimumSamples} samples)" : "")}: the alert keeps its state. No data is never read as zero."
                : state == AlertState.Pending && recovery.Length > 0 ? $"{row.Clause(f)}. It fires if this lasts {Span(rule.ForDuration)}." : $"{row.Clause(f)}{recovery}.";
            var resolves = row.Resolves is { } own ? own(f) + "."
                : $"It resolves when the {row.Noun} {(rule.RecoveryDuration > TimeSpan.Zero ? "stays " : "is ")}{(rule.FiresAbove ? "at or below" : "more than")} {f.Show(f.R)}"
                    + (rule.RecoveryDuration > TimeSpan.Zero ? $" for {Span(rule.RecoveryDuration)}" : "") + ".";
            if (state == AlertState.Resolved)
            {
                resolves = rule.Cooldown > TimeSpan.Zero ? $"A new alert can't fire until {Span(rule.Cooldown)} after it resolved." : "It has resolved.";
            }
            return new(why, resolves);
        }

        private static string MetricClause(Facts f)
        {
            var filters = f.Detail("filters");
            var name = f.Detail("metric", f.Rule.Metric?.Name ?? "The metric");
            var aggregation = f.Detail("aggregation", f.Rule.Metric?.Aggregation.ToString() ?? "");
            var bucket = f.Detail("bucketLower") is { Length: > 0 } lower ? $" (estimated within {lower}–{f.Detail("bucketUpper")})" : "";
            return $"{name} ({aggregation}{(filters.Length > 0 ? "; " + filters : "")}) was {f.Value}{bucket} in the last {f.Window}, {f.Breach}";
        }

        // 3 significant digits, like the Console's formatValue; the two can round differently at the edge.
        private static string Significant(double v)
        {
            if (v == 0 || !double.IsFinite(v)) return v == 0 ? "0" : "?";
            var digits = 2 - (int)Math.Floor(Math.Log10(Math.Abs(v)));
            return (digits >= 0 ? Math.Round(v, Math.Min(digits, 15)) : Math.Round(v / Math.Pow(10, -digits)) * Math.Pow(10, -digits)).ToString("#,0.###############", Invariant);
        }

        private static string Ratio(double v) => $"{Significant(v * 100)} %";

        private static string Count(double v) => v == Math.Floor(v) ? v.ToString("N0", Invariant) : Significant(v);

        private static string Millis(double v) => v < 1000 ? $"{Math.Round(v, 1).ToString(Invariant)} ms"
            : v < 60_000 ? $"{(v / 1000).ToString("0.00", Invariant)} s" : $"{(int)(v / 60_000)} m {Math.Round(v % 60_000 / 1000):00} s";

        private static string Unit(double v, string unit) => unit switch
        {
            "" or "1" => Significant(v),
            "By" => $"{Significant(v)} bytes",
            _ => $"{Significant(v)} {unit.Replace("{", "").Replace("}", "")}",
        };

        private static string Span(TimeSpan t) => t == TimeSpan.Zero ? "0 s"
            : t.TotalSeconds < 1 ? $"{t.TotalMilliseconds:0} ms"
            : t.TotalSeconds % 86_400 == 0 ? $"{t.TotalDays:0} d"
            : t.TotalSeconds % 3600 == 0 ? $"{t.TotalHours:0} h"
            : t.TotalSeconds % 60 == 0 ? $"{t.TotalMinutes:0} min"
            : $"{t.TotalSeconds.ToString("0.##", Invariant)} s";

        // Evidence and names are tenant data, possibly an attacker's: control characters out, one line.
        private static string Clean(string text) => string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c)).Trim();

        private static string Cut(string text, int max) => text.Length > max ? text[..max] + "…" : text;
    }
}
