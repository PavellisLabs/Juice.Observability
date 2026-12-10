using System.Text.RegularExpressions;

namespace Juice.Observability.RumGateway.Tests
{
    /// <summary>The RUM deploy files (W-83): the Gateway image, and the RUM Collector beside the backend one.</summary>
    public class DeployTests
    {
        private static string Repo()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) return dir.FullName;
            }
            throw new InvalidOperationException("repository root not found");
        }

        private static string[] Lines(params string[] path) =>
            File.ReadAllLines(Path.Combine([Repo(), .. path])).Select(l => l.TrimEnd()).ToArray();

        /// <summary>The lines of a top-level YAML entry's child (indented two spaces), up to the next line indented two spaces or less.</summary>
        private static string[] Block(string[] lines, string key)
        {
            var start = Array.IndexOf(lines, $"  {key}:");
            Assert.True(start >= 0, $"{key} not found");
            return lines.Skip(start).TakeWhile((l, i) => i == 0 || l.Length == 0 || l.StartsWith("   ")).Where(l => l.Length > 0).ToArray();
        }

        [Fact]
        public void Gateway_image_runs_as_non_root()
        {
            var dockerfile = Lines("src", "Juice.Observability.RumGateway", "Dockerfile");
            var final = dockerfile.Skip(Array.FindLastIndex(dockerfile, l => l.StartsWith("FROM "))).ToArray();
            Assert.Equal("USER $APP_UID", final.Last(l => l.StartsWith("USER ")));
        }

        [Fact]
        public void rum_yaml_redact_equals_config_yaml_redact()
        {
            var backend = Block(Lines("deploy", "local", "collector", "config.yaml"), "transform/redact");
            var rum = Block(Lines("deploy", "local", "collector", "rum.yaml"), "transform/redact");
            Assert.True(backend.Length > 10);
            Assert.Equal(backend, rum);
        }

        // The RUM Collector repeats the Gateway's masks (AC-53): each statement list in transform/redact_rum is exactly RumMasks.Patterns, in order.
        [Fact]
        public void redact_rum_masks_equal_gateway_masks()
        {
            var lines = Block(Lines("deploy", "local", "collector", "rum.yaml"), "transform/redact_rum");
            var lists = new Dictionary<string, List<(string, string)>>();
            var context = "";
            foreach (var line in lines)
            {
                if (Regex.Match(line, @"- context: (\w+)$") is { Success: true } c) context = c.Groups[1].Value;
                if (Regex.Match(line, @"- replace_pattern\((.+?), ""((?:[^""\\]|\\.)*)"", ""((?:[^""\\]|\\.)*)""\)$") is not { Success: true } m) continue;
                // OTTL string escapes, then the Collector's $$ for a literal $.
                static string Unescape(string s) => Regex.Replace(s, @"\\(.)", "$1").Replace("$$", "$");
                var key = $"{context} {m.Groups[1].Value}";
                if (!lists.TryGetValue(key, out var list)) lists[key] = list = [];
                list.Add((Unescape(m.Groups[2].Value), Unescape(m.Groups[3].Value)));
            }
            Assert.Equal(["log attributes[\"exception.message\"]", "log attributes[\"exception.stacktrace\"]", "log body",
                "span attributes[\"exception.message\"]", "span attributes[\"exception.stacktrace\"]"], lists.Keys.Order());
            Assert.All(lists.Values, list => Assert.Equal(RumMasks.Patterns, list));
            Assert.Equal(lines.Count(l => l.Contains("replace_pattern(")), lists.Values.Sum(l => l.Count));
        }

        // W-84: the Gateway reads its snapshot and token from a volume of its own, read-only, and never mounts the backend token volume.
        [Fact]
        public void Gateway_mounts_only_its_own_volume_read_only()
        {
            var compose = Lines("deploy", "local", "docker-compose.yml");
            var gateway = Block(compose, "rum-gateway");
            Assert.Contains("      - rum-gateway:/rum:ro", gateway);
            Assert.DoesNotContain(gateway, l => l.Contains("source-tokens") && !l.TrimStart().StartsWith('#'));
            Assert.Contains("      RumGateway__TokenFile: /rum/gateway-token", gateway);
            Assert.Contains("      RumGateway__SnapshotPath: /rum/snapshot.json", gateway);
            var api = Block(compose, "platform-api");
            Assert.Contains("      - rum-gateway:/rum", api);
            Assert.Contains("      Rum__SnapshotPath: /rum/snapshot.json", api);
            Assert.Contains("      Rum__GatewayTokenFile: /rum/gateway-token", api);
            Assert.Contains("      Rum__GatewayTokensFile: /rum-collector-tokens/rum-gateway-tokens", api);
            Assert.Contains("      - rum-collector-tokens:/rum-collector-tokens", api);
            // The RUM Collector faces Gateway-forwarded traffic: its own token volume, read-only, never the backend's.
            var collector = Block(compose, "rum-collector");
            Assert.Contains("      - rum-collector-tokens:/etc/otelcol/rum-tokens:ro", collector);
            Assert.DoesNotContain(collector, l => l.Contains("source-tokens") && !l.TrimStart().StartsWith('#'));
            // Health on the container's loopback only; ingest on HTTPS.
            var dockerfile = string.Join('\n', Lines("src", "Juice.Observability.RumGateway", "Dockerfile"));
            Assert.Contains("http://127.0.0.1:4331/healthz", dockerfile);
            Assert.Contains("Kestrel__Endpoints__Ingest__Url=https://0.0.0.0:4330", dockerfile);
            Assert.DoesNotContain("ASPNETCORE_HTTP_PORTS", dockerfile);
        }

        // Only RumGateway tokens reach the RUM receiver, which is why it may trust the Gateway's juice.source.id; and they never reach the backend's.
        [Fact]
        public void Rum_receiver_reads_only_the_gateway_token_file()
        {
            var rum = string.Join('\n', Lines("deploy", "local", "collector", "rum.yaml"));
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(rum, @"^\s+filename:", System.Text.RegularExpressions.RegexOptions.Multiline));
            Assert.Contains("filename: /etc/otelcol/rum-tokens/rum-gateway-tokens", rum);
            Assert.DoesNotContain("rum-gateway-tokens", File.ReadAllText(Path.Combine(Repo(), "deploy", "local", "collector", "config.yaml")));
        }
    }
}
