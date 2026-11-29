using System.Diagnostics;

namespace Juice.Observability.Tests.Integrations.Ingest
{
    /// <summary>
    /// The first line of <c>secrets/integration-otlp-tokens</c> is accepted by the Collector as a credential, so it is a secret of the deployment: random, and an
    /// earlier version's fixed string is replaced (review of I3 C). Runs the script in a scratch folder; needs bash and openssl, not the stack.
    /// </summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class IntegrationPlaceholderTests
    {
        private const string OldFixed = "no-integration-token-has-been-issued (placeholder; scripts/integration-token.sh issue adds real ones)";

        private static string Repo()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) return dir.FullName;
            }
            throw new InvalidOperationException("repository root not found");
        }

        /// <summary>A scratch copy of deploy/local with the script, and the token file's lines (none: no file).</summary>
        private static string Scratch(string[]? lines)
        {
            var root = Path.Combine(Path.GetTempPath(), "juice-ph-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(root, "scripts"));
            Directory.CreateDirectory(Path.Combine(root, "secrets"));
            File.Copy(Path.Combine(Repo(), "deploy", "local", "scripts", "integration-token.sh"), Path.Combine(root, "scripts", "integration-token.sh"));
            if (lines is not null)
            {
                File.WriteAllText(Path.Combine(root, "secrets", "integration-otlp-tokens"), string.Join('\n', lines) + "\n");
            }
            return root;
        }

        private static void Init(string root)
        {
            var info = new ProcessStartInfo("bash") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("scripts/integration-token.sh");
            info.ArgumentList.Add("init");
            info.Environment["MSYS_NO_PATHCONV"] = "1";
            using var process = Process.Start(info)!;
            var error = process.StandardError.ReadToEndAsync();
            process.StandardOutput.ReadToEnd();
            Assert.True(process.WaitForExit(60_000));
            Assert.True(process.ExitCode == 0, error.Result);
        }

        private static string[] Lines(string root) => File.ReadAllLines(Path.Combine(root, "secrets", "integration-otlp-tokens"));

        [Fact]
        public void Placeholder_is_random_per_deployment_and_never_a_token()
        {
            var one = Scratch(null);
            var two = Scratch(null);

            Init(one);
            Init(two);

            var first = Lines(one)[0].Split(' ')[0];
            var second = Lines(two)[0].Split(' ')[0];
            Assert.Matches("^placeholder-[0-9a-f]{64}$", first);
            Assert.NotEqual(first, second);
            Assert.DoesNotContain("no-integration-token-has-been-issued", string.Join('\n', Lines(one)));

            // Repeating keeps it (a restart of the stack must not rotate what clients may know).
            Init(one);
            Assert.Equal(first, Lines(one)[0].Split(' ')[0]);
        }

        [Fact]
        public void Fixed_placeholder_of_an_earlier_version_is_replaced_and_issued_tokens_kept()
        {
            var token = $"jit_sample.jobs_{new string('a', 32)}_{new string('b', 64)} integration:sample.jobs:{new string('a', 32)}";
            var root = Scratch([OldFixed, token]);

            Init(root);

            var lines = Lines(root);
            Assert.Equal(2, lines.Length);
            Assert.Matches("^placeholder-[0-9a-f]{64} ", lines[0]);
            Assert.Equal(token, lines[1]);
            Assert.DoesNotContain(lines, l => l.StartsWith("no-integration-token-has-been-issued", StringComparison.Ordinal));
        }
    }
}
