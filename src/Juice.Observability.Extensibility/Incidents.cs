namespace Juice.Observability.Extensibility;

/// <summary>
/// Incident merges for a module that takes correlation over (core 2.0 M5, W-29): the one write a module makes to the core's incidents. Scoped; resolved only with
/// the module's name as the key (<c>[FromKeyedServices("correlation")]</c>), and only inside a request the module began with <see cref="IModuleMutations.Begin"/>,
/// whose caller is the incident's actor. There is no unkeyed form.
/// <para>
/// The merge runs under the same locks and limits as the Console's own (the alerts' membership advisory locks in key order, then the incident's row), and joins
/// the module's transaction: it opens one with <see cref="IModuleMutation.BeginTransactionAsync"/> first (<see cref="InvalidOperationException"/> without),
/// stages the incident and its events on the core's context, and leaves the commit to <see cref="IModuleMutation.SaveAsync"/>, with the module's own rows, the
/// audit and the idempotency record. A refusal writes nothing.
/// </para>
/// </summary>
public interface ICoreIncidents
{
    /// <summary>
    /// Puts two alerts of the platform tenant in one incident: the unresolved one either is already in (the other joins it), or a new open one (titled
    /// <paramref name="title"/>, or by the alerts when null or empty). <see cref="IncidentMerge.Refused"/> is <c>not_found</c> (an alert is unknown or another tenant's),
    /// <c>incident_resolved</c> (the incident was resolved meanwhile), <c>incident_full</c> (at most 100 alerts) or <c>in_incidents</c> (both are in unresolved incidents).
    /// </summary>
    Task<IncidentMerge> MergeAsync(Guid alertId, Guid otherId, string? title, CancellationToken ct);

    /// <summary>As above, with the text the incident's "alert added" event (or its opening) carries: <paramref name="note"/> up to 2,000 characters, masked as change summaries are.</summary>
    Task<IncidentMerge> MergeAsync(Guid alertId, Guid otherId, string? title, string? note, CancellationToken ct);
}

/// <summary>
/// The incident the pair is in after the merge, or why nothing was merged (<see cref="IncidentId"/> is null then): <see cref="Refused"/> is <c>not_found</c> (an
/// alert is unknown or another tenant's), <c>incident_resolved</c> (the incident was resolved meanwhile), <c>incident_full</c> (at most 100 alerts) or
/// <c>in_incidents</c> (both alerts are in unresolved incidents: move one by hand).
/// </summary>
public sealed record IncidentMerge(Guid? IncidentId, string? Refused);
