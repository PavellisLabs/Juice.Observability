namespace Juice.Observability.Extensibility;

/// <summary>
/// A rollout of one version to one environment: a consecutive run of Deployment or Version changes with the same service, environment and target version.
/// <paramref name="State"/> is <c>rolling</c>, <c>complete</c>, <c>rolled-back</c> or <c>stalled</c>.
/// </summary>
public sealed record Release(Guid Id, Guid ServiceId, string Environment, string? FromVersion, string ToVersion, DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt, int InstancesOnNew, int InstancesTotal, string State);

/// <summary>Read-only, tenant-scoped. Scoped.</summary>
public interface IReleases
{
    Task<IReadOnlyList<Release>> ListAsync(Guid tenantId, Guid? serviceId, string? environment, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);

    Task<Release?> GetAsync(Guid tenantId, Guid releaseId, CancellationToken ct);
}
