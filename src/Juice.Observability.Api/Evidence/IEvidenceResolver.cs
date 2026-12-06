using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Evidence;

internal enum EvidenceResolution { Found, NotFound, Gone }

/// <summary>Resolves references in one tenant. The answer never depends on another tenant's rows.</summary>
internal interface IEvidenceResolver
{
    Task<IReadOnlyDictionary<EvidenceRef, (EvidenceResolution State, EvidenceRecordDto? Record)>> ResolveAsync(Guid tenantId, IReadOnlyCollection<EvidenceRef> refs, CancellationToken ct);
}

public sealed record EvidenceRecordDto(string Kind, string Id, DateTimeOffset At, string Label, string? Value, EvidenceLink? Link);
