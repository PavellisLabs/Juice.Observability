using System.Text.RegularExpressions;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// #296, W-89: every shipped Collector config whose receivers check a token counts the refusals (<c>level: detailed</c>), and a detailed config
    /// keeps the receivers' server metrics to the status code: semconv labels them from the request before auth, so without the views a flood of
    /// refused requests with varied Host headers grows the series without bound (106 to 2226 for 40 requests, measured on contrib 0.163.1).
    /// The pipeline histograms only detailed adds are dropped too (862 to 154 series on config.yaml).
    /// </summary>
    public class ShippedCollectorTelemetryTests
    {
        private static readonly string[] Views =
        [
            "- selector: { instrument_name: http.server.request.duration }",
            "stream: { aggregation: { explicit_bucket_histogram: { boundaries: [] } }, attribute_keys: { included: [http.response.status_code] } }",
            "- selector: { instrument_name: rpc.server.call.duration }",
            "stream: { aggregation: { explicit_bucket_histogram: { boundaries: [] } }, attribute_keys: { included: [rpc.response.status_code] } }",
            "- selector: { instrument_name: http.server.request.body.size }",
            "- selector: { instrument_name: http.server.response.body.size }",
            "- selector: { instrument_name: otelcol_processor_internal_duration }",
            "- selector: { instrument_name: otelcol_exporter_enqueue_size }",
            "- selector: { instrument_name: otelcol_exporter_enqueue_size_bytes }",
            "- selector: { instrument_name: otelcol_exporter_queue_batch_send_size }",
            "- selector: { instrument_name: otelcol_exporter_queue_batch_send_size_bytes }",
        ];

        private static string Repo()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) return dir.FullName;
            }
            throw new InvalidOperationException("repository root not found");
        }

        /// <summary>A top-level section's lines, or a section under <c>service:</c> when <paramref name="indent"/> is 2.</summary>
        private static List<string> Section(string[] lines, string name, int indent)
        {
            var start = Array.FindIndex(lines, l => l == new string(' ', indent) + name + ":");
            if (start < 0) return [];
            return [.. lines.Skip(start + 1).TakeWhile(l => l.Trim().Length == 0 || l.TrimStart().StartsWith('#') || l.Length - l.TrimStart().Length > indent)
                .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))];
        }

        [Fact]
        public void Collectors_that_check_tokens_count_the_refusals_with_request_free_labels()
        {
            var repo = Repo();
            var configs = new[] { "deploy", "quickstart" }.SelectMany(d => Directory.EnumerateFiles(Path.Combine(repo, d), "*.yaml", SearchOption.AllDirectories))
                .Select(f => (Path: Path.GetRelativePath(repo, f).Replace('\\', '/'), Lines: File.ReadAllLines(f)))
                .Where(c => c.Lines.Contains("receivers:") && c.Lines.Contains("service:")).ToList();
            var checking = configs.Where(c => Section(c.Lines, "receivers", 0).Any(l => l.StartsWith("authenticator:", StringComparison.Ordinal))).Select(c => c.Path).ToList();
            Assert.Equal(["deploy/local/collector/config.yaml", "deploy/local/collector/rum.yaml"], checking.Order(StringComparer.Ordinal));

            foreach (var (path, lines) in configs)
            {
                var telemetry = Section(lines, "telemetry", 2);
                var detailed = telemetry.Contains("level: detailed");
                Assert.True(detailed || !checking.Contains(path), $"{path}: its receivers check tokens, so its telemetry is level: detailed (#296)");
                if (!detailed) continue;
                foreach (var view in Views)
                {
                    Assert.True(telemetry.Contains(view), $"{path}: level: detailed needs the view line `{view}` (W-89)");
                }
                Assert.Equal(7, telemetry.Count(l => l == "stream: { aggregation: { drop: {} } }"));
                // No other view widens the labels again.
                Assert.Equal(2, telemetry.Count(l => Regex.IsMatch(l, "attribute_keys")));
            }
        }
    }
}
