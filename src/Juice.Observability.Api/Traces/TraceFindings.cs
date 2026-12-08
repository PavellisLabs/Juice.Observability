using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Juice.Observability.Api.Traces
{
    /// <summary>What the trace page opens with (core #267, Layer 1): a summary and deterministic findings, most severe first.</summary>
    public sealed record TraceFindingsDto(string TraceId, TraceFindingsSummaryDto Summary, IReadOnlyList<TraceFindingDto> Findings);

    /// <summary>The root span: what the user got. <c>UsualScope</c> is <c>route</c> when <c>UsualMs</c> is known.</summary>
    public sealed record TraceFindingsSummaryDto(string? RootService, string? RootName, string? Status, double? DurationMs, double? UsualMs,
        string? UsualScope, int Spans, int Services, int Logs);

    /// <summary>One finding: its kind, <c>error</c>, <c>warning</c> or <c>info</c>, plain text from the trace's own values, and its evidence.</summary>
    public sealed record TraceFindingDto(string Kind, string Severity, string Text, IReadOnlyList<FindingEvidenceDto> Evidence);

    /// <summary>A span (<c>{ span }</c>) or a log line (<c>{ log: { timestamp, spanId } }</c>) the finding points to.</summary>
    public sealed record FindingEvidenceDto(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Span,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FindingLogRefDto? Log);

    public sealed record FindingLogRefDto(DateTimeOffset Timestamp, string? SpanId);

    /// <summary>A span as the rules read it. <c>Kind</c> is the exporter's (<c>Server</c>, <c>Client</c>, …), <c>Status</c> its status code.</summary>
    public sealed record FindingSpan(string SpanId, string? ParentSpanId, string Service, string Name, string Kind, DateTimeOffset Start, double DurationMs,
        string Status, string? StatusMessage, IReadOnlyDictionary<string, string> Attributes, string? Instance = null);

    /// <summary>A log line of the trace. <c>Sampled</c> is its trace flags' sampled bit, or null when the source sent no flags (0).</summary>
    public sealed record FindingLog(DateTimeOffset Timestamp, string? SpanId, string Service, string Severity, int SeverityNumber, string Body,
        IReadOnlyDictionary<string, string> Attributes, bool? Sampled);

    /// <summary>
    /// The baselines the rules compare with, all from the 24 hours before the trace: the p50 per (service, span name) in traces with the same
    /// root (null below 5 traces), the p50 per (service, span name) of client calls over all routes, and when the root's instance sent its first
    /// span. <see cref="Skipped"/>: they weren't read in time, and no rule uses them.
    /// </summary>
    public sealed record FindingBaselines(IReadOnlyDictionary<(string Service, string Name), double> Route,
        IReadOnlyDictionary<(string Service, string Name), double> AllRoutes, DateTimeOffset? InstanceFirstSeen, bool Skipped = false)
    {
        public static readonly FindingBaselines None = new(new Dictionary<(string, string), double>(), new Dictionary<(string, string), double>(), null);
    }

    /// <summary>
    /// The Layer 1 rules (spec .specs/trace-findings.md, port of the ai-bench prototype): generic, deterministic, with no app's names. The text
    /// uses only the trace's own values (service, span name, URL path without the query, status, ms) and log bodies of at most 300 characters,
    /// as the Collector masked them.
    /// </summary>
    public static class TraceFindings
    {
        public const string Error = "error", Warning = "warning", Info = "info";
        public const int MaxLogFindings = 20, MaxLogText = 300;
        public const double SlowFactor = 3, SlowMinMs = 100, GapMinMs = 1000, GapShare = 0.25, WrapperShare = 0.1, OpaqueShare = 0.25, ColdStartSeconds = 60;

        private static readonly Regex Placeholder = new(@"\{@?([A-Za-z0-9_.]+)(:[^}]*)?\}", RegexOptions.Compiled);
        private static readonly Regex Unfilled = new(@"\{[A-Za-z]+\}", RegexOptions.Compiled);
        private static readonly Regex FailureWords = new(@"\b(fail(ed|ure)?|denied|forbidden|unauthori[sz]ed|refused|rejected)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
        private static readonly string[] MaskMarkers = ["***jwt***", "Bearer ***"];

        private sealed class Node(FindingSpan span)
        {
            public FindingSpan Span { get; } = span;
            public double StartMs { get; } = span.Start.ToUnixTimeMilliseconds() + span.Start.Ticks % TimeSpan.TicksPerMillisecond / 10_000d;
            public double EndMs => StartMs + Span.DurationMs;
            public Node? Parent { get; set; }
            public bool Orphan { get; set; }
            public List<Node> Children { get; } = [];
            public double SelfMs { get; set; }
            public bool Wrapper => Children.Count > 0 && SelfMs < WrapperShare * Span.DurationMs;
            public double? UsualMs { get; set; }
            public string? UsualScope { get; set; }
        }

        public static TraceFindingsDto Analyze(string traceId, IReadOnlyList<FindingSpan> spans, IReadOnlyList<FindingLog> logs, FindingBaselines baselines,
            bool spansCut = false, bool logsCut = false)
        {
            var findings = new List<TraceFindingDto>();
            void Add(string kind, string severity, string text, params FindingEvidenceDto[] evidence) => findings.Add(new(kind, severity, text, evidence));

            if (spans.Count == 0)
            {
                NoSpans(logs, Add);
                Limits(spansCut, logsCut, baselines, Add);
                return new(traceId, new(null, null, null, null, null, null, 0, 0, logs.Count), Ordered(findings));
            }

            var nodes = spans.Select(s => new Node(s)).ToList();
            var byId = nodes.GroupBy(n => n.Span.SpanId).ToDictionary(g => g.Key, g => g.First());
            var root = nodes.FirstOrDefault(n => n.Span.ParentSpanId is null)
                ?? nodes.OrderBy(n => n.StartMs).ThenByDescending(n => n.Span.DurationMs).First();
            foreach (var n in nodes.Where(n => n != root))
            {
                if (n.Span.ParentSpanId is { } p && byId.TryGetValue(p, out var parent)) n.Parent = parent;
                else if (n.Span.ParentSpanId is not null)
                {
                    // Never exported: the innermost span of the same service that encloses it in time adopts it (for time accounting only).
                    n.Orphan = true;
                    n.Parent = nodes.Where(h => h != n && h.Span.Service == n.Span.Service && h.StartMs <= n.StartMs && h.EndMs >= n.EndMs)
                        .OrderBy(h => h.Span.DurationMs).FirstOrDefault() ?? root;
                }
            }
            foreach (var n in nodes) n.Parent?.Children.Add(n);
            foreach (var n in nodes)
            {
                n.SelfMs = Math.Max(0, n.Span.DurationMs - Covered(n.Children.Select(c => (Math.Max(c.StartMs, n.StartMs), Math.Min(c.EndMs, n.EndMs)))));
                if (baselines.Route.TryGetValue((n.Span.Service, n.Span.Name), out var route)) (n.UsualMs, n.UsualScope) = (route, "this route");
                // Only a client call (one name per URL) may borrow the all-routes baseline; an internal span's name means different work per route.
                else if (n.Span.Kind == "Client" && baselines.AllRoutes.TryGetValue((n.Span.Service, n.Span.Name), out var all)) (n.UsualMs, n.UsualScope) = (all, "all routes");
            }

            var rootStatus = HttpStatus(root.Span);
            var summary = new TraceFindingsSummaryDto(root.Span.Service, root.Span.Name,
                rootStatus?.ToString(CultureInfo.InvariantCulture) ?? (root.Span.Status is "Ok" or "Error" ? root.Span.Status : null), Round(root.Span.DurationMs),
                root.UsualScope == "this route" ? root.UsualMs : null, root.UsualScope == "this route" ? "route" : null,
                spans.Count, spans.Select(s => s.Service).Distinct().Count(), logs.Count);

            bool Opaque(Node n) => n.Span.Kind == "Client" && n.Children.Count == 0 && Attr(n.Span, "server.address") is not null && !IsDatabase(n.Span);
            bool Slow(Node n) => !n.Wrapper && n.UsualMs is { } u && n.Span.DurationMs >= SlowFactor * u && n.Span.DurationMs - u >= SlowMinMs;

            // Time: self time by owner (a call into a host with no telemetry is that host's time; a database call the database's), then the top three.
            string Owner(Node n) => Opaque(n) ? $"{Attr(n.Span, "server.address")} (no telemetry)" : IsDatabase(n.Span) ? $"{n.Span.Service} → database" : n.Span.Service;
            var byOwner = nodes.GroupBy(Owner).Select(g => (Owner: g.Key, Ms: g.Sum(n => n.SelfMs))).OrderByDescending(o => o.Ms).ToList();
            var total = byOwner.Sum(o => o.Ms) is > 0 and var t ? t : 1;
            Add("time", Info, "Self time by service: " + string.Join(", ", byOwner.Select(o => $"{o.Owner} {Ms(o.Ms)} ms ({Pct(o.Ms / total)}%)")) + ".");
            var top = nodes.Where(n => !n.Wrapper && n.SelfMs >= 1).OrderByDescending(n => n.SelfMs).Take(3).ToList();
            if (top.Count > 0)
                Add("time", Info, "Most self time: " + string.Join("; ", top.Select(n => $"{Describe(n.Span)} {Ms(n.SelfMs)} ms{Usual(n)}")) + ".",
                    [.. top.Select(n => SpanRef(n.Span))]);

            foreach (var n in nodes.Where(Slow))
                Add("slow", Warning, $"Slow: {Describe(n.Span)} took {Ms(n.Span.DurationMs)} ms, usual {Ms(n.UsualMs!.Value)} ms ({n.UsualScope}).", SpanRef(n.Span));

            Gaps(nodes, logs, Add);

            if (baselines.InstanceFirstSeen is { } first && root.Span.Instance is { } instance && summary.UsualMs is { } rootUsual
                && root.Span.DurationMs >= SlowFactor * rootUsual && (root.Span.Start - first).TotalSeconds is >= 0 and <= ColdStartSeconds and var since)
                Add("cold-start", Warning, $"Cold start: instance {instance} of {root.Span.Service} sent its first span {since:0} s before this trace, "
                    + $"which took {Ms(root.Span.DurationMs)} ms against a usual {Ms(rootUsual)} ms.", SpanRef(root.Span));

            foreach (var n in nodes.Where(Opaque))
            {
                var code = HttpStatus(n.Span);
                if (Slow(n) || code is >= 400 || (n.Span.DurationMs >= OpaqueShare * root.Span.DurationMs && n.Span.DurationMs >= SlowMinMs))
                    Add("opaque", Warning, $"{Attr(n.Span, "server.address")} sends no telemetry in this trace, so what happened inside it isn't visible: "
                        + $"{Join(Attr(n.Span, "http.request.method") ?? Attr(n.Span, "http.method"), PathOf(n.Span))} → {(code?.ToString(CultureInfo.InvariantCulture) ?? n.Span.Status)}, "
                        + $"{Ms(n.Span.DurationMs)} ms ({Pct(n.Span.DurationMs / Math.Max(root.Span.DurationMs, 1e-9))}% of the request{Usual(n, "; usual ")}).", SpanRef(n.Span));
            }

            static bool IsError(Node n) => n.Span.Status == "Error" || HttpStatus(n.Span) is >= 500;
            static bool ErrorBelow(Node n) => n.Children.Any(c => IsError(c) || ErrorBelow(c));
            foreach (var n in nodes.Where(n => IsError(n) && !ErrorBelow(n)).OrderBy(n => n.EndMs))
            {
                var path = new List<string>();
                for (var p = n; p is not null; p = p.Parent) if (IsError(p)) path.Add($"{p.Span.Service} \"{p.Span.Name}\"");
                var outcome = string.Join(" ", new[] { HttpStatus(n.Span)?.ToString(CultureInfo.InvariantCulture), n.Span.StatusMessage ?? Attr(n.Span, "error.type") }
                    .Where(v => !string.IsNullOrEmpty(v)).Distinct());
                Add("error-origin", Error, $"Error origin: {Describe(n.Span)}{(outcome.Length > 0 ? " → " + Clip(outcome, MaxLogText) : "")}"
                    + (path.Count > 1 ? $"; it propagated up: {string.Join(" → ", path)}." : "."), SpanRef(n.Span));
            }
            foreach (var n in nodes.Where(n => n.Span.Kind == "Client" && HttpStatus(n.Span) is >= 400 and < 500 && !IsError(n)))
                Add("call-failed", Warning, $"Call answered {HttpStatus(n.Span)}: {n.Span.Service} → {PathOf(n.Span) ?? n.Span.Name}.", SpanRef(n.Span));

            LogFindings(logs, Add);
            if (rootStatus is >= 200 and < 400 && (nodes.Any(IsError) || logs.Any(l => Level(l) >= 17)))
                Add("hidden-failure", Error, $"The user got HTTP {rootStatus}, but the trace contains failures (see the error origin and error logs): "
                    + "the answer may hide a failed operation.", SpanRef(root.Span));

            if (spans.Any(s => s.Attributes.Values.Any(Masked) || Masked(s.StatusMessage)) || logs.Any(l => Masked(l.Body) || l.Attributes.Values.Any(Masked)))
                Add("secret", Warning, "Credentials were logged (the Collector masked them on ingest): fix the logging.");

            foreach (var g in nodes.Where(n => n.Orphan).GroupBy(n => n.Span.Service))
                Add("telemetry", Info, $"{g.Count()} span(s) in {g.Key} point to a parent span that was never exported, so the tree has gaps there "
                    + "(their time is counted under the enclosing span).", [.. g.Take(3).Select(n => SpanRef(n.Span))]);
            var unfilled = logs.Count(l => Unfilled.IsMatch(Render(l)));
            if (unfilled > 0) Add("telemetry", Info, $"{unfilled} log record(s) carry only a message template with some values missing.");
            Limits(spansCut, logsCut, baselines, Add);
            return new(traceId, summary, Ordered(findings));
        }

        private static void NoSpans(IReadOnlyList<FindingLog> logs, Action<string, string, string, FindingEvidenceDto[]> add)
        {
            var services = string.Join(", ", logs.Select(l => l.Service).Distinct());
            var evidence = logs.Take(3).Select(LogRef).ToArray();
            // Not sampled only when every line says so: a line without flags says nothing about the sampler.
            if (logs.All(l => l.Sampled == false))
                add("not-sampled", Info, $"No spans exist for this trace. All {logs.Count} log line(s) that carry its id ({services}) are marked not sampled: "
                    + "the apps' samplers dropped the request, so no spans were exported.", evidence);
            else
                add("spans-missing", Warning, $"No spans exist for this trace, but {logs.Count(l => l.Sampled != false)} of {logs.Count} log line(s) ({services}) "
                    + "are marked sampled or carry no sampling flag: spans may be missing (an export failure or delay, or a source that doesn't sample).", evidence);
        }

        // Inside a span with children (not a call: its time is the callee's), the longest interval that no child covers and no log falls in (a log
        // at the interval's edge doesn't break it).
        private static void Gaps(List<Node> nodes, IReadOnlyList<FindingLog> logs, Action<string, string, string, FindingEvidenceDto[]> add)
        {
            var logTimes = logs.Select(l => (Ms: l.Timestamp.ToUnixTimeMilliseconds() + l.Timestamp.Ticks % TimeSpan.TicksPerMillisecond / 10_000d, Log: l))
                .OrderBy(l => l.Ms).ToList();
            foreach (var n in nodes.Where(n => n.Children.Count > 0 && n.Span.Kind is not ("Client" or "Producer") && !IsDatabase(n.Span) && n.Span.DurationMs >= GapMinMs))
            {
                var cuts = n.Children.Select(c => (Math.Max(c.StartMs, n.StartMs), Math.Min(c.EndMs, n.EndMs))).Where(c => c.Item2 > c.Item1)
                    .Concat(logTimes.Where(l => l.Ms > n.StartMs && l.Ms < n.EndMs).Select(l => (l.Ms, l.Ms)))
                    .OrderBy(c => c.Item1).ToList();
                double from = n.StartMs, bestStart = 0, bestLength = 0;
                foreach (var (a, b) in cuts.Append((n.EndMs, n.EndMs)))
                {
                    if (a - from > bestLength) (bestStart, bestLength) = (from, a - from);
                    from = Math.Max(from, b);
                }
                if (bestLength < GapMinMs || bestLength < GapShare * n.Span.DurationMs) continue;
                var before = logTimes.LastOrDefault(l => l.Ms <= bestStart && l.Ms >= n.StartMs).Log;
                add("gap", Warning, $"{Ms(bestLength)} ms inside {Describe(n.Span)} with no spans or logs: work that isn't traced"
                    + (before is null ? "." : $". The last log before it: {Clip(Render(before), MaxLogText)}"),
                    before is null ? [SpanRef(n.Span)] : [SpanRef(n.Span), LogRef(before)]);
            }
        }

        private static void LogFindings(IReadOnlyList<FindingLog> logs, Action<string, string, string, FindingEvidenceDto[]> add)
        {
            var found = new List<(string Severity, string Text, FindingLog Log)>();
            foreach (var l in logs)
            {
                var level = Level(l);
                var text = Render(l);
                if (level >= 13)
                {
                    var name = level >= 21 ? "Critical" : level >= 17 ? "Error" : "Warning";
                    found.Add((level >= 17 ? Error : Warning, $"{name} log in {l.Service}: {Clip(text, MaxLogText)}"
                        + (l.Attributes.TryGetValue("exception.type", out var type) ? $" (exception {Clip(type, 120)})" : ""), l));
                }
                else if (level >= 9 && !text.StartsWith("Executed DbCommand", StringComparison.Ordinal) && FailureWords.IsMatch(text))
                    found.Add((Info, $"Information log reporting a failure in {l.Service}: {Clip(text, MaxLogText)}", l));
            }
            // The most severe first, so the cap keeps them.
            var ordered = found.OrderBy(f => Rank(f.Severity)).ToList();
            foreach (var f in ordered.Take(MaxLogFindings)) add("log", f.Severity, f.Text, [LogRef(f.Log)]);
            if (ordered.Count > MaxLogFindings) add("log", Info, $"And {ordered.Count - MaxLogFindings} more log finding(s).", []);
        }

        private static void Limits(bool spansCut, bool logsCut, FindingBaselines baselines, Action<string, string, string, FindingEvidenceDto[]> add)
        {
            if (spansCut || logsCut)
                add("telemetry", Info, $"The trace is larger than the findings read ({(spansCut ? "spans" : "")}{(spansCut && logsCut ? " and " : "")}{(logsCut ? "logs" : "")} "
                    + "were cut), so the findings cover part of it.", []);
            if (baselines.Skipped)
                add("telemetry", Info, "The usual times weren't read in time, so no finding compares with them (slow, cold start).", []);
        }

        private static IReadOnlyList<TraceFindingDto> Ordered(List<TraceFindingDto> findings) => [.. findings.OrderBy(f => Rank(f.Severity))];

        private static int Rank(string severity) => severity switch { Error => 0, Warning => 1, _ => 2 };

        /// <summary>The severity number, from the text when the number is missing.</summary>
        private static int Level(FindingLog l) => l.SeverityNumber > 0 ? l.SeverityNumber : l.Severity.ToLowerInvariant() switch
        {
            "critical" or "fatal" => 21, "error" => 17, "warn" or "warning" => 13, "information" or "info" => 9, _ => 0,
        };

        /// <summary>The message with its template's placeholders filled from the record's attributes, one line, masked again defensively.</summary>
        public static string Render(FindingLog l) => Whitespace.Replace(Placeholder.Replace(l.Body,
            m => l.Attributes.TryGetValue(m.Groups[1].Value, out var v) ? Clip(Mask(v), MaxLogText) : m.Value), " ").Trim();

        private static readonly Regex BearerToken = new(@"bearer\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex Jwt = new(@"eyJ[A-Za-z0-9_-]+\.eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*", RegexOptions.Compiled);

        private static string Mask(string value) => Jwt.Replace(BearerToken.Replace(value, "Bearer ***"), "***jwt***");

        private static bool Masked(string? value) => value is not null && MaskMarkers.Any(m => value.Contains(m, StringComparison.Ordinal));

        private static double Covered(IEnumerable<(double Start, double End)> intervals)
        {
            double covered = 0, end = double.NegativeInfinity;
            foreach (var (a, b) in intervals.Where(i => i.End > i.Start).OrderBy(i => i.Start))
            {
                if (a > end) { covered += b - a; end = b; }
                else if (b > end) { covered += b - end; end = b; }
            }
            return covered;
        }

        private static string? Attr(FindingSpan s, string key) => s.Attributes.TryGetValue(key, out var v) && v.Length > 0 ? v : null;

        private static bool IsDatabase(FindingSpan s) => Attr(s, "db.system.name") is not null || Attr(s, "db.system") is not null;

        private static int? HttpStatus(FindingSpan s)
            => int.TryParse(Attr(s, "http.response.status_code") ?? Attr(s, "http.status_code"), NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? code : null;

        /// <summary>The URL's path, never its query.</summary>
        private static string? PathOf(FindingSpan s)
        {
            if (Attr(s, "url.path") is { } path) return Clip(path, 200);
            if (Attr(s, "url.full") is not { } full) return null;
            var cut = full.IndexOfAny(['?', '#']);
            return Clip(cut < 0 ? full : full[..cut], 200);
        }

        private static string Describe(FindingSpan s) => $"{s.Service} {s.Kind} \"{s.Name}\"{(PathOf(s) is { } p && !s.Name.Contains(p, StringComparison.Ordinal) ? " " + p : "")}";

        private static string Usual(Node n, string prefix = " (usual ") => n.UsualMs is { } u
            ? prefix == " (usual " ? $" (usual {Ms(u)} ms, {n.UsualScope})" : $"{prefix}{Ms(u)} ms, {n.UsualScope}" : "";

        private static string Join(string? a, string? b) => string.Join(" ", new[] { a, b }.Where(v => !string.IsNullOrEmpty(v)));

        private static string Clip(string value, int max) => value.Length <= max ? value : value[..max] + "…";

        private static string Ms(double ms) => Math.Round(ms, ms < 10 ? 1 : 0).ToString(CultureInfo.InvariantCulture);

        private static double Round(double ms) => Math.Round(ms, 1);

        private static string Pct(double share) => Math.Round(100 * share).ToString(CultureInfo.InvariantCulture);

        private static FindingEvidenceDto SpanRef(FindingSpan s) => new(s.SpanId, null);

        private static FindingEvidenceDto LogRef(FindingLog l) => new(null, new(l.Timestamp, l.SpanId));
    }
}
