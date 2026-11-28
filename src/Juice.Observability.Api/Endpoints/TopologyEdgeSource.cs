namespace Juice.Observability.Api.Endpoints
{
    /// <summary>
    /// Where the topology gets the edges plugins reported (integration core I2). Registered by the integrations module; with none registered, or no edge, the
    /// topology response is unchanged. The edges are returned apart from the trace edges and are always <c>declared</c>.
    /// </summary>
    internal interface ITopologyEdgeSource
    {
        /// <summary>Not stale, in the tenant, for the environment or with none, at most <paramref name="max"/>; <see cref="TopologySourceEdges.Truncated"/> when there were more, or the source stopped looking before it could tell.</summary>
        Task<TopologySourceEdges> EdgesAsync(Guid tenantId, Guid? environmentId, int max, CancellationToken ct);
    }

    internal sealed record TopologySourceEdges(IReadOnlyList<TopologySourceEdge> Edges, bool Truncated);

    internal sealed record TopologySourceEdge(Guid Id, Guid SourceServiceId, string Relation, Guid? TargetServiceId, Guid? TargetResourceId, Guid InstanceId, string Integration,
        string Evidence, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);
}
