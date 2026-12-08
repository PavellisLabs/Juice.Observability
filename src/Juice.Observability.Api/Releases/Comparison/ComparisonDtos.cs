using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Releases.Comparison
{
    /// <summary>
    /// The release comparison read: values, sample counts and evidence references only. It names no verdict, change, significance or cause, so a
    /// reader (or a later assessment) judges from the numbers and cites the references.
    /// </summary>
    public sealed record ReleaseComparison(EvidenceRef Release, string Window, string State, DateTimeOffset? HalfAt, string AfterScope, ComparisonSpan Before, ComparisonSpan? After,
        DateTimeOffset? FinalAt, IReadOnlyList<ComparisonOverlapDto> Overlaps, IReadOnlyList<ComparisonRow> Rows, bool DependenciesTruncated);

    /// <summary>[From, To), whole seconds UTC.</summary>
    public sealed record ComparisonSpan(DateTimeOffset From, DateTimeOffset To);

    public sealed record ComparisonOverlapDto(string Window, Guid ReleaseId, string ToVersion, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt);

    public sealed record ComparisonSubject(string Kind, Guid Id, string Name);

    /// <summary>One signal of one subject. A null measure has no spans in its window.</summary>
    public sealed record ComparisonRow(string Signal, ComparisonSubject Subject, string Unit, ComparisonMeasure? Before, ComparisonMeasure? After, int MinimumSamples, string State);

    public sealed record ComparisonMeasure(double Value, long Samples, EvidenceRef Ref);
}
