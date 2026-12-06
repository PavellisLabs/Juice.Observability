using System.Text.Json;
using Juice.Observability.Api;
using Juice.Observability.Api.Evidence;
using Juice.Observability.Api.Modules;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;

namespace Juice.Observability.Tests.EvidenceContributors
{
    /// <summary>Phase 3a A: evidence references (spelling, canonical form, what a contributor may send) and the contributors the core refuses. No database.</summary>
    [Trait("Milestone", "P3a-A")]
    public sealed class EvidenceRefTests
    {
        private static readonly Guid Subject = Guid.Parse("0193f0aa-0000-7000-8000-0000000000f1");
        private static readonly DateTimeOffset From = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

        private static string Window(string metric = "http.server.duration", string? subject = null, string from = "2026-12-06T10:00:00Z", string to = "2026-12-06T11:00:00Z", string step = "60")
            => string.Join('|', metric, subject ?? Subject.ToString("D"), from, to, step);

        [Theory]
        [InlineData("alert")]
        [InlineData("change")]
        [InlineData("incident")]
        [InlineData("health-transition")]
        [InlineData("release")]
        public void Guid_kinds_answer_the_canonical_id(string kind)
        {
            var upper = Subject.ToString("D").ToUpperInvariant();
            Assert.True(EvidenceRefs.TryCanonical(kind, upper, out var canonical));
            Assert.Equal(new EvidenceRef(kind, Subject.ToString("D")), canonical);
        }

        [Theory]
        [InlineData("ALERT", "0193f0aa-0000-7000-8000-0000000000f1")]
        [InlineData("alert", "0193f0aa00007000800000000000f1")]
        [InlineData("alert", "0193f0aa-0000-7000-8000-0000000000f1/")]
        [InlineData("alert", "0193f0aa-0000-7000-8000-0000000000f1\n")]
        [InlineData("alert", " 0193f0aa-0000-7000-8000-0000000000f1")]
        [InlineData("alert", "{0193f0aa-0000-7000-8000-0000000000f1}")]
        [InlineData("al\u0001ert", "0193f0aa-0000-7000-8000-0000000000f1")]
        [InlineData("alert", "0193f0aa-0000-7000-8000-0000000000f\u0001")]
        [InlineData("alert", "0193f0aa-0000-7000-8000-0000000000f\0")]
        [InlineData("al\0ert", "0193f0aa-0000-7000-8000-0000000000f1")]
        [InlineData("other", "0193f0aa-0000-7000-8000-0000000000f1")]
        [InlineData("", "")]
        public void Anything_but_the_canonical_spelling_is_no_reference(string kind, string id)
            => Assert.False(EvidenceRefs.TryCanonical(kind, id, out _));

        [Fact]
        public void Metric_window_round_trips_and_pipe_in_the_id_is_the_separator()
        {
            var made = EvidenceRef.MetricWindow("http.server.duration", Subject, From, From.AddHours(1), 60);
            Assert.Equal(Window(), made.Id);
            Assert.True(EvidenceRefs.TryCanonical("metric-window", made.Id, out var canonical));
            Assert.Equal(made, canonical);
        }

        [Fact]
        public void Same_window_twice_gives_equal_refs_in_any_offset()
        {
            var a = EvidenceRef.MetricWindow("m", Subject, From, From.AddHours(1), 60);
            var b = EvidenceRef.MetricWindow("m", Subject, From.ToOffset(TimeSpan.FromHours(7)), From.AddHours(1).ToOffset(TimeSpan.FromHours(-3)), 60);
            Assert.Equal(a, b);
            Assert.Equal(new HashSet<EvidenceRef> { a }, new HashSet<EvidenceRef> { b });
        }

        [Fact]
        public void Metric_name_with_slash_and_colon_and_the_length_bound()
        {
            Assert.True(EvidenceRefs.TryCanonical("metric-window", Window("db.client/operation:duration"), out _));
            Assert.True(EvidenceRefs.TryCanonical("metric-window", Window(new string('m', 254)), out _));
            Assert.True(EvidenceRefs.TryCanonical("metric-window", Window(new string('m', 255)), out _));
            Assert.False(EvidenceRefs.TryCanonical("metric-window", Window(new string('m', 256)), out _));
        }

        [Theory]
        [InlineData("from", "2026-12-06T10:00:00+00:00")]
        [InlineData("from", "2026-12-06T10:00:00.5Z")]
        [InlineData("from", "2026-12-06T10:00:00")]
        [InlineData("from", "2026-12-06 10:00:00Z")]
        [InlineData("to", "2026-12-06T10:00:00Z")]
        [InlineData("to", "2026-12-13T10:00:01Z")]
        [InlineData("step", "0")]
        [InlineData("step", "86401")]
        [InlineData("step", "060")]
        [InlineData("step", "+60")]
        [InlineData("step", "6\u0001")]
        [InlineData("metric", "a b")]
        [InlineData("metric", "1abc")]
        [InlineData("metric", "abc\n")]
        [InlineData("subject", "not-a-guid")]
        public void Metric_window_outside_the_canonical_form_is_no_reference(string field, string value)
        {
            var id = field switch
            {
                "from" => Window(from: value),
                "to" => Window(to: value),
                "step" => Window(step: value),
                "metric" => Window(metric: value),
                _ => Window(subject: value),
            };
            Assert.False(EvidenceRefs.TryCanonical("metric-window", id, out _));
        }

        [Fact]
        public void Metric_window_seven_days_is_the_longest()
        {
            Assert.True(EvidenceRefs.TryCanonical("metric-window", Window(to: "2026-12-13T10:00:00Z"), out _));
            Assert.False(EvidenceRefs.TryCanonical("metric-window", Window(to: "2026-12-06T10:00:00Z"), out _));
            Assert.Throws<ArgumentOutOfRangeException>(() => EvidenceRef.MetricWindow("m", Subject, From, From.AddDays(8), 60));
            Assert.Throws<ArgumentOutOfRangeException>(() => EvidenceRef.MetricWindow("m", Subject, From, From, 60));
            Assert.Throws<ArgumentOutOfRangeException>(() => EvidenceRef.MetricWindow("m", Subject, From, From.AddHours(1), 0));
        }

        [Fact]
        public void Version7_time_reads_the_millisecond_a_v7_id_was_made_and_nothing_for_other_ids()
        {
            var at = DateTimeOffset.UtcNow;
            var id = Guid.CreateVersion7(at);
            Assert.Equal(at.ToUnixTimeMilliseconds(), EvidenceResolver.Version7Time(id)!.Value.ToUnixTimeMilliseconds());
            Assert.Null(EvidenceResolver.Version7Time(Guid.NewGuid()));
            Assert.Null(EvidenceResolver.Version7Time(Guid.Empty));
        }

        [Fact]
        public void Module_ref_malformed_is_dropped_item_kept()
        {
            var good = EvidenceRef.Of("alert", Subject);
            var section = new EvidenceSection("T", [
                new EvidenceItem("good", null) { Ref = good },
                new EvidenceItem("upper", null) { Ref = new EvidenceRef("change", Subject.ToString("D").ToUpperInvariant()) },
                new EvidenceItem("bad kind", null) { Ref = new EvidenceRef("nothing", Subject.ToString("D")) },
                new EvidenceItem("bad id", null) { Ref = new EvidenceRef("alert", "not-a-guid") },
                new EvidenceItem("none", null),
            ]);

            var items = EvidenceSanitizer.Check(section, _ => false).Section!.Items;

            Assert.Equal(["good", "upper", "bad kind", "bad id", "none"], items.Select(i => i.Label));
            Assert.Equal([good, EvidenceRef.Of("change", Subject), null, null, null], items.Select(i => i.Ref));
        }

        [Fact]
        public void Item_ref_is_served_as_ref_with_kind_and_id_or_null()
        {
            var json = JsonSerializer.Serialize(new[] { new EvidenceItem("a", null) { Ref = EvidenceRef.Of("incident", Subject) }, new EvidenceItem("b", null) },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using var document = JsonDocument.Parse(json);
            var items = document.RootElement.EnumerateArray().ToList();
            Assert.Equal("incident", items[0].GetProperty("ref").GetProperty("kind").GetString());
            Assert.Equal(Subject.ToString("D"), items[0].GetProperty("ref").GetProperty("id").GetString());
            Assert.Equal(JsonValueKind.Null, items[1].GetProperty("ref").ValueKind);
        }

        [Fact]
        public void Evidence_item_keeps_its_2_0_constructor_and_equality_without_a_ref()
        {
            Assert.Equal(new EvidenceItem("a", "b", null, null, "info"), new EvidenceItem("a", "b", null, null, "info"));
            Assert.NotEqual(new EvidenceItem("a", "b"), new EvidenceItem("a", "b") { Ref = EvidenceRef.Of("alert", Subject) });
        }

        [Theory]
        [InlineData("evidence")]
        [InlineData("assessments")]
        [InlineData("releases")]
        [InlineData("baselines")]
        public void Reserved_segments_include_evidence_assessments_releases_baselines(string segment)
        {
            Assert.Contains(segment, CoreRouteSegments.All);
            Assert.NotNull(ModuleValidation.Name(segment));
        }

        [Fact]
        public void Contributor_targeting_incident_or_change_refuses_start()
        {
            Assert.Contains("no section route yet", Assert.Throws<ModuleCompositionException>(() => CoreHost.Build(b => b.AddObservabilityModule<IncidentModule>())).Message);
            Assert.Contains("no section route yet", Assert.Throws<ModuleCompositionException>(() => CoreHost.Build(b => b.AddObservabilityModule<ChangeModule>())).Message);
            // The targets a contributor may have still start.
            using var app = CoreHost.Build(b => b.AddObservabilityModule<ServiceModule>());
        }

        public abstract class Targeting(EvidenceTarget target) : IEvidenceContributor
        {
            public string Key => "no-route.x";

            public EvidenceTarget Target => target;

            public Task<EvidenceSection?> ContributeAsync(EvidenceContext context, CancellationToken ct) => Task.FromResult<EvidenceSection?>(null);
        }

        public sealed class OnIncident() : Targeting(EvidenceTarget.Incident);

        public sealed class OnChange() : Targeting(EvidenceTarget.Change);

        public sealed class OnService() : Targeting(EvidenceTarget.Service);

        public abstract class NoRouteModule : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new("no-route", "No route", "1.0.0", "[2.0.0,3.0.0)");

            public abstract void ConfigureServices(IModuleServicesBuilder module);
        }

        public sealed class IncidentModule : NoRouteModule
        {
            public override void ConfigureServices(IModuleServicesBuilder module) => module.AddEvidenceContributor<OnIncident>();
        }

        public sealed class ChangeModule : NoRouteModule
        {
            public override void ConfigureServices(IModuleServicesBuilder module) => module.AddEvidenceContributor<OnChange>();
        }

        public sealed class ServiceModule : NoRouteModule
        {
            public override void ConfigureServices(IModuleServicesBuilder module) => module.AddEvidenceContributor<OnService>();
        }
    }
}
