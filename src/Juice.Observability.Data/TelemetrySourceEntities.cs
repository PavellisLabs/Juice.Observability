namespace Juice.Observability.Data
{
    /// <summary>
    /// <see cref="Otlp"/>: an app or Collector sending to the backend receiver. <see cref="Browser"/>: a browser app's RUM registration (app keys, no token).
    /// <see cref="RumGateway"/>: the RUM Gateway, whose tokens only the RUM receiver accepts (W-79).
    /// </summary>
    public enum TelemetrySourceKind { Otlp, Browser, RumGateway }

    /// <summary>A sender of telemetry (an app, a host Collector) with OTLP tokens of its own (ZT-1 G2, W-71). The Collector stamps its Id as <c>juice.source.id</c>.</summary>
    public sealed class TelemetrySource
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();
        public Guid TenantId { get; init; }
        public required string Name { get; init; }
        public TelemetrySourceKind Kind { get; init; }
        public required string CreatedBy { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
    }

    /// <summary>
    /// One OTLP token of a source. Only its SHA-256 is kept here; the plaintext is shown once, and lives only in the Collector's token file.
    /// Active while neither revoked nor past <see cref="ExpiresAt"/>; a source has at most two active, so a rotation overlaps.
    /// </summary>
    public sealed class SourceToken
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();
        public Guid TenantId { get; init; }
        public Guid SourceId { get; init; }
        public required string Hash { get; init; }
        public required string Last4 { get; init; }
        public required string CreatedBy { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset ExpiresAt { get; init; }
        /// <summary>When it stopped being accepted: revoked, or (by <c>system:expiry</c>) at its expiry.</summary>
        public DateTimeOffset? RevokedAt { get; set; }
        public string? RevokedBy { get; set; }
    }
}
