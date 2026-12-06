using System.Text.Json;
using System.Text.RegularExpressions;
using Juice.Observability.Api.Releases.Comparison;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Tests.Releases.Comparison
{
    /// <summary>Phase 2b B: the comparison measures and never judges (W-59). No unit test needs a stack.</summary>
    [Trait("Milestone", "P2b-B")]
    public sealed partial class ComparisonWordingTests
    {
        // Console note 5: the words the comparison never uses.
        // Stems, so caused, causes and causal all match; "safe" only as a word or safer/safety, and "good", "bad", "root" only as words.
        [GeneratedRegex(@"\b(caus|regress|recommend|significan|unhealth|healthy|verdict|risk|broke\b|broken|because of|due to|should roll back|safe(r|ty)?\b|good\b|bad\b|root\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex Forbidden();

        [GeneratedRegex("\"\"\"[\\s\\S]*?\"\"\"|\"(?:[^\"\\\\\\r\\n]|\\\\.)*\"", RegexOptions.CultureInvariant)]
        private static partial Regex Literal();

        private static string ComparisonSources()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                var path = Path.Combine(dir.FullName, "src", "Juice.Observability.Api", "Releases", "Comparison");
                if (Directory.Exists(path))
                {
                    return path;
                }
            }
            throw new DirectoryNotFoundException("The comparison sources are next to the tests in the repository.");
        }

        [Fact]
        public void No_forbidden_word_in_comparison_strings_or_problems()
        {
            var files = Directory.GetFiles(ComparisonSources(), "*.cs");
            Assert.NotEmpty(files);
            var found = files.SelectMany(f => Literal().Matches(File.ReadAllText(f)).Select(m => (File: Path.GetFileName(f), Text: m.Value)))
                .Where(l => Forbidden().IsMatch(l.Text)).ToList();
            Assert.Empty(found);
        }

        [Fact]
        public void The_filter_finds_a_word_in_a_literal()
        {
            foreach (var word in new[] { "this is a regression", "it causes", "Caused by", "a verdict", "risky", "significantly", "unhealthy", "is safer", "root", "it broke" })
            {
                Assert.Matches(Forbidden(), word);
            }
            foreach (var word in new[] { "because", "safeguard", "broker", "rooted" })
            {
                Assert.DoesNotMatch(Forbidden(), word);
            }
            Assert.Matches(Literal(), "var x = \"a bad one\";");
        }

        [Fact]
        public void Response_has_no_verdict_delta_or_significance_fields()
        {
            var at = DateTimeOffset.UnixEpoch;
            var measure = new ComparisonMeasure(1, 2, EvidenceRef.Of("release", Guid.Empty));
            var row = new ComparisonRow("errorRate", new ComparisonSubject("service", Guid.Empty, "orders"), "ratio", measure, measure, 500, "ready");
            var comparison = new ReleaseComparison(EvidenceRef.Of("release", Guid.Empty), "30m", "closed", at, "new-version", new ComparisonSpan(at, at), new ComparisonSpan(at, at), at,
                [new ComparisonOverlapDto("before", Guid.Empty, "1.0", at, at)], [row], false);

            using var json = JsonDocument.Parse(JsonSerializer.Serialize(comparison, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            var names = new SortedSet<string>(StringComparer.Ordinal);
            void Walk(JsonElement e)
            {
                if (e.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in e.EnumerateObject())
                    {
                        names.Add(p.Name);
                        Walk(p.Value);
                    }
                }
                else if (e.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in e.EnumerateArray())
                    {
                        Walk(item);
                    }
                }
            }
            Walk(json.RootElement);

            Assert.Equal(["after", "afterScope", "before", "completedAt", "dependenciesTruncated", "finalAt", "from", "halfAt", "id", "kind", "minimumSamples", "name", "overlaps", "ref",
                "release", "releaseId", "rows", "samples", "signal", "startedAt", "state", "subject", "to", "toVersion", "unit", "value", "window"], names);
        }
    }
}
