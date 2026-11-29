namespace Juice.Observability.Extensibility;

/// <summary>
/// The core's records a module may read, for the platform tenant only (core 2.0 M4, W-28). Scoped. The tenant is the deployment's, bound by the host:
/// it is never a parameter, so a module can't ask for another tenant's rows.
/// </summary>
public interface ICoreDirectory
{
    /// <summary>The platform tenant's row id. Read from the database once and kept; throws before the tenant is provisioned.</summary>
    Guid PlatformTenantId { get; }

    /// <summary>The platform tenant's key (<c>Platform:TenantKey</c>), which stamps its telemetry.</summary>
    string TenantKey { get; }

    /// <summary>Whether the Juice signal pack is on (<c>Signals:Juice:Enabled</c>).</summary>
    bool JuiceSignalPack { get; }

    /// <summary>
    /// The platform tenant's services by name: <c>namespace/name</c> or <c>name</c> (no namespace). Names the tenant has no service for are left out; at most 500
    /// names (<see cref="ArgumentException"/> beyond). Retired services are included.
    /// </summary>
    Task<IReadOnlyList<CoreService>> ServicesByNameAsync(IReadOnlyCollection<string> names, CancellationToken ct);

    /// <summary>The platform tenant's environments by key (lower case): key to id. Keys it has none for are left out; at most 500 keys.</summary>
    Task<IReadOnlyDictionary<string, Guid>> EnvironmentsByKeyAsync(IReadOnlyCollection<string> keys, CancellationToken ct);
}

public sealed record CoreService(Guid Id, string Namespace, string Name);

/// <summary>
/// The way a module reaches ClickHouse (D5, W-20, W-23). Singleton. The telemetry it makes is the host's: the platform tenant and the workers' reader
/// profile, a window bounded in time and rows, and only SQL that carries the tenant, window and limit placeholders (<see cref="TemplateSql"/>). Its queries are
/// tagged <c>log_comment = juice:&lt;module&gt;</c> in ClickHouse's query log, and in the platform's own metrics by the same caller.
/// <para>
/// Resolve it with the module's name as the key, <c>[FromKeyedServices("slos")]</c> or <c>GetRequiredKeyedService&lt;ITemplateTelemetryFactory&gt;("slos")</c>,
/// so the tag is the module's. Resolved without a key, the tag is the caller the platform has named for the flow (a leased worker's name), or <c>module</c>.
/// </para>
/// </summary>
public interface ITemplateTelemetryFactory
{
    /// <summary>Refused (<see cref="ArgumentException"/>) for an empty or reversed window, or a row limit outside 1 to 100,000.</summary>
    ITemplateTelemetry Create(TemplateWindow window);
}

/// <summary>
/// Whether a leased worker's lease is held by some replica now, so a module whose worker is off on this replica (<c>Modules:&lt;module&gt;:Workers:&lt;name&gt;:Enabled</c>
/// false) can tell whether another replica still does its work. Scoped. Only the module's own workers: a core worker's name, a name no module registered, and
/// another module's name are refused (<see cref="ArgumentException"/>). Resolve it keyed by the module's name to bind it to that module; without a key
/// any registered worker of a module (not the core's) is accepted.
/// </summary>
public interface ILeasedWorkerStatus
{
    Task<bool> IsHeldAsync(string worker, CancellationToken ct);
}
