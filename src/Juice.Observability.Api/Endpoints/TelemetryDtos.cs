namespace Juice.Observability.Api.Endpoints
{
    public sealed record TraceSummaryDto(string TraceId, DateTimeOffset StartedAt, double DurationMs, string RootService,
        string RootOperation, string? Environment, string? RootInstance, string? RootHost, long SpanCount, long ErrorCount,
        IReadOnlyList<string> Services, string? RootPath = null, int? RootStatusCode = null);

    public sealed record SpanEventDto(string Name, DateTimeOffset At, IReadOnlyDictionary<string, string> Attributes);

    public sealed record SpanLinkDto(string TraceId, string SpanId);

    /// <summary>What a client, producer or consumer span reaches: a service (seen running the child span) or a resource.</summary>
    public sealed record SpanTargetDto(string Kind, Guid Id, string Name);

    public sealed record SpanDto(string SpanId, string? ParentSpanId, Guid? ServiceId, string Service, string? Environment, string? Instance,
        string? Host, string Name, string Kind, DateTimeOffset StartedAt, double DurationMs, string Status, string? StatusMessage,
        string? Scope, string? ScopeVersion, IReadOnlyDictionary<string, string> Attributes, IReadOnlyList<SpanEventDto> Events,
        IReadOnlyList<SpanLinkDto> Links, SpanTargetDto? Target, Guid? InstanceId = null);

    public sealed record TraceDto(string TraceId, IReadOnlyList<SpanDto> Spans, bool Truncated);

    /// <summary>A log line. <c>Sampled</c> (#312): false when its trace flags are set without the sampled bit, so the app's sampler dropped the
    /// request and it has no spans; null without a trace or flags (a source that doesn't carry them).</summary>
    public sealed record LogDto(DateTimeOffset Timestamp, string Severity, int SeverityNumber, string Service, string? Environment,
        string? Instance, string Body, bool BodyTruncated, string? TraceId, string? SpanId, IReadOnlyDictionary<string, string> Attributes,
        bool? Sampled = null);

    public sealed record OperationDto(string Name, string Kind, long Count, double RequestsPerSecond, double ErrorRate,
        double P50Ms, double P95Ms, double P99Ms, DateTimeOffset LastSeen, string Group);

    /// <summary>A reported metric. <c>Monotonic</c>, for a sum only: true for a counter, false for an up-down counter.</summary>
    public sealed record MetricInfoDto(string Name, string Type, string Unit, string Description, bool? Monotonic = null);

    public sealed record PointDto(DateTimeOffset At, double? Value);

    public sealed record SeriesDto(string Name, string Type, string Unit, string Aggregation, int StepSeconds, IReadOnlyList<PointDto> Points);

    public sealed record ServiceStatsPointDto(DateTimeOffset At, double RequestsPerSecond, double MessagesPerSecond, double ErrorRate, double? P95Ms);

    public sealed record ServiceStatsDto(int StepSeconds, IReadOnlyList<ServiceStatsPointDto> Points);

    /// <summary>One edge's traffic in a window.</summary>
    public sealed record DependencyStatsDto(Guid DependencyId, long Count, double ErrorRate, double? P95Ms = null);

    /// <summary>The traffic of the newest edges; <c>Truncated</c> means others were left out.</summary>
    public sealed record DependencyStatsPageDto(IReadOnlyList<DependencyStatsDto> Items, bool Truncated);

    public sealed record DependencyEvidenceDto(Guid DependencyId, string Relation, string Confidence, long Count, double ErrorRate,
        double? P95Ms, DateTimeOffset? LastSeen, IReadOnlyList<string> SlowestTraces, IReadOnlyList<string> ErrorTraces);

    public sealed record SearchHitDto(string Kind, string Id, string Title, string? TraceId);

    /// <summary>A bounded page of telemetry. Trace and log searches also give <c>NextCursor</c> when there is more.</summary>
    public sealed record TelemetryPage<T>(IReadOnlyList<T> Items, bool Truncated, string? NextCursor = null);
}
