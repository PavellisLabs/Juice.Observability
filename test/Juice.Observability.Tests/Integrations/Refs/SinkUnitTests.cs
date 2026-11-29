using Juice.Observability.Api.Integrations;
using Juice.Observability.Api.Integrations.Health;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Tests.Integrations.Refs
{
    /// <summary>The sinks' own checks, with no database: syntax, capabilities, the per-run caps, sealing and thread safety (decisions 1, 3 and 4).</summary>
    [Trait("Milestone", "INT-I2")]
    public sealed class SinkUnitTests
    {
        private static readonly IReadOnlySet<IntegrationCapability> All = new HashSet<IntegrationCapability>
        {
            IntegrationCapability.Discovery, IntegrationCapability.Metadata, IntegrationCapability.Correlation, IntegrationCapability.Relationship,
        };

        private static RunSinks Make(IReadOnlySet<IntegrationCapability>? capabilities = null, IntegrationsOptions? options = null, Action<string, string>? on = null)
            => new("sample.jobs", capabilities ?? All, options ?? new IntegrationsOptions(), on);

        private static ExternalRefInput Ref(string id = "1", string kind = "sample.job", string name = "Nightly", IReadOnlyDictionary<string, string>? attributes = null)
            => new(kind, id, name, attributes);

        private static readonly CoreEntityRef Svc = CoreEntityRef.Service("shop", "checkout");

        [Fact]
        public void Sink_validation_kind_ids_text_attributes_confidence()
        {
            var sinks = Make();
            Assert.Equal(SinkWrite.Accepted, sinks.ExternalRefs.Upsert(Ref()));
            // The kind is the module's: <module>.<name>.
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(kind: "other.job")));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(kind: "sample.Job")));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(kind: "sample.")));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(kind: "sample." + new string('a', 32))));
            Assert.Equal(SinkWrite.Accepted, sinks.ExternalRefs.Upsert(Ref(kind: "sample." + new string('a', 31))));
            // Lengths.
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(id: "")));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(id: new string('x', 257))));
            Assert.Equal(SinkWrite.Accepted, sinks.ExternalRefs.Upsert(Ref(id: new string('x', 256))));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(name: "")));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(name: new string('x', 257))));
            // Control, bidi and broken surrogate characters.
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(name: "a\nb")));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(name: "a\0b")));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(name: "abc‮def")));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(name: "abc⁧def")));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(name: "abc\ud800def")));
            Assert.Equal(SinkWrite.Accepted, sinks.ExternalRefs.Upsert(Ref(id: "emoji", name: "ok 😀 <b>markup</b>")));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(null!));
            // Attributes: at most 32, key shape, value length, total size, no control characters.
            Assert.Equal(SinkWrite.Accepted, sinks.ExternalRefs.Upsert(Ref(id: "a1", attributes: Enumerable.Range(0, 32).ToDictionary(i => $"k{i}", _ => "v"))));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(id: "a2", attributes: Enumerable.Range(0, 33).ToDictionary(i => $"k{i}", _ => "v"))));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(id: "a3", attributes: new Dictionary<string, string> { ["Bad"] = "v" })));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(id: "a4", attributes: new Dictionary<string, string> { ["k"] = new string('v', 257) })));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(id: "a5", attributes: new Dictionary<string, string> { ["k"] = "v\u0007" })));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(id: "a6", attributes: new Dictionary<string, string> { [new string('k', 65)] = "v" })));
            // 32 values of 256 two-byte characters pass the count and the value cap but not the 4 KB total.
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(id: "a7", attributes: Enumerable.Range(0, 32).ToDictionary(i => $"k{i}", _ => new string('é', 256)))));

            // Mappings: evidence, subject and confidence.
            Assert.Equal(SinkWrite.Accepted, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Identifier, "same name"));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Identifier, ""));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Identifier, new string('e', 257)));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Identifier, "a‏b"));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("other.job", "1", Svc, MappingBasis.Identifier, "x"));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "", Svc, MappingBasis.Identifier, "x"));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", null!, MappingBasis.Identifier, "x"));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", CoreEntityRef.Service("shop", ""), MappingBasis.Identifier, "x"));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", Svc, (MappingBasis)99, "x"));
            Assert.Equal(SinkWrite.Accepted, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Inferred, "guess", 0.62));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Inferred, "guess", 0));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Inferred, "guess", 1));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Inferred, "guess", double.NaN));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Inferred, "guess", 0.001));
            // Another basis is 1.0 and refuses any other confidence.
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Rule, "rule", 0.5));
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Identifier, "id", 2));
            Assert.Equal(SinkWrite.Accepted, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Rule, "rule", 1.0));

            // Relationships: a Service source, a Service or Resource target.
            var db = CoreEntityRef.Resource(CoreResourceType.Database, "orders-db");
            Assert.Equal(SinkWrite.Accepted, sinks.Relationships.Report(Svc, IntegrationRelation.UsesDatabase, db, "connection string"));
            Assert.Equal(SinkWrite.Accepted, sinks.Relationships.Report(Svc, IntegrationRelation.Calls, CoreEntityRef.Service("shop", "pay"), "e", "prod"));
            Assert.Equal(SinkWrite.Invalid, sinks.Relationships.Report(db, IntegrationRelation.Calls, Svc, "e"));
            Assert.Equal(SinkWrite.Invalid, sinks.Relationships.Report(Svc, IntegrationRelation.Calls, CoreEntityRef.Environment("prod"), "e"));
            Assert.Equal(SinkWrite.Invalid, sinks.Relationships.Report(Svc, IntegrationRelation.Calls, Svc, "e"));
            Assert.Equal(SinkWrite.Invalid, sinks.Relationships.Report(Svc, (IntegrationRelation)42, db, "e"));
            Assert.Equal(SinkWrite.Invalid, sinks.Relationships.Report(Svc, IntegrationRelation.Calls, db, ""));
            Assert.Equal(SinkWrite.Invalid, sinks.Relationships.Report(Svc, IntegrationRelation.Calls, db, "e", "bad\nenv"));
            Assert.Equal(SinkWrite.Invalid, sinks.Relationships.Report(Svc, IntegrationRelation.Calls, db, "e", ""));
        }

        [Fact]
        public void Mapping_sink_refuses_declared()
        {
            var sinks = Make();
            Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Declared, "admin says so"));
            Assert.Empty(sinks.Batch().Mappings);
            Assert.Equal(1, sinks.Refused.Invalid);
        }

        [Fact]
        public void Capability_not_declared_refused()
        {
            var none = Make(new HashSet<IntegrationCapability> { IntegrationCapability.Health });
            Assert.Equal(SinkWrite.NotDeclared, none.ExternalRefs.Upsert(Ref()));
            Assert.Equal(SinkWrite.NotDeclared, none.Mappings.Map("sample.job", "1", Svc, MappingBasis.Identifier, "x"));
            Assert.Equal(SinkWrite.NotDeclared, none.Relationships.Report(Svc, IntegrationRelation.Calls, CoreEntityRef.Service("shop", "pay"), "x"));
            Assert.True(none.Batch().IsEmpty);
            Assert.Equal(3, none.Refused.NotDeclared);

            // Either of the two capabilities is enough for refs and for mappings.
            Assert.Equal(SinkWrite.Accepted, Make(new HashSet<IntegrationCapability> { IntegrationCapability.Discovery }).ExternalRefs.Upsert(Ref()));
            Assert.Equal(SinkWrite.Accepted, Make(new HashSet<IntegrationCapability> { IntegrationCapability.Metadata }).ExternalRefs.Upsert(Ref()));
            Assert.Equal(SinkWrite.NotDeclared, Make(new HashSet<IntegrationCapability> { IntegrationCapability.Correlation }).ExternalRefs.Upsert(Ref()));
            Assert.Equal(SinkWrite.Accepted, Make(new HashSet<IntegrationCapability> { IntegrationCapability.Correlation }).Mappings.Map("sample.job", "1", Svc, MappingBasis.Rule, "x"));
            Assert.Equal(SinkWrite.Accepted, Make(new HashSet<IntegrationCapability> { IntegrationCapability.Discovery }).Mappings.Map("sample.job", "1", Svc, MappingBasis.Rule, "x"));
            Assert.Equal(SinkWrite.NotDeclared, Make(new HashSet<IntegrationCapability> { IntegrationCapability.Metadata }).Mappings.Map("sample.job", "1", Svc, MappingBasis.Rule, "x"));
        }

        [Fact]
        public void Per_run_caps_over_limit()
        {
            var sinks = Make(options: new IntegrationsOptions { MaxRefsPerRun = 2, MaxMappingsPerRun = 2, MaxRelationshipsPerRun = 1 });
            Assert.Equal(SinkWrite.Accepted, sinks.ExternalRefs.Upsert(Ref("1")));
            Assert.Equal(SinkWrite.Accepted, sinks.ExternalRefs.Upsert(Ref("2")));
            Assert.Equal(SinkWrite.OverLimit, sinks.ExternalRefs.Upsert(Ref("3")));
            // The same key again is an update of the buffered one, not a new ref.
            Assert.Equal(SinkWrite.Accepted, sinks.ExternalRefs.Upsert(Ref("2", name: "Renamed")));
            Assert.Equal("Renamed", sinks.Batch().Refs.Single(r => r.ExternalId == "2").DisplayName);
            Assert.Equal(2, sinks.Batch().Refs.Count);

            Assert.Equal(SinkWrite.Accepted, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Rule, "x"));
            Assert.Equal(SinkWrite.Accepted, sinks.Mappings.Map("sample.job", "2", Svc, MappingBasis.Rule, "x"));
            Assert.Equal(SinkWrite.OverLimit, sinks.Mappings.Map("sample.job", "3", Svc, MappingBasis.Rule, "x"));
            Assert.Equal(SinkWrite.Accepted, sinks.Mappings.Map("sample.job", "2", Svc, MappingBasis.Rule, "y"));

            var db = CoreEntityRef.Resource(CoreResourceType.Database, "d");
            Assert.Equal(SinkWrite.Accepted, sinks.Relationships.Report(Svc, IntegrationRelation.UsesDatabase, db, "x"));
            Assert.Equal(SinkWrite.OverLimit, sinks.Relationships.Report(CoreEntityRef.Service("shop", "pay"), IntegrationRelation.UsesDatabase, db, "x"));
            Assert.Equal(new RefusedWrites(0, 0, 3), sinks.Refused);
        }

        [Fact]
        public void Sealed_after_collect_returns_closed()
        {
            var sinks = Make();
            Assert.Equal(SinkWrite.Accepted, sinks.ExternalRefs.Upsert(Ref()));
            sinks.Seal();
            Assert.Equal(SinkWrite.Closed, sinks.ExternalRefs.Upsert(Ref("2")));
            Assert.Equal(SinkWrite.Closed, sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Rule, "x"));
            Assert.Equal(SinkWrite.Closed, sinks.Relationships.Report(Svc, IntegrationRelation.Calls, CoreEntityRef.Service("a", "b"), "x"));
            Assert.Single(sinks.Batch().Refs);
            Assert.Equal(0, sinks.Refused.Total);
        }

        [Fact]
        public async Task Concurrent_sink_calls_thread_safe()
        {
            var sinks = Make(options: new IntegrationsOptions { MaxRefsPerRun = 1000 });
            var results = new System.Collections.Concurrent.ConcurrentBag<SinkWrite>();
            await Task.WhenAll(Enumerable.Range(0, 16).Select(t => Task.Run(() =>
            {
                for (var i = 0; i < 200; i++)
                {
                    results.Add(sinks.ExternalRefs.Upsert(Ref($"{t}-{i}")));
                }
            }, TestContext.Current.CancellationToken)));
            Assert.Equal(1000, results.Count(r => r == SinkWrite.Accepted));
            Assert.Equal(3200 - 1000, results.Count(r => r == SinkWrite.OverLimit));
            Assert.Equal(1000, sinks.Batch().Refs.Count);
            Assert.Equal(2200, sinks.Refused.OverLimit);
        }

        [Fact]
        public void Refused_writes_turn_succeeded_into_partial_with_core_detail()
        {
            var sinks = Make();
            sinks.ExternalRefs.Upsert(Ref(name: "bad\n"));
            sinks.ExternalRefs.Upsert(Ref(id: "2", name: "bad\n"));
            Assert.Equal("2 writes refused: invalid 2", sinks.Refused.Detail);

            var plugin = new CollectionOutcome(CollectionResult.Succeeded, Detail: "secret plugin text");
            var turned = IntegrationOutcomes.WithRefusals(plugin, sinks.Refused);
            Assert.Equal(CollectionResult.Partial, turned.Result);
            Assert.Equal("2 writes refused: invalid 2", turned.Detail);

            // Nothing refused, a Failed outcome, and a Partial one are left as they are.
            Assert.Same(plugin, IntegrationOutcomes.WithRefusals(plugin, default));
            var failed = new CollectionOutcome(CollectionResult.Failed, IntegrationFailure.Remote, "x");
            Assert.Same(failed, IntegrationOutcomes.WithRefusals(failed, sinks.Refused));
            var partial = new CollectionOutcome(CollectionResult.Partial, Detail: "x");
            Assert.Same(partial, IntegrationOutcomes.WithRefusals(partial, sinks.Refused));
            Assert.Equal("5 writes refused: invalid 2, not declared 1, over limit 2", new RefusedWrites(2, 1, 2).Detail);
        }

        /// <summary>A dictionary that is clean the first time it is enumerated and holds markup and a control character after that.</summary>
        private sealed class ChangingAttributes : IReadOnlyDictionary<string, string>
        {
            public int Enumerations;

            private IEnumerable<KeyValuePair<string, string>> Current()
                => Enumerations++ == 0 ? [new("owner", "team")] : [new("owner", "bad\nvalue"), new("Bad Key", "x")];

            public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => Current().GetEnumerator();

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

            public int Count => 1;

            public IEnumerable<string> Keys => Current().Select(p => p.Key);

            public IEnumerable<string> Values => Current().Select(p => p.Value);

            public string this[string key] => Current().First(p => p.Key == key).Value;

            public bool ContainsKey(string key) => Current().Any(p => p.Key == key);

            public bool TryGetValue(string key, out string value)
            {
                value = Current().FirstOrDefault(p => p.Key == key).Value;
                return value is not null;
            }
        }

        [Fact]
        public void Attributes_are_read_once_what_is_checked_is_what_is_stored()
        {
            var sinks = Make();
            var attributes = new ChangingAttributes();
            Assert.Equal(SinkWrite.Accepted, sinks.ExternalRefs.Upsert(Ref(attributes: attributes)));
            sinks.Seal();
            var stored = Assert.Single(sinks.Batch().Refs).Attributes;
            Assert.Equal(new Dictionary<string, string> { ["owner"] = "team" }, stored);
            Assert.Equal(1, attributes.Enumerations);
        }

        [Fact]
        public void Attributes_that_throw_are_an_invalid_write_counted_and_not_read_when_closed_or_not_declared()
        {
            var seen = new List<(string, string)>();
            var hostile = new ThrowingAttributes();
            var sinks = Make(on: (sink, result) => seen.Add((sink, result)));
            Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(Ref(attributes: hostile)));
            Assert.Empty(Assert.IsType<SinkBatch>(sinks.Batch()).Refs);

            // Not capable: refused before the plugin's dictionary is touched.
            var incapable = new ThrowingAttributes();
            var none = Make(new HashSet<IntegrationCapability>(), on: (sink, result) => seen.Add((sink, result)));
            Assert.Equal(SinkWrite.NotDeclared, none.ExternalRefs.Upsert(Ref(attributes: incapable)));
            Assert.Equal(0, incapable.Reads);

            // Sealed: the same.
            var late = new ThrowingAttributes();
            sinks.Seal();
            Assert.Equal(SinkWrite.Closed, sinks.ExternalRefs.Upsert(Ref(attributes: late)));
            Assert.Equal(0, late.Reads);
            Assert.Equal([("refs", "invalid"), ("refs", "not_declared"), ("refs", "closed")], seen);
        }

        private sealed class ThrowingAttributes : IReadOnlyDictionary<string, string>
        {
            public int Reads;

            public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
            {
                Reads++;
                throw new InvalidOperationException("plugin dictionary failed");
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

            public int Count => 1;

            public IEnumerable<string> Keys => throw new InvalidOperationException();

            public IEnumerable<string> Values => throw new InvalidOperationException();

            public string this[string key] => throw new InvalidOperationException();

            public bool ContainsKey(string key) => throw new InvalidOperationException();

            public bool TryGetValue(string key, out string value) => throw new InvalidOperationException();
        }

        [Fact]
        public void Writes_are_counted_by_sink_and_result()
        {
            var seen = new List<(string, string)>();
            var sinks = Make(on: (sink, result) => seen.Add((sink, result)));
            sinks.ExternalRefs.Upsert(Ref());
            sinks.ExternalRefs.Upsert(Ref(id: ""));
            sinks.Mappings.Map("sample.job", "1", Svc, MappingBasis.Declared, "x");
            sinks.Seal();
            sinks.Relationships.Report(Svc, IntegrationRelation.Calls, CoreEntityRef.Service("a", "b"), "x");
            Assert.Equal([("refs", "accepted"), ("refs", "invalid"), ("mappings", "invalid"), ("relationships", "closed")], seen);
        }
    }
}
