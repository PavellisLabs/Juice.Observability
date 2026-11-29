using System.Diagnostics;
using System.IO.Compression;

namespace Juice.Observability.Tests.Analyzers
{
    /// <summary>The analyzer is in the package a plugin consumes (review focus 5): packed under <c>analyzers/dotnet/cs</c>, with the props that make the opt-in property visible to it.</summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class AnalyzerPackageTests
    {
        private static string RepositoryRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx")))
                {
                    return dir.FullName;
                }
            }
            throw new InvalidOperationException("The repository root was not found above the test's folder.");
        }

        [Fact]
        public async Task Extensibility_nupkg_contains_analyzer()
        {
            var output = Path.Combine(Path.GetTempPath(), "juice-pack-" + Guid.NewGuid().ToString("N"));
            try
            {
                var start = new ProcessStartInfo("dotnet", $"pack src/Juice.Observability.Extensibility -c Release -o \"{output}\" --nologo -v q")
                {
                    WorkingDirectory = RepositoryRoot(), RedirectStandardOutput = true, RedirectStandardError = true,
                };
                using var process = Process.Start(start)!;
                var log = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
                var errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                await process.WaitForExitAsync(timeout.Token);
                Assert.True(process.ExitCode == 0, await log + await errors);

                var package = Assert.Single(Directory.GetFiles(output, "Juice.Observability.Extensibility.*.nupkg"), f => !f.EndsWith(".symbols.nupkg", StringComparison.Ordinal));
                using var zip = ZipFile.OpenRead(package);
                var entries = zip.Entries.Select(e => e.FullName).ToList();
                Assert.Contains("analyzers/dotnet/cs/Juice.Observability.Extensibility.Analyzers.dll", entries);
                Assert.Contains("build/Juice.Observability.Extensibility.props", entries);
                Assert.Contains(entries, e => e.StartsWith("lib/net10.0/Juice.Observability.Extensibility.dll", StringComparison.Ordinal));
                // The analyzer is a file of the package, never a package it depends on or a library a plugin compiles against.
                Assert.DoesNotContain(entries, e => e.StartsWith("lib/", StringComparison.Ordinal) && e.Contains("Analyzers", StringComparison.Ordinal));
                using var spec = new StreamReader(zip.Entries.Single(e => e.FullName.EndsWith(".nuspec", StringComparison.Ordinal)).Open());
                Assert.DoesNotContain("Extensibility.Analyzers", await spec.ReadToEndAsync(TestContext.Current.CancellationToken));
            }
            finally
            {
                if (Directory.Exists(output))
                {
                    Directory.Delete(output, recursive: true);
                }
            }
        }
    }
}
