namespace Juice.Observability.Data
{
    /// <summary>
    /// How far a baseline rule has sampled its telemetry (W-53). <see cref="SourceHash"/> is what the samples rest on; when the rule's differs, the
    /// worker drops the rule's samples and baselines and learns again from <see cref="LearningFrom"/>.
    /// </summary>
    public sealed class RuleBaselineCursor
    {
        public Guid TenantId { get; init; }
        public Guid RuleId { get; init; }
        public required string SourceHash { get; set; }
        public DateTimeOffset LearningFrom { get; set; }
        /// <summary>The end of the last window sampled.</summary>
        public DateTimeOffset SampledTo { get; set; }
    }

    /// <summary>One UTC day of a subject's 5-minute values for a baseline rule: 288 slots, NaN where there was no data.</summary>
    public sealed class RuleBaselineSample
    {
        public Guid TenantId { get; init; }
        public Guid RuleId { get; init; }
        public required string SubjectKey { get; init; }
        public DateOnly Day { get; init; }
        public required double[] Values { get; set; }
    }

    /// <summary>A subject's learned normal range in one bucket (-1: every hour; 0 to 167: the hour of the week, Monday 00:00 first).</summary>
    public sealed class RuleBaseline
    {
        public Guid TenantId { get; init; }
        public Guid RuleId { get; init; }
        public required string SubjectKey { get; init; }
        public short Bucket { get; init; }
        public double Centre { get; set; }
        public double Mad { get; set; }
        public int Count { get; set; }
        public int LearnedDays { get; set; }
        public DateTimeOffset ComputedAt { get; set; }
    }
}
