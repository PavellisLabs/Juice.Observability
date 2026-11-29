namespace Juice.Observability.Extensibility;

/// <summary>
/// The records a module writes in the core's name when no request is behind them (a provisioner or a leased worker, core 2.0 M4, W-28): audit records and
/// change events of the platform tenant, actor <c>platform</c>. Scoped. They join the transaction of the module's own contexts, as <see cref="IModuleMutation"/>
/// does for a request: <see cref="SaveAsync"/> saves the module's contexts of the scope and the core's records together, or none.
/// <para>
/// Resolve it with the module's name as the key (<c>[FromKeyedServices("slos")]</c>) to have the operation checked against that module. Without a key, the
/// operation's prefix must be the name of a module composed in the host (never the core's).
/// </para>
/// </summary>
public interface IModuleSystemWrites
{
    /// <summary>
    /// An audit record of the platform tenant, outcome succeeded. <paramref name="operation"/> is <c>&lt;module&gt;.&lt;x&gt;</c> (<see cref="InvalidOperationException"/>
    /// otherwise) and <paramref name="targetType"/> a short lower case name.
    /// </summary>
    void Audit(string operation, string targetType, string? targetId, IReadOnlyDictionary<string, string>? metadata = null);

    /// <summary>A Configuration change event of the platform tenant, from the platform as its source.</summary>
    void Change(string summary, IReadOnlyDictionary<string, string> attributes);

    /// <summary>
    /// Saves the module contexts of the scope and the core's records, in one transaction: the one open on the scope (a transaction begun by
    /// <see cref="IManagedAlertRules.EnsureAsync"/>, which this commits), or one begun here. A failure rolls everything back. A transaction opened by something
    /// else (a request's mutation) is joined, and its owner commits it.
    /// </summary>
    Task SaveAsync(CancellationToken ct);
}
