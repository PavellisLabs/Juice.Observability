namespace Juice.Observability.Api.Endpoints
{
    /// <summary>
    /// Where the topology gets the edges plugins reported (integration core I2). Registered by the integrations module; with none registered, or no edge, the
    /// topology response is unchanged. The edges are returned apart from the trace edges and are always <c>declared</c>.
    /// </summary>
    internal interface ITopologyEdgeSource
    {
        /// <summary>Not stale, in the tenant, for the environment or with none, at most <paramref name="max"/> (plus one, so the caller can tell it cut them).</summary>
        Task<IReadOnlyList<TopologySourceEdge>> EdgesAsync(Guid tenantId, Guid? environmentId, int max, CancellationToken ct);
    }

    internal sealed record TopologySourceEdge(Guid Id, Guid SourceServiceId, string Relation, Guid? TargetServiceId, Guid? TargetResourceId, Guid InstanceId, string Integration,
        string Evidence, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);
}
