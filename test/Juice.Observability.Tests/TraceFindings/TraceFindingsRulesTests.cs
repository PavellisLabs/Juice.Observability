using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Api.Traces;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.TraceFindings
{
    /// <summary>The Layer 1 rules (core #267, .specs/trace-findings.md) on in-memory spans and logs, thresholds at their edges, and the four fixtures.</summary>
    public sealed class TraceFindingsRulesTests
    {
        private const string TraceId = "0123456789abcdef0123456789abcdef";
        private static readonly DateTimeOffset T0 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        private static readonly Dictionary<string, string> NoAttributes = [];

        private static FindingSpan Span(string id, string? parent, double startMs, double durationMs, string service = "shop-web", string name = "work",
            string kind = "Internal", string status = "Unset", Dictionary<string, string>? attributes = null, string? instance = null)
            => new(id, parent, service, name, kind, T0.AddMilliseconds(startMs), durationMs, status, null, attributes ?? NoAttributes, instance);

        private static FindingLog Log(double atMs, string severity, string body, Dictionary<string, string>? attributes = null, string service = "shop-web",
            bool? sampled = true, string? spanId = null)
            => new(T0.AddMilliseconds(atMs), spanId, service, severity, 0, body, attributes ?? NoAttributes, sampled);

        private static FindingBaselines Route(params (string Service, string Name, double Ms)[] usual)
            => new(usual.ToDictionary(u => (u.Service, u.Name), u => u.Ms), new Dictionary<(string, string), double>(), null);

        private static TraceFindingsDto Analyze(IReadOnlyList<FindingSpan> spans, IReadOnlyList<FindingLog>? logs = null, FindingBaselines? baselines = null,
            bool spansCut = false, bool logsCut = false)
            => Api.Traces.TraceFindings.Analyze(TraceId, spans, logs ?? [], baselines ?? FindingBaselines.None, spansCut, logsCut);

        private static List<TraceFindingDto> Of(TraceFindingsDto result, string kind) => [.. result.Findings.Where(f => f.Kind == kind)];

        private static Dictionary<string, string> Http(int code, string? host = null, string? url = null)
        {
            var a = new Dictionary<string, string> { ["http.response.status_code"] = code.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            if (host is not null) a["server.address"] = host;
            if (url is not null) a["url.full"] = url;
            return a;
        }

        [Fact]
        public void The_summary_is_the_parentless_root_with_its_route_baseline()
        {
            var r = Analyze([Span("b", "a", 10, 50, service: "orders-api", kind: "Server"), Span("a", null, 0, 100, name: "GET /orders", kind: "Server", attributes: Http(200))],
                [Log(20, "Information", "x")], Route(("shop-web", "GET /orders", 40)));
            Assert.Equal(new TraceFindingsSummaryDto("shop-web", "GET /orders", "200", 100, 40, "route", 2, 2, 1), r.Summary);
        }

        [Fact]
        public void Time_counts_self_time_per_owner_a_call_into_an_untraced_host_and_a_database_call_apart()
        {
            var r = Analyze([
                Span("a", null, 0, 1000, kind: "Server"),
                Span("b", "a", 0, 600, name: "POST", kind: "Client", attributes: Http(200, "auth.example.test")),
                Span("c", "a", 600, 300, name: "SELECT orders", kind: "Client", attributes: new() { ["db.system.name"] = "postgresql" }),
            ]);
            var byService = Of(r, "time")[0].Text;
            Assert.Equal("Self time by service: auth.example.test (no telemetry) 600 ms (60%), shop-web → database 300 ms (30%), shop-web 100 ms (10%).", byService);
            Assert.Equal(["b", "c", "a"], Of(r, "time")[1].Evidence.Select(e => e.Span));
        }

        [Theory]
        [InlineData(300, 100, true)]    // 3×, 200 ms over
        [InlineData(290, 100, false)]   // 2.9×
        [InlineData(105, 10, false)]    // 10.5×, but 95 ms over
        [InlineData(110, 10, true)]     // 100 ms over
        public void Slow_needs_three_times_usual_and_100_ms_over(double ms, double usual, bool slow)
        {
            var r = Analyze([Span("a", null, 0, ms, kind: "Server", name: "GET /x")], baselines: Route(("shop-web", "GET /x", usual)));
            Assert.Equal(slow, Of(r, "slow").Count == 1);
        }

        [Fact]
        public void Only_a_client_call_falls_back_to_its_all_routes_baseline_and_says_so()
        {
            var allRoutes = new Dictionary<(string, string), double> { [("shop-web", "POST")] = 50, [("shop-web", "Compute")] = 50 };
            var baselines = new FindingBaselines(new Dictionary<(string, string), double>(), allRoutes, null);
            var r = Analyze([
                Span("a", null, 0, 2000, kind: "Server"),
                Span("b", "a", 0, 400, name: "POST", kind: "Client", attributes: Http(200, "orders-api.example.test")),
                Span("c", "a", 400, 400, name: "Compute"),
            ], baselines: baselines);
            var slow = Assert.Single(Of(r, "slow"));
            Assert.Equal("b", slow.Evidence[0].Span);
            Assert.Contains("(all routes)", slow.Text);
        }

        [Theory]
        [InlineData(1000, true)]
        [InlineData(990, false)]
        public void A_gap_is_at_least_a_second_and_a_quarter_of_the_span(double gapMs, bool found)
        {
            // A 4 s span whose children cover all of it but the gap.
            var r = Analyze([Span("a", null, 0, 4000, kind: "Server"), Span("b", "a", 0, 3000 - gapMs), Span("c", "a", 3000, 1000)]);
            Assert.Equal(found, Of(r, "gap").Count == 1);
        }

        [Fact]
        public void A_log_inside_the_gap_breaks_it_and_one_at_its_edge_does_not_and_is_named()
        {
            // 1.8 s uncovered: a log at its middle leaves two 0.9 s intervals.
            FindingSpan[] spans = [Span("a", null, 0, 4000, kind: "Server"), Span("b", "a", 0, 1000), Span("c", "a", 2800, 1200)];
            Assert.Empty(Of(Analyze(spans, [Log(1900, "Information", "halfway")]), "gap"));
            var gap = Assert.Single(Of(Analyze(spans, [Log(1000, "Information", "Loading {Count} items", new() { ["Count"] = "3" }, spanId: "a")]), "gap"));
            Assert.StartsWith("1800 ms inside shop-web Server \"work\" with no spans or logs: work that isn't traced. The last log before it: Loading 3 items", gap.Text);
            Assert.Equal("a", gap.Evidence[0].Span);
            Assert.Equal(T0.AddMilliseconds(1000), gap.Evidence[1].Log!.Timestamp);
        }

        [Theory]
        [InlineData(-30_000, 300, true)]
        [InlineData(-61_000, 300, false)]   // first span more than 60 s before
        [InlineData(-30_000, 290, false)]   // under 3× usual
        public void A_cold_start_is_a_new_instance_and_a_slow_root(double firstSeenMs, double rootMs, bool found)
        {
            var baselines = Route(("shop-web", "GET /x", 100)) with { InstanceFirstSeen = T0.AddMilliseconds(firstSeenMs) };
            var r = Analyze([Span("a", null, 0, rootMs, name: "GET /x", kind: "Server", instance: "web-1")], baselines: baselines);
            Assert.Equal(found, Of(r, "cold-start").Count == 1);
            if (found) Assert.Contains("instance web-1", Of(r, "cold-start")[0].Text);
        }

        [Fact]
        public void An_untraced_host_is_opaque_when_it_failed_was_slow_or_took_a_quarter()
        {
            var r = Analyze([
                Span("a", null, 0, 1000, kind: "Server"),
                Span("b", "a", 0, 20, name: "POST", kind: "Client", attributes: Http(503, "iam.example.test", "https://iam.example.test/scopes?id=1")),
                Span("c", "a", 100, 300, name: "GET", kind: "Client", attributes: Http(200, "cdn.example.test")),
                Span("d", "a", 500, 50, name: "GET", kind: "Client", attributes: Http(200, "fast.example.test")),
            ]);
            Assert.Equal(["b", "c"], Of(r, "opaque").Select(f => f.Evidence[0].Span));
            Assert.All(Of(r, "opaque"), f => Assert.DoesNotContain("?id=", f.Text));
        }

        [Fact]
        public void The_error_origin_is_the_deepest_error_with_its_path_up()
        {
            var r = Analyze([
                Span("a", null, 0, 1000, kind: "Server", status: "Error", attributes: Http(500)),
                Span("b", "a", 100, 500, service: "orders-api", name: "Handle", status: "Error"),
                Span("c", "b", 150, 100, service: "orders-api", name: "POST", kind: "Client", attributes: Http(503, "iam.example.test")),
            ]);
            var origin = Assert.Single(Of(r, "error-origin"));
            Assert.Equal("c", origin.Evidence[0].Span);
            Assert.EndsWith("it propagated up: orders-api \"POST\" → orders-api \"Handle\" → shop-web \"work\".", origin.Text);
        }

        [Fact]
        public void A_client_4xx_is_a_failed_call_unless_its_status_is_error()
        {
            var r = Analyze([
                Span("a", null, 0, 1000, kind: "Server", attributes: Http(200)),
                Span("b", "a", 0, 10, name: "GET", kind: "Client", attributes: Http(404, "orders-api.example.test")),
                Span("c", "a", 20, 10, name: "POST", kind: "Client", status: "Error", attributes: Http(401, "orders-api.example.test")),
            ]);
            Assert.Equal(["b"], Of(r, "call-failed").Select(f => f.Evidence[0].Span));
            Assert.Equal(["c"], Of(r, "error-origin").Select(f => f.Evidence[0].Span));
        }

        [Fact]
        public void A_2xx_root_over_an_error_log_is_a_hidden_failure_and_over_a_warning_is_not()
        {
            FindingSpan[] spans = [Span("a", null, 0, 100, kind: "Server", attributes: Http(200))];
            Assert.Single(Of(Analyze(spans, [Log(10, "Error", "boom")]), "hidden-failure"));
            Assert.Empty(Of(Analyze(spans, [Log(10, "Warning", "careful")]), "hidden-failure"));
        }

        [Fact]
        public void Logs_give_findings_at_their_severity_render_their_template_and_stop_at_twenty()
        {
            FindingSpan[] spans = [Span("a", null, 0, 100, kind: "Server")];
            var r = Analyze(spans, [
                Log(1, "Warning", "Retrying {Count} times", new() { ["Count"] = "3" }),
                Log(2, "Information", "Access denied for {User}", new() { ["User"] = "bob" }),
                Log(3, "Information", "Executed DbCommand (2ms) failed"),
                Log(4, "Information", "All good"),
                Log(5, "Critical", "Down", new() { ["exception.type"] = "TimeoutException" }),
            ]);
            Assert.Equal([("error", "Critical log in shop-web: Down (exception TimeoutException)"), ("warning", "Warning log in shop-web: Retrying 3 times"),
                ("info", "Information log reporting a failure in shop-web: Access denied for bob")], Of(r, "log").Select(f => (f.Severity, f.Text)));

            var many = Analyze(spans, [.. Enumerable.Range(0, 25).Select(i => Log(i, "Error", $"failure {i}"))]);
            Assert.Equal(21, Of(many, "log").Count);
            Assert.Equal("And 5 more log finding(s).", Of(many, "log")[^1].Text);
        }

        [Fact]
        public void A_log_finding_keeps_at_most_300_characters()
        {
            var r = Analyze([Span("a", null, 0, 100, kind: "Server")], [Log(1, "Error", new string('x', 1000))]);
            Assert.Equal("Error log in shop-web: ".Length + 301, Of(r, "log")[0].Text.Length);
        }

        [Fact]
        public void Mask_markers_give_a_secret_finding_and_an_unmasked_token_is_masked_when_rendered()
        {
            FindingSpan[] spans = [Span("a", null, 0, 100, kind: "Server", attributes: new() { ["http.request.header.authorization"] = "Bearer ***" })];
            Assert.Single(Of(Analyze(spans), "secret"));
            var r = Analyze([Span("a", null, 0, 100, kind: "Server")], [Log(1, "Error", "Token {T}", new() { ["T"] = "Bearer abcdefgh12345678" })]);
            Assert.Contains("Token Bearer ***", Of(r, "log")[0].Text);
            Assert.DoesNotContain("abcdefgh", JsonSerializer.Serialize(r));
        }

        [Theory]
        [InlineData(false, false, "not-sampled", "info")]
        [InlineData(false, true, "spans-missing", "warning")]
        [InlineData(null, null, "spans-missing", "warning")]
        public void A_trace_with_only_logs_says_whether_it_was_sampled(bool? first, bool? second, string kind, string severity)
        {
            var r = Analyze([], [Log(0, "Information", "a", sampled: first, service: "orders-api"), Log(5, "Information", "b", sampled: second, service: "identity-api")]);
            var f = Assert.Single(r.Findings);
            Assert.Equal((kind, severity), (f.Kind, f.Severity));
            Assert.Equal(new TraceFindingsSummaryDto(null, null, null, null, null, null, 0, 0, 2), r.Summary);
        }

        [Fact]
        public void Telemetry_names_orphans_per_service_unfilled_templates_and_a_cut_trace()
        {
            var r = Analyze([Span("a", null, 0, 1000, kind: "Server"), Span("b", "never-exported", 100, 100, service: "orders-api")],
                [Log(1, "Information", "Hello {Name}")], spansCut: true);
            var texts = Of(r, "telemetry").Select(f => f.Text).ToList();
            Assert.Contains(texts, t => t.StartsWith("1 span(s) in orders-api point to a parent span that was never exported", StringComparison.Ordinal));
            Assert.Contains("1 log record(s) carry only a message template with some values missing.", texts);
            Assert.Contains(texts, t => t.StartsWith("The trace is larger than the findings read (spans were cut)", StringComparison.Ordinal));
        }

        [Fact]
        public void Findings_are_ordered_error_warning_info_and_evidence_serializes_as_span_or_log()
        {
            var r = Analyze([Span("a", null, 0, 1000, kind: "Server", attributes: Http(200))], [Log(1, "Warning", "w", spanId: "a"), Log(2, "Error", "e")]);
            var ranks = r.Findings.Select(f => f.Severity switch { "error" => 0, "warning" => 1, _ => 2 }).ToList();
            Assert.Equal(ranks.Order(), ranks);
            var json = JsonSerializer.SerializeToNode(r, JsonSerializerOptions.Web)!;
            var evidence = json["findings"]!.AsArray().SelectMany(f => f!["evidence"]!.AsArray()).Select(e => e!.AsObject()).ToList();
            Assert.Contains(evidence, e => e.Count == 1 && e["span"]?.GetValue<string>() == "a");
            Assert.Contains(evidence, e => e.Count == 1 && e["log"] is { } log && log["spanId"]?.GetValue<string>() == "a" && log["timestamp"] is not null);
        }

        // ─── fixtures (synthetic, .specs/trace-findings-fixtures) ───

        public static TheoryData<string> Fixtures => new("cold-start", "expired-session", "hidden-503", "not-sampled");

        [Theory]
        [MemberData(nameof(Fixtures))]
        public void Each_fixture_gives_its_expected_findings(string name)
        {
            var fixture = Fixture(name);
            AssertExpected(fixture, fixture["expect"]!.AsArray());
            if (name == "not-sampled")
            {
                var logs = fixture["logs"]!.AsArray();
                logs[1]!["sampled"] = true;
                AssertExpected(fixture, fixture["variants"]![0]!["expect"]!.AsArray());
                foreach (var l in logs) l!["sampled"] = null;
                AssertExpected(fixture, fixture["variants"]![1]!["expect"]!.AsArray());
            }
        }

        private static void AssertExpected(JsonNode fixture, JsonArray expect)
        {
            var found = Run(fixture).Findings.Select(f => (f.Kind, f.Severity)).ToHashSet();
            foreach (var e in expect) Assert.Contains((e!["kind"]!.GetValue<string>(), e["severity"]!.GetValue<string>()), found);
        }

        private static TraceFindingsDto Run(JsonNode fixture)
        {
            static Dictionary<string, string> Attrs(JsonNode? node) => node?.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>()) ?? [];
            var spans = fixture["spans"]!.AsArray().Select(s => new FindingSpan(s!["spanId"]!.GetValue<string>(), s["parentSpanId"]?.GetValue<string>(),
                s["service"]!.GetValue<string>(), s["name"]!.GetValue<string>(), s["kind"]!.GetValue<string>(), T0.AddMilliseconds(s["startMs"]!.GetValue<double>()),
                s["durationMs"]!.GetValue<double>(), s["status"]!.GetValue<string>(), null, Attrs(s["attributes"]), s["instanceId"]?.GetValue<string>())).ToList();
            var logs = fixture["logs"]!.AsArray().Select(l => new FindingLog(T0.AddMilliseconds(l!["atMs"]!.GetValue<double>()), l["spanId"]?.GetValue<string>(),
                l["service"]!.GetValue<string>(), l["severity"]!.GetValue<string>(), 0, l["template"]!.GetValue<string>(), Attrs(l["attributes"]),
                l["sampled"]?.GetValue<bool>())).ToList();
            var route = new Dictionary<(string, string), double>();
            foreach (var (key, value) in fixture["baseline"]!.AsObject())
            {
                var ms = value!.GetValue<double>();
                if (key == "root" && spans.FirstOrDefault(s => s.ParentSpanId is null) is { } root) route[(root.Service, root.Name)] = ms;
                else if (key.Split('|') is [var service, var spanName]) route[(service, spanName)] = ms;
            }
            DateTimeOffset? first = fixture["instanceFirstSeenMs"] is { } f ? T0.AddMilliseconds(f.GetValue<double>()) : null;
            return Api.Traces.TraceFindings.Analyze(fixture["traceId"]!.GetValue<string>(), spans, logs,
                new FindingBaselines(route, new Dictionary<(string, string), double>(), first));
        }

        [Fact]
        public async Task Baselines_are_skipped_not_failed_when_no_query_slot_is_free_Async()
        {
            // The one API slot is held by a query to a server that accepts and never answers; the baselines find no slot free.
            using var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            silent.Start();
            var source = new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions
            {
                ConnectionString = $"Host=127.0.0.1;Port={((System.Net.IPEndPoint)silent.LocalEndpoint).Port}",
                Api = new ClickHouseApiOptions { MaxConcurrent = 1, QueueTimeout = TimeSpan.Zero },
            }));
            PlatformCaller.Set("api:/telemetry/traces/{traceId}/findings");
            using var hold = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var holding = source.QueryAsync("SELECT 1", new TelemetryWindow("tenant", DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow, 1),
                r => 1, hold.Token);
            (await silent.AcceptTcpClientAsync(TestContext.Current.CancellationToken)).Dispose();

            var baselines = await TelemetryEndpoints.BaselinesAsync(source, "tenant", [Span("root", null, 0, 100)], TestContext.Current.CancellationToken);

            Assert.True(baselines.Skipped);
            hold.Cancel();
            await Assert.ThrowsAnyAsync<Exception>(() => holding);
        }

        private static JsonNode Fixture(string name, [CallerFilePath] string source = "")
            => JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "fixtures", name + ".json")))!;
    }
}
