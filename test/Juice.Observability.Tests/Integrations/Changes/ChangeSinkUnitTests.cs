using Juice.Observability.Api.Integrations;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Tests.Integrations.Changes
{
    /// <summary>The change sink's own checks, with no database (I3, decision 4): the rules of <c>POST /changes</c>, capability, the per-run cap, duplicates and sealing.</summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class ChangeSinkUnitTests
    {
        private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

        private sealed class FixedClock(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
        }

        private static readonly IReadOnlySet<IntegrationCapability> WithEvents = new HashSet<IntegrationCapability> { IntegrationCapability.Events };

        private static RunSinks Make(IReadOnlySet<IntegrationCapability>? capabilities = null, IntegrationsOptions? options = null, Action<string, string>? on = null)
            => new("sample.jobs", capabilities ?? WithEvents, options ?? new IntegrationsOptions(), on, new FixedClock(Now));

        private static IntegrationChange Change(string key = "deploy-1", IntegrationChangeKind kind = IntegrationChangeKind.Deployment, string summary = "Deployed checkout 1.2",
            DateTimeOffset? at = null, CoreEntityRef? subject = null, string? environment = null, string? from = null, string? to = null, IReadOnlyDictionary<string, string>? attributes = null)
            => new(kind, key, summary, at ?? Now.AddMinutes(-1), subject, environment, from, to, attributes);

        [Fact]
        public void Change_sink_validation_key_summary_time_kind_subject()
        {
            var sinks = Make();
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change()));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(null!));

            // Key: required, the pattern of POST /changes, no trimming.
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: null!)));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: " k")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "a b")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "a\nb")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: new string('k', 129))));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: new string('k', 128))));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "A.b_c:d/e-1")));

            // Summary: required, control and bidirectional characters are refused, secrets are masked, long text is cut.
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "s1", summary: "")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "s2", summary: "   ")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "s3", summary: null!)));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "s4", summary: "a\nb")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "s5", summary: "a\0b")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "s6", summary: "abc‮def")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "s7", summary: "abc⁦def")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "s8", summary: "abc\ud800def")));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "s9", summary: new string('x', 900))));

            // Time: within 7 days back, at most 5 minutes ahead (the same edges as POST /changes).
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "t1", at: Now.AddDays(-7))));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "t2", at: Now.AddDays(-7).AddSeconds(-1))));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "t3", at: Now.AddMinutes(5))));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "t4", at: Now.AddMinutes(5).AddSeconds(1))));

            // Kind: a Version change needs ToVersion; an undefined kind is refused.
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "k1", kind: IntegrationChangeKind.Version)));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "k2", kind: IntegrationChangeKind.Version, to: "  ", from: "1.0")));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "k3", kind: IntegrationChangeKind.Version, to: "1.1")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "k4", kind: (IntegrationChangeKind)99)));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "k5", kind: IntegrationChangeKind.Configuration)));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "k6", kind: IntegrationChangeKind.Other)));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "k7", environment: "pr\u0007od")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "k8", from: "1.‮0")));

            // Subject: a Service or a Resource, or none; any other kind is Invalid.
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "j1", subject: CoreEntityRef.Service("shop", "checkout"))));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "j2", subject: CoreEntityRef.Resource(CoreResourceType.Database, "orders-db"))));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "j3", subject: CoreEntityRef.Environment("prod"))));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "j4", subject: CoreEntityRef.Application("shop"))));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "j5", subject: CoreEntityRef.ServiceInstance("shop", "checkout", "prod", "i-1"))));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "j6", subject: CoreEntityRef.Service("shop", ""))));

            // Attributes: allowlisted and masked like POST /changes; unknown keys are dropped, too many are refused.
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "a1", attributes: new Dictionary<string, string> { ["commit"] = "abc123", ["unknown"] = "x" })));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "a2", attributes: Enumerable.Range(0, 33).ToDictionary(i => $"k{i}", _ => "v"))));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "a3", attributes: new Dictionary<string, string> { ["commit"] = "a\nb" })));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "a4", attributes: new Dictionary<string, string> { ["commit"] = null! })));
        }

        [Fact]
        public void Change_sink_sanitizes_like_the_api_and_keeps_the_instances_own_text()
        {
            var sinks = Make();
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "m1", summary: "deploy with password=hunter2 now", environment: "Prod", from: " 1.0 ", to: "1.1",
                attributes: new Dictionary<string, string> { ["url"] = "https://user:pw@host/x", ["ticket"] = "OPS-1", ["other"] = "dropped" })));
            sinks.Seal();
            var change = Assert.Single(sinks.Batch().Changes);
            Assert.DoesNotContain("hunter2", change.Summary);
            Assert.Contains("[redacted]", change.Summary);
            Assert.Equal("prod", change.Environment);
            Assert.Equal("1.0", change.FromVersion);
            Assert.DoesNotContain("pw", change.Attributes["url"]);
            Assert.Equal("OPS-1", change.Attributes["ticket"]);
            Assert.False(change.Attributes.ContainsKey("other"));
            Assert.Equal(Data.ChangeKind.Deployment, change.Kind);
        }

        [Fact]
        public void Cutting_long_text_never_leaves_half_a_character()
        {
            // 499 plain characters and an emoji (two UTF-16 units): the cut at 500 would keep the emoji's first half.
            var summary = new string('a', 499) + "😀";
            var sinks = Make();
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(summary: summary, attributes: new Dictionary<string, string> { ["ticket"] = new string('t', 255) + "😀" })));
            sinks.Seal();
            var stored = Assert.Single(sinks.Batch().Changes);
            Assert.Equal(499, stored.Summary.Length);
            Assert.True(Api.Integrations.SinkChecks.Clean(stored.Summary), "the stored summary is well-formed");
            Assert.Equal(255, stored.Attributes["ticket"].Length);
            Assert.True(Api.Integrations.SinkChecks.Clean(stored.Attributes["ticket"]));
            // POST /changes uses the same function: its text is cut the same way.
            Assert.Equal(499, Api.Endpoints.ChangeSanitizer.Text(summary, Api.Endpoints.ChangeSanitizer.MaxSummary).Length);
            Assert.Equal(500, Api.Endpoints.ChangeSanitizer.Text(new string('a', 500) + "😀", Api.Endpoints.ChangeSanitizer.MaxSummary).Length);
        }

        [Fact]
        public void Same_key_with_another_subject_is_kept_as_a_fallback()
        {
            var sinks = Make();
            var shop = CoreEntityRef.Service("shop", "checkout");
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "k", summary: "first", subject: shop)));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "k", summary: "same subject", subject: shop)));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "k", summary: "no subject")));
            sinks.Seal();
            Assert.Equal(["first", "no subject"], sinks.Batch().Changes.Select(c => c.Summary));
        }

        [Fact]
        public void Fallback_candidates_are_capped_at_twice_the_per_run_cap_in_all()
        {
            var sinks = Make(options: new IntegrationsOptions { MaxChangesPerRun = 2 });
            // One key with five different subjects: the first and three fallbacks fit (4 entries = 2 x 2), the fifth is ignored.
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "a", summary: $"s{i}", subject: CoreEntityRef.Service("shop", $"svc{i}"))));
            }
            // The buffer is full: a new key is refused although only one key is held.
            Assert.Equal(SinkWrite.OverLimit, sinks.Changes.Record(Change(key: "b")));
            sinks.Seal();
            Assert.Equal(["s0", "s1", "s2", "s3"], sinks.Batch().Changes.Select(c => c.Summary));
        }

        [Fact]
        public void Change_sink_needs_events_capability()
        {
            var results = new List<string>();
            var sinks = Make(new HashSet<IntegrationCapability> { IntegrationCapability.Discovery, IntegrationCapability.Relationship }, on: (sink, result) => results.Add($"{sink}:{result}"));
            Assert.Equal(SinkWrite.NotDeclared, sinks.Changes.Record(Change()));
            // The write is refused whether or not it would be valid, and nothing is buffered.
            Assert.Equal(SinkWrite.NotDeclared, sinks.Changes.Record(Change(key: "")));
            sinks.Seal();
            Assert.Empty(sinks.Batch().Changes);
            Assert.Equal(["changes:not_declared", "changes:not_declared"], results);
            Assert.Equal(2, sinks.Refused.NotDeclared);
        }

        [Fact]
        public void Change_sink_per_run_cap_over_limit()
        {
            var results = new List<string>();
            var sinks = Make(options: new IntegrationsOptions { MaxChangesPerRun = 3 }, on: (sink, result) => results.Add($"{sink}:{result}"));
            Assert.Equal(500, new IntegrationsOptions().MaxChangesPerRun);
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: $"k{i}")));
            }
            Assert.Equal(SinkWrite.OverLimit, sinks.Changes.Record(Change(key: "k3")));
            // A key already held is still fine at the cap (it adds nothing); an invalid one is Invalid, not OverLimit.
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "k1")));
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(key: "bad key")));
            sinks.Seal();
            Assert.Equal(3, sinks.Batch().Changes.Count);
            Assert.Equal(1, sinks.Refused.OverLimit);
            Assert.Contains("changes:over_limit", results);
        }

        [Fact]
        public void Same_key_twice_in_run_keeps_first()
        {
            var sinks = Make();
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "same", summary: "first")));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "other", summary: "other")));
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change(key: "same", summary: "second")));
            sinks.Seal();
            var changes = sinks.Batch().Changes;
            Assert.Equal(["first", "other"], changes.Select(c => c.Summary));
        }

        [Fact]
        public void Sealed_change_sink_returns_closed()
        {
            var sinks = Make();
            Assert.Equal(SinkWrite.Accepted, sinks.Changes.Record(Change()));
            sinks.Seal();
            Assert.Equal(SinkWrite.Closed, sinks.Changes.Record(Change(key: "late")));
            Assert.Equal(SinkWrite.Closed, sinks.Changes.Record(null!));
            Assert.Single(sinks.Batch().Changes);
        }

        [Fact]
        public void Change_sink_reads_attributes_once_and_survives_a_throwing_dictionary()
        {
            var sinks = Make();
            Assert.Equal(SinkWrite.Invalid, sinks.Changes.Record(Change(attributes: new ThrowingAttributes())));
        }

        private sealed class ThrowingAttributes : IReadOnlyDictionary<string, string>
        {
            public string this[string key] => throw new InvalidOperationException();

            public IEnumerable<string> Keys => throw new InvalidOperationException();

            public IEnumerable<string> Values => throw new InvalidOperationException();

            public int Count => 1;

            public bool ContainsKey(string key) => throw new InvalidOperationException();

            public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => throw new InvalidOperationException();

            public bool TryGetValue(string key, out string value) => throw new InvalidOperationException();

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => throw new InvalidOperationException();
        }
    }
}
