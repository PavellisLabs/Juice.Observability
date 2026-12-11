namespace Juice.Observability.Api.Endpoints
{
    /// <summary>A tenant the caller may read. CanOperate: the caller is an operator or admin (the Console shows the platform panel then; Phase 11 R8).</summary>
    public sealed record TenantDto(Guid Id, string Key, string DisplayName, bool CanOperate = false);

    public sealed record EnvironmentDto(Guid Id, string Key, string Type, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);

    /// <summary><see cref="Services"/> counts the services in use; <see cref="RetiredServices"/> those retired (Discovery:ServiceRetireAfter).</summary>
    public sealed record ApplicationDto(Guid Id, string Key, string DisplayName, int Services, DateTimeOffset FirstSeen, DateTimeOffset LastSeen,
        int RetiredServices = 0);

    /// <summary>
    /// <see cref="RetiredAt"/>: when discovery retired the service; null for one in use and for infrastructure. <see cref="SignalPacks"/>: the signal
    /// packs the service has been seen sending (docs/signal-packs.md); null for infrastructure.
    /// </summary>
    public sealed record ResourceSummaryDto(Guid Id, string Type, string Key, string DisplayName, DateTimeOffset FirstSeen, DateTimeOffset LastSeen,
        DateTimeOffset? RetiredAt = null, IReadOnlyList<string>? SignalPacks = null);

    public sealed record InstanceDto(Guid Id, string Environment, string InstanceKey, string KeySource, string? ServiceVersion,
        string State, Guid? HostResourceId, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, string? Health,
        bool Scraped = false, string? ScrapeTarget = null);

    public sealed record ResourceDetailDto(Guid Id, string Type, string Key, string DisplayName, DateTimeOffset FirstSeen,
        DateTimeOffset LastSeen, string? Namespace, string? Name, Guid? ApplicationId, IReadOnlyDictionary<string, string> Attributes,
        IReadOnlyList<InstanceDto> Instances, bool InstancesTruncated, IReadOnlyList<HealthDto> Health, IReadOnlyList<IntegrationLinkDto> Links,
        DateTimeOffset? RetiredAt = null, IReadOnlyList<string>? SignalPacks = null);

    /// <summary><see cref="Health"/> is the node's state in the requested environment (hosts have one state), or null.</summary>
    public sealed record TopologyNodeDto(Guid Id, string Type, string DisplayName, string? Health);

    public sealed record TopologyEdgeDto(Guid Id, Guid Source, Guid Target, string Relation, string Confidence, string EvidenceSource,
        long SpanCount, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);

    /// <summary>
    /// An edge an integration reported (never a trace edge, so never in <see cref="TopologyDto.Edges"/>). <see cref="Confidence"/> is always <c>declared</c>;
    /// <see cref="EvidenceSource"/> is <c>integration:&lt;instanceId:N&gt;</c>. <see cref="Integration"/> and <see cref="Evidence"/> are plugin text, capped when stored.
    /// </summary>
    public sealed record IntegrationEdgeDto(Guid Id, Guid Source, Guid Target, string Relation, string Confidence, string EvidenceSource, Guid InstanceId,
        string Integration, string Evidence, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);

    public sealed record IntegrationTopologyDto(IReadOnlyList<IntegrationEdgeDto> Edges, bool Truncated);

    /// <summary><see cref="Integration"/> is left out of the JSON when null (no plugin edges), so the response is the same as before the member existed.</summary>
    public sealed record TopologyDto(string? Environment, IReadOnlyList<TopologyNodeDto> Nodes, IReadOnlyList<TopologyEdgeDto> Edges, bool Truncated,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IntegrationTopologyDto? Integration = null);
}
