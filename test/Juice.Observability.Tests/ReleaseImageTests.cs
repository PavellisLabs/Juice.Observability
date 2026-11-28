using System.Text;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// The test-only plugin <c>sample.jobs</c> (test/Juice.Observability.TestPlugins) reaches a host only through test/Juice.Observability.E2EHost, built by
    /// deploy/local/e2e/Dockerfile.e2e. These tests keep it out of the release build: nothing under src/ or samples/ references a test project, the release
    /// Dockerfiles publish the Host alone from src/, and the release assemblies carry no trace of the plugin. They run on CI (no stack needed).
    /// </summary>
    public class ReleaseImageTests
    {
        private static readonly string[] TestProjects = ["Juice.Observability.TestPlugins", "Juice.Observability.E2EHost", "Juice.Observability.Tests"];

        private static string Repo()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) return dir.FullName;
            }
            throw new InvalidOperationException("repository root not found");
        }

        [Fact]
        public void No_shipped_project_references_a_test_project()
        {
            foreach (var root in new[] { "src", "samples" })
            {
                foreach (var project in Directory.EnumerateFiles(Path.Combine(Repo(), root), "*.csproj", SearchOption.AllDirectories))
                {
                    // References only: InternalsVisibleTo names the test assembly, which is fine (it is not a dependency).
                    var text = string.Join(Environment.NewLine, File.ReadAllLines(project).Where(l => l.Contains("Reference", StringComparison.OrdinalIgnoreCase) && !l.Contains("InternalsVisibleTo")));
                    foreach (var test in TestProjects)
                    {
                        Assert.DoesNotContain(test, text);
                    }
                    Assert.DoesNotContain("\\test\\", text.Replace('/', '\\'));
                }
            }
            // Directory.Build.props and Directory.Packages.props reach every project: neither may pull one in either.
            foreach (var props in new[] { "Directory.Build.props", "Directory.Packages.props" })
            {
                var text = File.ReadAllText(Path.Combine(Repo(), props));
                foreach (var test in TestProjects)
                {
                    Assert.DoesNotContain(test, text);
                }
            }
        }

        [Theory]
        [InlineData("Dockerfile", "src/Juice.Observability.Host")]
        [InlineData("Dockerfile.agent", "src/Juice.Observability.Agent")]
        public void The_release_dockerfiles_build_from_src_alone(string dockerfile, string published)
        {
            var text = File.ReadAllText(Path.Combine(Repo(), dockerfile));
            Assert.Contains($"dotnet publish {published}", text);
            Assert.DoesNotContain("test/", text.Replace("tests/", ""));
            foreach (var test in TestProjects)
            {
                Assert.DoesNotContain(test, text);
            }
            // Every COPY into the build stage comes from src/ (or the props and the NuGet config).
            var copies = text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("COPY ") && !l.Contains("--from=")).ToList();
            Assert.All(copies, c => Assert.True(c.StartsWith("COPY src/") || c.StartsWith("COPY Directory.") || c.StartsWith("COPY console/") || c.StartsWith("COPY . ") || c.Contains("nuget.config"), c));
        }

        [Fact]
        public void The_release_dockerignore_keeps_test_out_of_the_build_context()
        {
            var ignore = File.ReadAllLines(Path.Combine(Repo(), ".dockerignore")).Select(l => l.Trim());
            Assert.Contains("test/", ignore);
        }

        [Fact]
        public void The_e2e_image_is_its_own_dockerfile_and_publishes_the_e2e_host()
        {
            var e2e = File.ReadAllText(Path.Combine(Repo(), "deploy", "local", "e2e", "Dockerfile.e2e"));
            Assert.Contains("dotnet publish test/Juice.Observability.E2EHost", e2e);
            // The release Dockerfile stays what it was: no e2e stage that could become its default target.
            Assert.DoesNotContain("e2e", File.ReadAllText(Path.Combine(Repo(), "Dockerfile")), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void The_release_assemblies_carry_no_trace_of_the_test_plugin()
        {
            // The Host project's own output (a project reference of the tests) and the assemblies it ships with.
            foreach (var name in new[] { "Juice.Observability.Host", "Juice.Observability.Api", "Juice.Observability.Extensibility", "Juice.Observability.Agents" })
            {
                var path = Path.Combine(AppContext.BaseDirectory, name + ".dll");
                Assert.True(File.Exists(path), path);
                var bytes = File.ReadAllBytes(path);
                foreach (var needle in new[] { "SampleJobs", "sample.jobs", "TestPlugins" })
                {
                    Assert.False(Contains(bytes, Encoding.UTF8.GetBytes(needle)) || Contains(bytes, Encoding.Unicode.GetBytes(needle)), $"{name}.dll mentions {needle}");
                }
            }
        }

        private static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;
    }
}
