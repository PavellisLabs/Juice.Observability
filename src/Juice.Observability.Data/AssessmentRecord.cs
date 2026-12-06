using Juice.Observability.Extensibility;

namespace Juice.Observability.Data
{
    /// <summary>
    /// One producer's finding about one subject, keyed by <c>(tenant, producer, key)</c>. <see cref="Claims"/>, <see cref="Actions"/>, <see cref="Verification"/>
    /// and <see cref="Confirmed"/> are jsonb: the producer rewrites the first three, and only a person's confirmation changes <see cref="Confirmed"/>.
    /// <see cref="Version"/> counts every change of either, and is the ETag a confirmation must match.
    /// </summary>
    public sealed class AssessmentRecord
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();
        public Guid TenantId { get; init; }
        public required string Key { get; set; }
        public required string Producer { get; set; }
        public required string ProducerKind { get; set; }
        public required string ProducerVersion { get; set; }
        public EvidenceTarget Target { get; set; }
        public Guid SubjectId { get; set; }
        public DateTimeOffset At { get; set; }
        public required string Finding { get; set; }
        public string? Impact { get; set; }
        public required string ConfidenceLevel { get; set; }
        public required string ConfidenceBasis { get; set; }
        public required string Claims { get; set; }
        public required string Actions { get; set; }
        public required string Verification { get; set; }
        public string Confirmed { get; set; } = "[]";
        public int Version { get; set; } = 1;
        public DateTimeOffset RecordedAt { get; set; }
    }
}
