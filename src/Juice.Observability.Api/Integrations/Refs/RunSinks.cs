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

        public bool IsEmpty => Refs.Count == 0 && Mappings.Count == 0 && Relationships.Count == 0;
    }

    /// <summary>
    /// The core's <see cref="ICollectionSinks"/> for one run (decision 1): a write is checked and buffered, never saved here. The run saves the buffer with its
    /// outcome, or drops it. Thread-safe. Sealed when the collection returns: later writes are <see cref="SinkWrite.Closed"/>.
    /// </summary>
    internal sealed class RunSinks : ICollectionSinks
    {
        // The first commit holds the seam only: the checks and the buffer follow in the next one, so for now every write is closed.
        private sealed class Shut : IExternalRefSink, IMappingSink, IRelationshipEvidenceSink
        {
            public SinkWrite Upsert(ExternalRefInput reference) => SinkWrite.Closed;

            public SinkWrite Map(string kind, string externalId, CoreEntityRef subject, MappingBasis basis, string evidence, double confidence = 1.0) => SinkWrite.Closed;

            public SinkWrite Report(CoreEntityRef source, IntegrationRelation relation, CoreEntityRef target, string evidence, string? environment = null) => SinkWrite.Closed;
        }

        private readonly Shut _shut = new();

        public IExternalRefSink ExternalRefs => _shut;

        public IMappingSink Mappings => _shut;

        public IRelationshipEvidenceSink Relationships => _shut;

        /// <summary>From now on every write is <see cref="SinkWrite.Closed"/>.</summary>
        public void Seal()
        {
        }

        public RefusedWrites Refused => default;

        /// <summary>The buffer as it is now (a copy). Call after <see cref="Seal"/>.</summary>
        public SinkBatch Batch() => SinkBatch.Empty;
    }
}
