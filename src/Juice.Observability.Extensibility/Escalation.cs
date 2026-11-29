namespace Juice.Observability.Extensibility;

/// <summary>
/// Picks the escalation policy of a firing alert (core 2.0 M5, W-29). One per host: the module that took escalation over registers it with
/// <c>AddEscalationSelector</c> (in <c>Juice.Observability.Notifications</c>), a second is refused at composition. It returns only the policy's key: the core
/// checks that the notification pipeline has a policy of that key and sets the alert's <c>escalationPolicy</c> label itself; a key the pipeline lacks is logged and
/// the alert goes out with no label. A selector that throws is logged and treated as selecting nothing: an alert is never held back by it.
/// </summary>
public interface IAlertEscalationSelector
{
    Task<string?> SelectAsync(AlertEscalationContext alert, CancellationToken ct);
}

/// <summary>What the selector is told of the firing alert: <see cref="Severity"/> is <c>Info</c>, <c>Warning</c> or <c>Critical</c>; <see cref="Labels"/> are the labels the alert's notification carries.</summary>
public sealed record AlertEscalationContext(Guid AlertId, string RuleKey, string Severity, string? Environment, string SubjectKey, IReadOnlyDictionary<string, string> Labels);
