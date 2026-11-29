using Microsoft.AspNetCore.Http;

namespace Juice.Observability.Extensibility;

/// <summary>
/// The records a module writes in the core's name when no request is behind them (a provisioner or a leased worker, core 2.0 M4, W-28): audit records and
/// change events of the platform tenant, actor <c>platform</c>. Scoped. They join the transaction of the module's own contexts, as <see cref="IModuleMutation"/>
/// does for a request: <see cref="SaveAsync"/> saves the module's contexts of the scope and the core's records together, or none.
/// <para>
/// Resolved only with the module's name as the key (<c>[FromKeyedServices("slos")]</c>); the operation is checked against that module, and its change events carry
/// the attribute <c>module</c>. There is no unkeyed form.
/// </para>
/// </summary>
public interface IModuleSystemWrites
{
    /// <summary>
    /// An audit record of the platform tenant, outcome succeeded. <paramref name="operation"/> is <c>&lt;module&gt;.&lt;x&gt;</c> (<see cref="InvalidOperationException"/>
    /// otherwise) and <paramref name="targetType"/> a short lower case name.
    /// </summary>
    void Audit(string operation, string targetType, string? targetId, IReadOnlyDictionary<string, string>? metadata = null);

    /// <summary>
    /// <see cref="Audit(string, string, string?, IReadOnlyDictionary{string, string}?)"/> with the outcome the core's own audit carries (<see cref="ModuleAuditOutcome.Denied"/> for a refusal,
    /// <see cref="ModuleAuditOutcome.Failed"/>), so a refusal isn't recorded as a success under another operation name. Actor <c>platform</c>. Added after 2.0.0-alpha.306, with a default body
    /// that throws <see cref="NotSupportedException"/> for anything else that implements the interface.
    /// </summary>
    void Audit(ModuleAuditOutcome outcome, string operation, string targetType, string? targetId, IReadOnlyDictionary<string, string>? metadata = null)
        => throw new NotSupportedException("This IModuleSystemWrites does not write an audit outcome.");

    /// <summary>A Configuration change event of the platform tenant, from the platform as its source.</summary>
    void Change(string summary, IReadOnlyDictionary<string, string> attributes);

    /// <summary>
    /// Saves the module contexts of the scope and the core's records, in one transaction: the one open on the scope (a transaction begun by
    /// <see cref="IManagedAlertRules.EnsureAsync"/>, which this commits), or one begun here. A failure rolls everything back. A transaction opened by something
    /// else (a request's mutation) is joined, and its owner commits it.
    /// </summary>
    Task SaveAsync(CancellationToken ct);

    /// <summary>
    /// The writer that records as the verified human who made <paramref name="http"/> (core 2.0 M5, W-29): an inbox decision the core passed to the module
    /// (<see cref="IModuleSystemWrites"/> is resolved from the scope that call runs in), or a request of the module's own tenant endpoints. The actor is
    /// the request's authenticated token, read by the core: there is no way to pass one. <see cref="InvalidOperationException"/> for a request the core
    /// didn't authenticate for this module (one the module made up, another module's, or a listener's: those are <see cref="ForAgent"/>'s), and for a
    /// caller whose name is one the platform writes itself (<c>platform</c>, <c>system…</c>, <c>agent:…</c>), so a person can't pass for an agent or the platform.
    /// Its records join the same save as the module's other writes (<see cref="SaveAsync"/>). Added after 2.0.0-alpha.306, with a default body that throws
    /// <see cref="NotSupportedException"/> for anything else that implements the interface.
    /// </summary>
    IModuleActor ForRequest(HttpContext http)
        => throw new NotSupportedException("This IModuleSystemWrites does not write as a request's actor.");

    /// <summary>
    /// The writer that records as the agent the module's own listener authenticated for <paramref name="http"/>: <c>agent:&lt;id&gt;</c>, with the id taken by the core
    /// from the request's authenticated principal (<c>ClaimTypes.NameIdentifier</c>, which the module sets when its listener authenticates the agent), never passed
    /// as a string. <see cref="InvalidOperationException"/> for a request that didn't arrive on this module's own listener, an unauthenticated one, or a
    /// principal with no valid id. Added after 2.0.0-alpha.306, with a default body that throws <see cref="NotSupportedException"/> for anything else that implements the interface.
    /// </summary>
    IModuleActor ForAgent(HttpContext http)
        => throw new NotSupportedException("This IModuleSystemWrites does not write as an agent.");
}

/// <summary>
/// The records of one verified actor (<see cref="IModuleSystemWrites.ForRequest"/>, <see cref="IModuleSystemWrites.ForAgent"/>): audit records and change events
/// of the platform tenant, staged and saved with <see cref="IModuleSystemWrites.SaveAsync"/> (or the module's own mutation) in the module's transaction.
/// The core sets the actor, and the correlation id of the request, on every record; a module can't.
/// </summary>
public interface IModuleActor
{
    /// <summary>The actor every record carries: the caller's name as the core's own audit names it, or <c>agent:&lt;id&gt;</c>.</summary>
    string Actor { get; }

    /// <summary>
    /// An audit record of the platform tenant. <paramref name="operation"/> is <c>&lt;module&gt;.&lt;x&gt;</c> (<see cref="InvalidOperationException"/> otherwise) and
    /// <paramref name="targetType"/> a short lower case name. The core adds <c>via</c> to the metadata when the request came by another way than the module's endpoint (<c>inbox</c>).
    /// </summary>
    void Audit(ModuleAuditOutcome outcome, string operation, string targetType, string? targetId, IReadOnlyDictionary<string, string>? metadata = null);

    /// <summary>A Configuration change event of the platform tenant, from the platform as its source, with this actor and the attribute <c>module</c>.</summary>
    void Change(string summary, IReadOnlyDictionary<string, string> attributes);
}
