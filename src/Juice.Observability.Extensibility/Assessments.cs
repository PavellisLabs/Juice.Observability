namespace Juice.Observability.Extensibility;

public enum ClaimKind { Observed, Statistical, Correlated, Hypothesis, Confirmed, Recommended }

public sealed record AssessmentClaim(ClaimKind Kind, string Text, IReadOnlyList<EvidenceRef> Evidence, double? Confidence, string? Gap);

/// <summary>
/// One finding about a subject, from one producer. <paramref name="ProducerKind"/> is <c>rule</c>, <c>statistical</c>, <c>correlation</c> or <c>ai</c>;
/// <paramref name="ConfidenceLevel"/> is <c>low</c>, <c>medium</c> or <c>high</c>. <see cref="EvidenceTarget.Incident"/> and <see cref="EvidenceTarget.Change"/> are valid targets.
/// </summary>
public sealed record Assessment(string Key, string Producer, string ProducerKind, string ProducerVersion,
    EvidenceTarget Target, Guid SubjectId, DateTimeOffset At, string Finding, string? Impact, string ConfidenceLevel,
    string ConfidenceBasis, IReadOnlyList<AssessmentClaim> Claims, IReadOnlyList<AssessmentClaim> Actions, IReadOnlyList<string> Verification);

public enum AssessmentWriteStatus { Stored, Refused }

/// <summary><paramref name="Reason"/> is a refusal code: <c>producer</c>, <c>subject</c>, <c>text</c>, <c>uncited</c>, <c>unresolvable-ref</c> or <c>claim-kind</c>.</summary>
public sealed record AssessmentWriteResult(AssessmentWriteStatus Status, string? Reason);

/// <summary>The writer of one registered producer type; the host binds it to the registering module, its producer name and kind. Scoped.</summary>
public interface IAssessmentWriter<TProducer> where TProducer : class
{
    Task<AssessmentWriteResult> WriteAsync(Guid tenantId, Assessment assessment, CancellationToken ct);
}

public static class AssessmentModuleExtensions
{
    public const int MaxProducersPerModule = 10;

    /// <summary>
    /// Registers <typeparamref name="TProducer"/>, a type of the module's own assembly, as a producer and makes <c>IAssessmentWriter&lt;TProducer&gt;</c> resolvable.
    /// <paramref name="name"/> is <c>^[a-z0-9][a-z0-9-]{0,29}$</c> and the producer is <c>&lt;module&gt;.&lt;name&gt;</c>; <paramref name="producerKind"/> is
    /// <c>rule</c>, <c>statistical</c>, <c>correlation</c> or <c>ai</c>, and <c>ai</c> only for an <c>ai-*</c> module. A breach refuses the start.
    /// </summary>
    public static IModuleServicesBuilder AddAssessmentProducer<TProducer>(this IModuleServicesBuilder b, string name, string producerKind) where TProducer : class
    {
        ArgumentNullException.ThrowIfNull(b);
        HostComposers.Find<IAssessmentComposer>(b).AddProducer<TProducer>(b, name, producerKind);
        return b;
    }
}

/// <summary>The host's side of <see cref="AssessmentModuleExtensions.AddAssessmentProducer{TProducer}"/>: internal, implemented and registered by the host.</summary>
internal interface IAssessmentComposer
{
    void AddProducer<TProducer>(IModuleServicesBuilder b, string name, string producerKind) where TProducer : class;
}
