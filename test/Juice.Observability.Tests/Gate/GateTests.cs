using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Juice.Observability.Tests.Gate
{
    /// <summary>
    /// The tooling of core 2.0 M6 (gate items 1, 5 and the core image, W-34): the pin and tag rules, the build with no secret, and the image's layers.
    /// The scripts themselves are under tools/gate (their own fixtures: tools/gate/selftest.sh); these tests hold the repository to them.
    /// </summary>
    public class GateTests
    {
        private static string Repo()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) return dir.FullName;
            }
            throw new InvalidOperationException("repository root not found");
        }

        private static (int Code, string Out, string Err) Run(string file, IEnumerable<string> args, string? workDir = null, Dictionary<string, string>? env = null, int timeoutSeconds = 120)
        {
            var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workDir ?? Repo() };
            foreach (var a in args) info.ArgumentList.Add(a);
            foreach (var (k, v) in env ?? []) info.Environment[k] = v;
            using var p = Process.Start(info)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutSeconds * 1000)) { p.Kill(true); throw new TimeoutException($"{file} did not finish"); }
            return (p.ExitCode, stdout.Result, stderr.Result);
        }

        // On Windows the PATH finds WSL's bash first, which sees none of the Windows tools: Git for Windows' is the one the scripts are written for.
        private static readonly string Bash = OperatingSystem.IsWindows() && File.Exists(WindowsBash) ? WindowsBash : "bash";
        private const string WindowsBash = @"C:\Program Files\Git\bin\bash.exe";

        private static bool Available(string tool)
        {
            try { return Run(tool, ["--version"], timeoutSeconds: 20).Code == 0; } catch { return false; }
        }

        private static void RequireTools(params string[] tools) => Assert.SkipUnless(tools.All(Available), $"needs {string.Join(", ", tools)} on the PATH");

        private static string Script(string name) => Path.Combine(Repo(), "tools", "gate", name).Replace('\\', '/');

        private static IReadOnlyList<string> Sources() => XDocument.Load(Path.Combine(Repo(), "nuget.config")).Descendants("packageSources").Descendants("add")
            .Select(a => (string?)a.Attribute("value") ?? "").ToList();

        private static IReadOnlyList<string> Pins() => XDocument.Load(Path.Combine(Repo(), "Directory.Packages.props")).Descendants()
            .Select(e => (string?)e.Attribute("Version")).Where(v => v is not null).Select(v => v!).ToList();

        // ─── Pins and sources ───

        [Fact]
        public void NugetConfig_has_only_nugetorg_source()
        {
            // The core builds from nuget.org alone (W-34; public-build in build.yml). A prerelease pin is one published to nuget.org too (a GitHub pre-release
            // of the package, as Juice.Notifications 0.5.0-alpha.1 for #439): the GitHub feed may come back only while a prerelease pin needs it.
            var extra = Sources().Where(s => !s.StartsWith("https://api.nuget.org/", StringComparison.OrdinalIgnoreCase)).ToList();
            var prerelease = Pins().Where(v => v.Contains('-')).ToList();
            Assert.Contains(Sources(), s => s.StartsWith("https://api.nuget.org/", StringComparison.OrdinalIgnoreCase));
            Assert.True(extra.Count == 0 || prerelease.Count > 0, $"nuget.config lists {string.Join(", ", extra)} but every pin is stable: remove the source");
            Assert.All(extra, s => Assert.StartsWith("https://nuget.pkg.github.com/PavellisLabs/", s));
        }

        [Fact]
        public void The_real_tree_is_refused_as_a_stable_tag_exactly_while_a_prerelease_is_pinned()
        {
            RequireTools("node");
            // The same files the script reads: every package.json under console/ (not the generated folders), any @juice-js/* range with a label.
            var skip = new[] { "node_modules", "dist", ".angular", "bin", "obj" };
            var npmPrerelease = Directory.EnumerateFiles(Path.Combine(Repo(), "console"), "package.json", SearchOption.AllDirectories)
                .Where(f => !f.Substring(Repo().Length).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(skip.Contains))
                .Any(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.EnumerateObject()
                    .Where(s => s.Name is "dependencies" or "peerDependencies" or "devDependencies" && s.Value.ValueKind == JsonValueKind.Object)
                    .SelectMany(s => s.Value.EnumerateObject())
                    .Any(d => d.Name.StartsWith("@juice-js/") && (d.Value.GetString() ?? "").Contains('-')));
            var nugetPrerelease = Pins().Any(v => v.Contains('-'));
            var stable = Run(Bash, [Script("check-stable-pins.sh"), "api-2.0.0", Repo()]);
            Assert.Equal(nugetPrerelease || npmPrerelease ? 1 : 0, stable.Code);
            // Each prerelease is named where it is pinned.
            if (npmPrerelease) Assert.Contains("@juice-js/", stable.Err);
            if (nugetPrerelease) Assert.Contains("Directory.Packages.props", stable.Err);
            Assert.Equal(0, Run(Bash, [Script("check-stable-pins.sh"), "api-2.0.0-rc.1", Repo()]).Code);
        }

        private static string Fixture(string propsVersion, string npmSpec = "1.0.0", string eol = "\n")
        {
            var dir = Directory.CreateTempSubdirectory("gate-pins-").FullName;
            File.WriteAllText(Path.Combine(dir, "Directory.Packages.props"),
                string.Join(eol, "<Project>", "  <ItemGroup>", $"    <PackageVersion Include=\"X\" Version=\"{propsVersion}\" />", "  </ItemGroup>", "</Project>"));
            Directory.CreateDirectory(Path.Combine(dir, "console"));
            File.WriteAllText(Path.Combine(dir, "console", "package.json"), JsonSerializer.Serialize(new { name = "c", dependencies = new Dictionary<string, string> { ["@juice-js/x"] = npmSpec } }));
            return dir;
        }

        [Theory]
        [InlineData("0.2.0-alpha.73", "1.0.0", "\n")]
        [InlineData("0.2.0-ALPHA.73", "1.0.0", "\n")]
        [InlineData("$(NotificationsVersion)", "1.0.0", "\n")]
        [InlineData("0.2.0-rc.1", "1.0.0", "\r\n")]
        [InlineData("1.0.0", "^0.2.0-alpha.75", "\n")]
        [InlineData("1.0.0", "~0.2.0-alpha.75", "\n")]
        [InlineData("1.0.0", "next", "\n")]
        [InlineData("1.*-*", "1.0.0", "\n")]
        [InlineData("1.0.*-alpha.*", "1.0.0", "\n")]
        public void Stable_tag_refuses_prerelease_pin(string propsVersion, string npmSpec, string eol)
        {
            RequireTools("node");
            var root = Fixture(propsVersion, npmSpec, eol);
            try
            {
                Assert.Equal(1, Run(Bash, [Script("check-stable-pins.sh"), "api-2.0.0", root]).Code);
                Assert.Equal(1, Run(Bash, [Script("check-stable-pins.sh"), "console-2.0.0", root]).Code);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void Prerelease_tag_allows_prerelease_pin()
        {
            RequireTools("node");
            var root = Fixture("0.2.0-alpha.73", "^0.2.0-alpha.75");
            try
            {
                Assert.Equal(0, Run(Bash, [Script("check-stable-pins.sh"), "api-2.0.0-rc.1", root]).Code);
                Assert.Equal(0, Run(Bash, [Script("check-stable-pins.sh"), "console-2.0.0-RC.1", root]).Code);
                Assert.Equal(2, Run(Bash, [Script("check-stable-pins.sh"), "v2.0.0", root]).Code);
            }
            finally { Directory.Delete(root, true); }
        }

        [Theory]
        [InlineData("2.0.0", "", "2.0.0 2.0 2 latest")]
        [InlineData("2.0.0-rc.1", "1.3.1", "2.0.0-rc.1")]
        [InlineData("2.0.1", "2.1.0 2.0.0", "2.0.1 2.0")]
        [InlineData("2.0.1", "2.0.5", "2.0.1")]
        [InlineData("1.4.0", "2.0.0 1.3.1", "1.4.0 1.4 1")]
        public void Image_tags_move_only_forwards(string version, string onGhcr, string expected)
        {
            RequireTools(Bash);
            var r = Run(Bash, [Script("image-tags.sh"), version, .. onGhcr.Length == 0 ? Array.Empty<string>() : [onGhcr]]);
            Assert.Equal(0, r.Code);
            Assert.Equal(expected, r.Out.Trim());
        }

        [Theory]
        [InlineData("API-2.0.0")]
        [InlineData("v2.0.0")]
        [InlineData("2.0.0+meta")]
        [InlineData("2.0.0 ")]
        [InlineData(" 2.0.0")]
        [InlineData("02.0.0")]
        [InlineData("2.0")]
        public void Image_tags_refuse_a_non_canonical_version(string version)
        {
            RequireTools("bash");
            Assert.Equal(2, Run(Bash, [Script("image-tags.sh"), version]).Code);
        }

        // ─── The Dockerfile and the image ───

        [Fact]
        public void The_Dockerfile_needs_no_secret()
        {
            var text = File.ReadAllText(Path.Combine(Repo(), "Dockerfile"));
            var mounts = text.Split('\n').SelectMany(l => l.Split("--mount=", StringSplitOptions.None).Skip(1)).Where(m => m.StartsWith("type=secret")).ToList();
            // Until the pin PR of O1 removes them, the credentials of the GitHub feed are optional mounts: a build without them is what public-build and the image job run.
            Assert.All(mounts, m => Assert.Contains("required=false", m));
            Assert.DoesNotContain("ARG GITHUB", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ENV GITHUB", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(@"(?m)^\s*(COPY|ADD)\b.*(\.env|secrets)", text);
        }

        [Fact]
        public void Image_builds_without_secrets()
        {
            LocalStack.RequireAvailable();
            RequireTools("docker", Bash);
            var ready = Run(Bash, [Script("check-public-build.sh"), Repo()]);
            Assert.SkipUnless(ready.Code == 0, "the core still pins prerelease packages from GitHub Packages (owner action O1): a build with no secret can't restore yet");
            var env = new Dictionary<string, string>();
            var r = Run("docker", ["build", "-t", "juice-observability:gate-nosecret", "."], env: env, timeoutSeconds: 1800);
            Assert.True(r.Code == 0, r.Err);
        }

        private static string? GateImage => Environment.GetEnvironmentVariable("JUICE_GATE_IMAGE");

        [Fact]
        public void Image_runs_as_non_root_and_ready()
        {
            // Needs docker and the image only; that it becomes ready on the e2e stack is proved by deploy/local/e2e/run-all.sh with API_IMAGE.
            RequireTools("docker");
            Assert.SkipUnless(!string.IsNullOrEmpty(GateImage), "JUICE_GATE_IMAGE names the image to inspect");
            var r = Run("docker", ["image", "inspect", GateImage!, "--format", "{{json .Config}}"]);
            Assert.Equal(0, r.Code);
            using var config = JsonDocument.Parse(r.Out);
            var user = config.RootElement.GetProperty("User").GetString();
            Assert.False(string.IsNullOrEmpty(user) || user is "0" or "root" || user.StartsWith("0:"), $"the image runs as '{user}'");
            Assert.True(config.RootElement.TryGetProperty("Healthcheck", out var health) && health.ToString().Contains("/health/ready"), "the image's healthcheck is /health/ready");
        }

        [Fact]
        public void Image_has_no_token_in_any_layer()
        {
            RequireTools("docker");
            Assert.SkipUnless(!string.IsNullOrEmpty(GateImage), "JUICE_GATE_IMAGE names the image to scan");
            var needles = new List<string> { "GITHUB_PACKAGE_TOKEN", "GITHUB_PACKAGE_USERNAME", "ClearTextPassword" };
            foreach (var name in new[] { "GITHUB_PACKAGE_TOKEN", "GITHUB_PACKAGE_USERNAME", "GIT_HUB_PAT", "NPM_TOKEN" })
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrEmpty(value) && value.Length >= 8) needles.Add(value);
            }
            var history = Run("docker", ["history", "--no-trunc", "--format", "{{.CreatedBy}}", GateImage!]);
            Assert.Equal(0, history.Code);
            Assert.All(needles, n => Assert.DoesNotContain(n, history.Out, StringComparison.Ordinal));

            var tar = Path.Combine(Path.GetTempPath(), $"gate-image-{Guid.NewGuid():N}.tar");
            try
            {
                Assert.Equal(0, Run("docker", ["save", "-o", tar, GateImage!], timeoutSeconds: 600).Code);
                var hits = new List<string>();
                using (var fs = File.OpenRead(tar)) Scan(fs, "image", needles, hits, 0);
                Assert.True(hits.Count == 0, "found in: " + string.Join("; ", hits));
            }
            finally { File.Delete(tar); }
        }

        /// <summary>Searches every file of a (possibly nested, possibly gzipped) tar for the needles; docker save holds each layer as a tar of its own.</summary>
        private static void Scan(Stream stream, string path, List<string> needles, List<string> hits, int depth)
        {
            using var reader = new TarReader(stream, leaveOpen: true);
            while (reader.GetNextEntry() is { } entry)
            {
                if (entry.DataStream is null || entry.Length > 400_000_000) continue;
                using var ms = new MemoryStream();
                entry.DataStream.CopyTo(ms);
                var bytes = ms.ToArray();
                var at = $"{path}/{entry.Name}";
                foreach (var n in needles)
                {
                    if (bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(n)) >= 0) hits.Add($"{at} has '{(n.Length > 12 ? n[..4] + "…" : n)}'");
                }
                if (depth < 2 && entry.Name.Contains("blobs/", StringComparison.Ordinal) || entry.Name.EndsWith("layer.tar", StringComparison.Ordinal))
                {
                    try
                    {
                        Stream inner = bytes is [0x1f, 0x8b, ..] ? new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress) : new MemoryStream(bytes);
                        Scan(inner, at, needles, hits, depth + 1);
                    }
                    catch (Exception e) when (e is InvalidDataException or IOException or FormatException) { /* a blob that is not a tar: the config or the manifest, searched above */ }
                }
            }
        }

        // ─── Gate 5: nothing that moved is in the core's assemblies ───

        [Fact]
        public void No_moved_types_in_core_assemblies()
        {
            var names = File.ReadAllLines(Path.Combine(Repo(), "test", "gate", "moved-names.txt")).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToHashSet();
            // A type the allow list names by its file ("<Type>.cs") stayed on purpose, with its reason there.
            var allowed = File.ReadAllLines(Path.Combine(Repo(), "test", "gate", "moved-residue-allow.txt")).Where(l => l.Length > 0 && !l.StartsWith('#'))
                .Select(l => l.Split(' ', '\t')[0].Split('/').Last()).Where(f => f.EndsWith(".cs")).Select(f => f[..^3]).ToHashSet();
            var found = new List<string>();
            foreach (var dll in Directory.EnumerateFiles(AppContext.BaseDirectory, "Juice.Observability.*.dll"))
            {
                var file = Path.GetFileNameWithoutExtension(dll);
                if (file.EndsWith(".Tests") || file.Contains("TestPlugins") || file.Contains("E2EHost")) continue;
                Type[] types;
                try { types = Assembly.LoadFrom(dll).GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t is not null).ToArray()!; }
                foreach (var t in types)
                {
                    var name = t.Name.Split('`')[0];
                    if (names.Contains(name) && !allowed.Contains(name)) found.Add($"{file}: {t.FullName}");
                }
            }
            Assert.True(found.Count == 0, "a moved type is in a core assembly: " + string.Join(", ", found));
        }

        [Fact]
        public void The_gate_lists_exist_and_the_baseline_is_not_trimmed()
        {
            var gate = Path.Combine(Repo(), "test", "gate");
            var baseline = File.ReadAllLines(Path.Combine(gate, "baseline-6c235c4p.txt"));
            Assert.True(baseline.Length >= 1300, $"the baseline has {baseline.Length} names: it is made once at 6c235c4^ and never trimmed");
            Assert.Contains("journey:platform", baseline);
            Assert.All(baseline, l => Assert.Matches(@"^(journey:[A-Za-z0-9._-]+|[A-Za-z_]\w*\.[A-Za-z_]\w*)$", l));
            Assert.True(File.Exists(Path.Combine(gate, "retired.txt")));
        }
    }
}
