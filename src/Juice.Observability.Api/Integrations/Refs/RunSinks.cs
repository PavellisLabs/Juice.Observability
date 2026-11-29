namespace Juice.Observability.Api.Integrations
{
    /// <summary>What a run's sinks refused, by reason: what turns a Succeeded run into a Partial one.</summary>
    internal readonly record struct RefusedWrites(int Invalid, int NotDeclared, int OverLimit)
    {
        public int Total => Invalid + NotDeclared + OverLimit;

        /// <summary>The core's own text (never the plugin's): <c>3 writes refused: invalid 2, over limit 1</c>; null when nothing was refused.</summary>
        public string? Detail
        {
            get
            {
                if (Total == 0)
                {
                    return null;
                }
                var parts = new List<string>();
                if (Invalid > 0)
                {
                    parts.Add($"invalid {Invalid}");
                }
                if (NotDeclared > 0)
                {
                    parts.Add($"not declared {NotDeclared}");
                }
                if (OverLimit > 0)
                {
                    parts.Add($"over limit {OverLimit}");
                }
                return $"{Total} writes refused: {string.Join(", ", parts)}";
            }
        }
    }

    internal sealed record BufferedRef(string Kind, string ExternalId, string DisplayName, IReadOnlyDictionary<string, string> Attributes);

    internal sealed record BufferedMapping(string Kind, string ExternalId, CoreEntityRef Subject, MappingBasis Basis, string Evidence, float Confidence);

    internal sealed record BufferedRelationship(CoreEntityRef Source, IntegrationRelation Relation, CoreEntityRef Target, string Evidence, string? Environment);

    /// <summary>What a run's sinks hold when the run ends: the writes that passed their checks, last write of a key winning.</summary>
    internal sealed record SinkBatch(IReadOnlyList<BufferedRef> Refs, IReadOnlyList<BufferedMapping> Mappings, IReadOnlyList<BufferedRelationship> Relationships)
    {
        public static SinkBatch Empty { get; } = new([], [], []);

        /// <summary>The changes (I3), in the order their keys were first reported; a key may have more than one candidate (the commit saves the first that resolves).</summary>
        public IReadOnlyList<BufferedChange> Changes { get; init; } = [];

        public bool IsEmpty => Refs.Count == 0 && Mappings.Count == 0 && Relationships.Count == 0 && Changes.Count == 0;
    }

    /// <summary>
    /// The core's <see cref="ICollectionSinks"/> for one run (decision 1): a write is checked and buffered, never saved here. The run saves the buffer with its
    /// outcome, or drops it. Thread-safe. Sealed when the collection returns: later writes are <see cref="SinkWrite.Closed"/>.
    /// </summary>
    internal sealed class RunSinks : ICollectionSinks
    {
        public const string RefsSink = "refs", MappingsSink = "mappings", RelationshipsSink = "relationships", ChangesSink = "changes";

        private readonly string _module;
        private readonly bool _canRef, _canMap, _canRelate, _canChange;
        private readonly IntegrationsOptions _options;
        private readonly TimeProvider _clock;
        private readonly Dictionary<string, List<BufferedChange>> _changes = new(StringComparer.Ordinal);
        private int _changeEntries;
        private readonly List<string> _changeOrder = [];
        private readonly Action<string, string>? _onWrite;
        private readonly object _gate = new();
        private readonly Dictionary<(string, string), BufferedRef> _refs = [];
        private readonly Dictionary<(string, string, CoreEntityRef, MappingBasis), BufferedMapping> _mappings = [];
        private readonly Dictionary<(CoreEntityRef, IntegrationRelation, CoreEntityRef, string?), BufferedRelationship> _relationships = [];
        private int _invalid, _notDeclared, _overLimit;
        private bool _sealed;

        /// <param name="pluginKey">The plugin's key: its module is the one its kinds must start with.</param>
        /// <param name="capabilities">What the plugin declared: they decide which sinks it may write to.</param>
        /// <param name="options">The per-run caps.</param>
        /// <param name="onWrite">Told the sink and the result of every write (the metric): <c>accepted</c>, <c>invalid</c>, <c>not_declared</c>, <c>over_limit</c>, <c>closed</c>.</param>
        /// <param name="clock">The time a change's <c>OccurredAt</c> is checked against (default: the system's).</param>
        public RunSinks(string pluginKey, IReadOnlySet<IntegrationCapability> capabilities, IntegrationsOptions options, Action<string, string>? onWrite = null, TimeProvider? clock = null)
        {
            _clock = clock ?? TimeProvider.System;
            _canChange = capabilities.Contains(IntegrationCapability.Events);
            Changes = new ChangeSink(this);
            var dot = pluginKey.IndexOf('.', StringComparison.Ordinal);
            _module = dot < 0 ? pluginKey : pluginKey[..dot];
            _canRef = capabilities.Contains(IntegrationCapability.Discovery) || capabilities.Contains(IntegrationCapability.Metadata);
            _canMap = capabilities.Contains(IntegrationCapability.Discovery) || capabilities.Contains(IntegrationCapability.Correlation);
            _canRelate = capabilities.Contains(IntegrationCapability.Relationship);
            _options = options;
            _onWrite = onWrite;
            ExternalRefs = new RefSink(this);
            Mappings = new MappingSink(this);
            Relationships = new RelationshipSink(this);
        }

        public IExternalRefSink ExternalRefs { get; }

        public IMappingSink Mappings { get; }

        public IRelationshipEvidenceSink Relationships { get; }

        public IChangeSink Changes { get; }

        /// <summary>From now on every write is <see cref="SinkWrite.Closed"/>.</summary>
        public void Seal()
        {
            lock (_gate)
            {
                _sealed = true;
            }
        }

        public RefusedWrites Refused
        {
            get
            {
                lock (_gate)
                {
                    return new(_invalid, _notDeclared, _overLimit);
                }
            }
        }

        /// <summary>The buffer as it is now (a copy). Call after <see cref="Seal"/>.</summary>
        public SinkBatch Batch()
        {
            lock (_gate)
            {
                return new SinkBatch([.. _refs.Values], [.. _mappings.Values], [.. _relationships.Values]) { Changes = [.. _changeOrder.SelectMany(k => _changes[k])] };
            }
        }

        private SinkWrite Write(string sink, bool capable, Func<bool> valid, Func<bool> room, Action add)
        {
            SinkWrite result;
            lock (_gate)
            {
                if (_sealed)
                {
                    result = SinkWrite.Closed;
                }
                else if (!capable)
                {
                    _notDeclared++;
                    result = SinkWrite.NotDeclared;
                }
                else if (!valid())
                {
                    _invalid++;
                    result = SinkWrite.Invalid;
                }
                else if (!room())
                {
                    _overLimit++;
                    result = SinkWrite.OverLimit;
                }
                else
                {
                    add();
                    result = SinkWrite.Accepted;
                }
            }
            _onWrite?.Invoke(sink, result switch
            {
                SinkWrite.Accepted => "accepted",
                SinkWrite.Invalid => "invalid",
                SinkWrite.NotDeclared => "not_declared",
                SinkWrite.OverLimit => "over_limit",
                _ => "closed",
            });
            return result;
        }

        private sealed class RefSink(RunSinks owner) : IExternalRefSink
        {
            public SinkWrite Upsert(ExternalRefInput reference)
            {
                var key = reference is null ? default : (reference.Kind, reference.ExternalId);
                // The plugin's dictionary is read once, inside the write's checks (after the sealed and capability ones): what is checked is what is stored. A
                // dictionary that throws while it is read is an Invalid write, counted like any other.
                var attributes = new Dictionary<string, string>();
                return owner.Write(RefsSink, owner._canRef,
                    () => reference is not null && Snapshot(reference.Attributes, out attributes) && SinkChecks.Kind(reference.Kind, owner._module) && SinkChecks.Text(reference.ExternalId) && SinkChecks.Text(reference.DisplayName)
                        && SinkChecks.Attributes(attributes),
                    () => owner._refs.ContainsKey(key) || owner._refs.Count < owner._options.MaxRefsPerRun,
                    () => owner._refs[key] = new BufferedRef(reference!.Kind, reference.ExternalId, reference.DisplayName, attributes));
            }

            private static bool Snapshot(IReadOnlyDictionary<string, string>? source, out Dictionary<string, string> copy)
            {
                try
                {
                    return SinkChecks.TrySnapshot(source, out copy);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    copy = [];
                    return false;
                }
            }
        }

        private sealed class MappingSink(RunSinks owner) : IMappingSink
        {
            public SinkWrite Map(string kind, string externalId, CoreEntityRef subject, MappingBasis basis, string evidence, double confidence = 1.0)
            {
                float stored = 1f;
                var key = (kind, externalId, subject, basis);
                return owner.Write(MappingsSink, owner._canMap,
                    () =>
                    {
                        if (!Enum.IsDefined(basis) || basis == MappingBasis.Declared || !SinkChecks.Kind(kind, owner._module) || !SinkChecks.Text(externalId)
                            || !SinkChecks.Entity(subject) || !SinkChecks.Text(evidence) || SinkChecks.Confidence(basis, confidence) is not { } c)
                        {
                            return false;
                        }
                        stored = c;
                        return true;
                    },
                    () => owner._mappings.ContainsKey(key) || owner._mappings.Count < owner._options.MaxMappingsPerRun,
                    () => owner._mappings[key] = new BufferedMapping(kind, externalId, subject, basis, evidence, stored));
            }
        }

        private sealed class ChangeSink(RunSinks owner) : IChangeSink
        {
            public SinkWrite Record(IntegrationChange change)
            {
                // The plugin's attributes are read once, inside the checks, so what is checked is what is stored (as for references).
                BufferedChange? buffered = null;
                return owner.Write(ChangesSink, owner._canChange,
                    () =>
                    {
                        if (change is null || !SafeSnapshot(change.Attributes, out var attributes))
                        {
                            return false;
                        }
                        buffered = ChangeChecks.Normalize(change, owner._clock.GetUtcNow(), attributes);
                        return buffered is not null;
                    },
                    // A key already in the buffer needs no room: the first change that can be saved wins, and which one that is is known only at the commit (a subject
                    // may not resolve), so a repeat with another subject is kept as a fallback, up to twice the cap in all; one with a subject already held can't
                    // resolve differently and is ignored (its write was accepted, and does nothing).
                    () => owner._changes.ContainsKey(buffered!.ExternalKey)
                        || (owner._changes.Count < owner._options.MaxChangesPerRun && owner._changeEntries < 2 * owner._options.MaxChangesPerRun),
                    () =>
                    {
                        if (!owner._changes.TryGetValue(buffered!.ExternalKey, out var candidates))
                        {
                            owner._changes[buffered.ExternalKey] = [buffered];
                            owner._changeOrder.Add(buffered.ExternalKey);
                            owner._changeEntries++;
                        }
                        else if (owner._changeEntries < 2 * owner._options.MaxChangesPerRun && candidates.TrueForAll(c => !Equals(c.Subject, buffered.Subject)))
                        {
                            candidates.Add(buffered);
                            owner._changeEntries++;
                        }
                    });
            }

            private static bool SafeSnapshot(IReadOnlyDictionary<string, string>? source, out IReadOnlyDictionary<string, string>? copy)
            {
                try
                {
                    var ok = SinkChecks.TrySnapshot(source, out var snapshot);
                    copy = snapshot;
                    return ok;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    copy = null;
                    return false;
                }
            }
        }

        private sealed class RelationshipSink(RunSinks owner) : IRelationshipEvidenceSink
        {
            public SinkWrite Report(CoreEntityRef source, IntegrationRelation relation, CoreEntityRef target, string evidence, string? environment = null)
            {
                var key = (source, relation, target, environment);
                return owner.Write(RelationshipsSink, owner._canRelate,
                    () => Enum.IsDefined(relation) && SinkChecks.Entity(source) && SinkChecks.Entity(target) && source.Kind == CoreEntityKind.Service
                        && target.Kind is CoreEntityKind.Service or CoreEntityKind.Resource && !source.Equals(target) && SinkChecks.Text(evidence)
                        && (environment is null || SinkChecks.Text(environment)),
                    () => owner._relationships.ContainsKey(key) || owner._relationships.Count < owner._options.MaxRelationshipsPerRun,
                    () => owner._relationships[key] = new BufferedRelationship(source, relation, target, evidence, environment));
            }
        }
    }
}
