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

        // Only RumGateway tokens reach the RUM receiver, which is why it may trust the Gateway's juice.source.id; and they never reach the backend's.
        [Fact]
        public void Rum_receiver_reads_only_the_gateway_token_file()
        {
            var rum = string.Join('\n', Lines("deploy", "local", "collector", "rum.yaml"));
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(rum, @"^\s+filename:", System.Text.RegularExpressions.RegexOptions.Multiline));
            Assert.Contains("filename: /etc/otelcol/source-tokens/rum-gateway-tokens", rum);
            Assert.DoesNotContain("rum-gateway-tokens", File.ReadAllText(Path.Combine(Repo(), "deploy", "local", "collector", "config.yaml")));
        }
    }
}
