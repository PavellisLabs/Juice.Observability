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

    // Core 2.0 M5 (W-29): what a module that took correlation or capacity over reads. Every member is for the platform tenant: an id of another tenant answers
    // exactly as an unknown one (null, empty).

    /// <summary>The platform tenant's alert, or null when there is none with that id (another tenant's included).</summary>
    Task<CoreAlert?> AlertAsync(Guid id, CancellationToken ct);

    /// <summary>The platform tenant's firing or acknowledged alerts, the ones fired last first, at most <paramref name="limit"/> (1 to 500; <see cref="ArgumentOutOfRangeException"/> otherwise).</summary>
    Task<IReadOnlyList<CoreAlert>> OpenAlertsAsync(int limit, CancellationToken ct);

    /// <summary>
    /// The platform tenant's firing or acknowledged alerts that come after <paramref name="after"/> in the order of <see cref="OpenAlertsAsync"/> (the ones fired last first, so older and older ones),
    /// at most <paramref name="limit"/> (1 to 500; <see cref="ArgumentOutOfRangeException"/> otherwise). <paramref name="from"/> and <paramref name="to"/> (both optional, both inclusive) bound
    /// the time the alerts fired, so a module reads exactly the alerts in an incident's or alert's window. A null cursor starts at the newest. <see cref="CoreAlertPage.Next"/> is the cursor
    /// for the following page, null when this one reached the end (<see cref="CoreAlertPage.Truncated"/> says the cap was hit). Each call is bounded, so a storm of more than 500 open alerts is read in pages. The cursor is a position, not a snapshot:
    /// an alert that resolves between calls just isn't returned. Added after 2.0.0-alpha.306, with a default body that throws <see cref="NotSupportedException"/> for anything else
    /// that implements the interface.
    /// </summary>
    Task<CoreAlertPage> OpenAlertsAfterAsync(CoreAlertCursor? after, int limit, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
        => throw new NotSupportedException("This ICoreDirectory does not page open alerts.");

    /// <summary>The ids of the alerts of an unresolved incident of the platform tenant; empty when it is resolved, doesn't exist or is another tenant's (<see cref="IncidentAsync"/> tells which).</summary>
    Task<IReadOnlyList<Guid>> OpenIncidentAlertsAsync(Guid incidentId, CancellationToken ct);

    /// <summary>
    /// The platform tenant's incident (<see cref="CoreIncident.State"/> is <c>open</c>, <c>investigating</c>, <c>mitigated</c> or <c>resolved</c>), or null when there is none with that id
    /// (another tenant's included), so a module can tell a resolved incident from an unknown one when <see cref="OpenIncidentAlertsAsync"/> is empty. Added after 2.0.0-alpha.306, with a default
    /// body that throws <see cref="NotSupportedException"/> for anything else that implements the interface.
    /// </summary>
    Task<CoreIncident?> IncidentAsync(Guid incidentId, CancellationToken ct)
        => throw new NotSupportedException("This ICoreDirectory does not read incident state.");

    /// <summary>The platform tenant's host resource by its name (host id or host name, lower case), or null.</summary>
    Task<CoreHost?> HostAsync(string hostname, CancellationToken ct);

    /// <summary>The platform tenant's dependencies whose source is one of <paramref name="serviceIds"/> (at most 500; <see cref="ArgumentException"/> beyond), one edge each, by id.</summary>
    Task<IReadOnlyList<CoreEdge>> DependenciesAsync(IReadOnlyCollection<Guid> serviceIds, CancellationToken ct);

    /// <summary>
    /// The current health of the platform tenant's services, one row per service and environment it has a snapshot for (ordered by service, then environment).
    /// Services of another tenant, and unknown ones, have none; at most 500 ids (<see cref="ArgumentException"/> beyond).
    /// </summary>
    Task<IReadOnlyList<CoreServiceHealth>> ServiceHealthAsync(IReadOnlyCollection<Guid> serviceIds, CancellationToken ct);

    /// <summary>
    /// The current health of the platform tenant's instances, one row per instance and environment it has a snapshot for (ordered by instance, then environment; the environment is null when the
    /// snapshot has none). Instances of another tenant, and unknown ones, have none; at most 500 ids (<see cref="ArgumentException"/> beyond). Added after 2.0.0-alpha.306, with a default
    /// body that throws <see cref="NotSupportedException"/> for anything else that implements the interface.
    /// </summary>
    Task<IReadOnlyList<CoreSubjectHealth>> InstanceHealthAsync(IReadOnlyCollection<Guid> instanceIds, CancellationToken ct)
        => throw new NotSupportedException("This ICoreDirectory does not read instance health.");

    /// <summary>
    /// The current health of the platform tenant's applications, as <see cref="InstanceHealthAsync"/> reads an instance's: one row per application and environment it has a snapshot for.
    /// Added after 2.0.0-alpha.306, with a default body that throws <see cref="NotSupportedException"/> for anything else that implements the interface.
    /// </summary>
    Task<IReadOnlyList<CoreSubjectHealth>> ApplicationHealthAsync(IReadOnlyCollection<Guid> applicationIds, CancellationToken ct)
        => throw new NotSupportedException("This ICoreDirectory does not read application health.");
}

/// <summary>
/// What a module that took correlation over reads beyond <see cref="ICoreDirectory"/> (core 2.0 M5, W-29). A separate interface, so <see cref="ICoreDirectory"/> keeps its shape
/// for anything that implements it. Scoped; every member is for the platform tenant only (an id of another tenant answers as an unknown one), read-only, and bounded: at most
/// 500 ids, pairs or rows per call (<see cref="ArgumentException"/> or <see cref="ArgumentOutOfRangeException"/> beyond).
/// </summary>
public interface ICoreCorrelationReads
{
    /// <summary>
    /// The hosts the active instances of each (service, environment) pair run on: one row per distinct service, environment and host resource, ordered by service,
    /// environment, then host. Instances with no host, and retired ones, are left out. At most 500 pairs.
    /// </summary>
    Task<IReadOnlyList<CorePlacement>> PlacementsAsync(IReadOnlyCollection<CoreServiceEnvironment> pairs, CancellationToken ct);

    /// <summary>
    /// The platform tenant's change events that occurred from <paramref name="from"/> to <paramref name="to"/> (both inclusive; at most 31 days apart) on any of the services or
    /// resources, newest first, at most <paramref name="limit"/> (1 to 500). At most 500 ids of each kind.
    /// </summary>
    Task<IReadOnlyList<CoreChange>> RecentChangesAsync(IReadOnlyCollection<Guid> serviceIds, IReadOnlyCollection<Guid> resourceIds, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken ct);

    /// <summary>The platform tenant's services' names (without the namespace) by id; ids it has no service for are left out. At most 500 ids.</summary>
    Task<IReadOnlyDictionary<Guid, string>> ServiceNamesAsync(IReadOnlyCollection<Guid> serviceIds, CancellationToken ct);

    /// <summary>The platform tenant's resources' display names by id; ids it has no resource for are left out. At most 500 ids.</summary>
    Task<IReadOnlyDictionary<Guid, string>> ResourceNamesAsync(IReadOnlyCollection<Guid> resourceIds, CancellationToken ct);

    /// <summary>
    /// The current health of the platform tenant's hosts, one row per host that has a snapshot (its own, not an environment's: the one correlation reads; the latest if there were several), by id (ordered by id). Other resources have no health, and neither do
    /// unknown ids or another tenant's. At most 500 ids.
    /// </summary>
    Task<IReadOnlyList<CoreResourceHealth>> ResourceHealthAsync(IReadOnlyCollection<Guid> resourceIds, CancellationToken ct);

    /// <summary>
    /// <see cref="PlacementsAsync"/> that says when the 500-row cap was hit and continues after a row: pass the last placement read as <paramref name="after"/> (null starts at the beginning) while
    /// <see cref="CorePage{T}.Truncated"/>. Added after 2.0.0-alpha.306, with a default body that throws <see cref="NotSupportedException"/> for anything else that implements the interface.
    /// </summary>
    Task<CorePage<CorePlacement>> PlacementsPageAsync(IReadOnlyCollection<CoreServiceEnvironment> pairs, CorePlacement? after, CancellationToken ct)
        => throw new NotSupportedException("This ICoreCorrelationReads does not page placements.");

    /// <summary>
    /// <see cref="RecentChangesAsync"/> that says when <paramref name="limit"/> was hit and continues after a row: pass the last change read as <paramref name="after"/> (null starts at the newest) while
    /// <see cref="CorePage{T}.Truncated"/>. Added after 2.0.0-alpha.306, with a default body that throws <see cref="NotSupportedException"/> for anything else that implements the interface.
    /// </summary>
    Task<CorePage<CoreChange>> RecentChangesPageAsync(IReadOnlyCollection<Guid> serviceIds, IReadOnlyCollection<Guid> resourceIds, DateTimeOffset from, DateTimeOffset to, int limit, CoreChange? after, CancellationToken ct)
        => throw new NotSupportedException("This ICoreCorrelationReads does not page changes.");
}

/// <summary>Rows read under a cap. <see cref="Truncated"/> is true when more rows match than <see cref="Items"/> holds: read again after the last item.</summary>
public sealed record CorePage<T>(IReadOnlyList<T> Items, bool Truncated);

/// <summary>A service in one environment.</summary>
public sealed record CoreServiceEnvironment(Guid ServiceId, Guid EnvironmentId);

/// <summary>An active instance of a service in an environment runs on the host resource <see cref="HostResourceId"/>.</summary>
public sealed record CorePlacement(Guid ServiceId, Guid EnvironmentId, Guid HostResourceId);

/// <summary>
/// A change event. <see cref="Kind"/> is the change's kind (<c>Deployment</c>, <c>Version</c>, <c>Configuration</c> or <c>Other</c>), <see cref="Source"/> what reported it (<c>telemetry</c>, <c>platform</c> or a caller's name).
/// The subject is <see cref="ServiceId"/> and/or <see cref="ResourceId"/>; <see cref="Environment"/> is the environment's key, null when the change isn't tied to one.
/// </summary>
public sealed record CoreChange(Guid Id, string Kind, string Summary, DateTimeOffset At, string Source, Guid? ServiceId, Guid? ResourceId, string? Environment);

/// <summary>A host's health: <see cref="State"/> is <c>Healthy</c>, <c>Degraded</c>, <c>Unhealthy</c>, <c>Critical</c>, <c>Offline</c> or <c>Unknown</c>.</summary>
public sealed record CoreResourceHealth(Guid ResourceId, string State)
{
    /// <summary>When the health engine last evaluated the host: how fresh <see cref="State"/> is. Null from a core that doesn't say.</summary>
    public DateTimeOffset? EvaluatedAt { get; init; }

    /// <summary>The newest telemetry behind <see cref="State"/>; null when there is none.</summary>
    public DateTimeOffset? LastEvidenceAt { get; init; }
}

/// <summary>A service's health in one environment: <see cref="State"/> is <c>Healthy</c>, <c>Degraded</c>, <c>Unhealthy</c>, <c>Critical</c>, <c>Offline</c> or <c>Unknown</c>.</summary>
public sealed record CoreServiceHealth(Guid ServiceId, Guid EnvironmentId, string State)
{
    /// <summary>When the health engine last evaluated the service in this environment: how fresh <see cref="State"/> is. Null from a core that doesn't say.</summary>
    public DateTimeOffset? EvaluatedAt { get; init; }

    /// <summary>The newest telemetry behind <see cref="State"/>; null when there is none.</summary>
    public DateTimeOffset? LastEvidenceAt { get; init; }
}

/// <summary>
/// The health of an instance or an application in one environment (null when its snapshot has none). <see cref="State"/> is <c>Healthy</c>, <c>Degraded</c>, <c>Unhealthy</c>, <c>Critical</c>,
/// <c>Offline</c> or <c>Unknown</c>; <see cref="EvaluatedAt"/> is when the health engine last evaluated it and <see cref="LastEvidenceAt"/> the newest telemetry behind it (null when none).
/// </summary>
public sealed record CoreSubjectHealth(Guid SubjectId, Guid? EnvironmentId, string State, DateTimeOffset EvaluatedAt, DateTimeOffset? LastEvidenceAt);

public sealed record CoreService(Guid Id, string Namespace, string Name);

/// <summary>
/// An alert of the platform tenant. <see cref="State"/> is <c>pending</c>, <c>firing</c>, <c>acknowledged</c> (firing and acknowledged) or <c>resolved</c>;
/// <see cref="Severity"/> is <c>Info</c>, <c>Warning</c> or <c>Critical</c>; <see cref="Template"/> is the rule's template. <see cref="ServiceId"/> is the subject's id when the
/// subject is a service; <see cref="Environment"/> is the environment's key. <see cref="OpenIncidentId"/> is the unresolved incident the alert is in.
/// </summary>
public sealed record CoreAlert(Guid Id, string RuleKey, string Template, string Severity, string State, string SubjectKey, Guid? ServiceId, string? Environment,
    DateTimeOffset BreachStartedAt, Guid? OpenIncidentId)
{
    /// <summary><c>service</c>, <c>host</c>, <c>instance</c>, <c>application</c> or <c>integration</c>.</summary>
    public string SubjectType { get; init; } = "";

    /// <summary>The subject's id, when discovery knows it.</summary>
    public Guid? SubjectId { get; init; }

    public Guid? EnvironmentId { get; init; }

    public DateTimeOffset? FiredAt { get; init; }

    public DateTimeOffset? ResolvedAt { get; init; }

    /// <summary>When the rule last evaluated the alert's subject, with data or without (<see cref="NoData"/>). Null from a core that doesn't say.</summary>
    public DateTimeOffset? LastEvaluatedAt { get; init; }

    /// <summary>The last evaluation found no data for the subject: the alert's state is held, not confirmed, so it is no evidence that the breach goes on.</summary>
    public bool NoData { get; init; }
}

/// <summary>A position in the open alerts' order (fired last first, then by id): the alert it was made from is the last one read.</summary>
public sealed record CoreAlertCursor(DateTimeOffset FiredAt, Guid Id)
{
    /// <summary>The cursor after <paramref name="alert"/>, or null for an alert that never fired (an open alert always has).</summary>
    public static CoreAlertCursor? After(CoreAlert alert) => alert.FiredAt is { } at ? new CoreAlertCursor(at, alert.Id) : null;
}

/// <summary>A page of open alerts, and the cursor for the next one (null at the end).</summary>
public sealed record CoreAlertPage(IReadOnlyList<CoreAlert> Alerts, CoreAlertCursor? Next)
{
    /// <summary>True when more alerts match than this page holds: read again with <see cref="Next"/> as the cursor.</summary>
    public bool Truncated => Next is not null;
}

/// <summary>An incident of the platform tenant: <see cref="State"/> is <c>open</c>, <c>investigating</c>, <c>mitigated</c> or <c>resolved</c>.</summary>
public sealed record CoreIncident(Guid Id, string State);

/// <summary>A host resource: <see cref="Health"/> is its snapshot's state (<c>Healthy</c>, <c>Degraded</c>, <c>Unhealthy</c>, <c>Critical</c>, <c>Offline</c>), or <c>Unknown</c>.</summary>
public sealed record CoreHost(Guid ResourceId, string Name, string Health)
{
    /// <summary>When the health engine last evaluated the host; null when it has no snapshot (<see cref="Health"/> is <c>Unknown</c>).</summary>
    public DateTimeOffset? EvaluatedAt { get; init; }

    /// <summary>The newest telemetry behind <see cref="Health"/>; null when there is none.</summary>
    public DateTimeOffset? LastEvidenceAt { get; init; }
}

/// <summary>
/// A dependency: <see cref="From"/> is the source service, <see cref="To"/> the target service or resource (<see cref="ToKind"/>). <see cref="Basis"/> is the
/// confidence of the evidence, <c>observed</c> (both sides reported it) or <c>inferred</c> (the calling side only).
/// </summary>
public sealed record CoreEdge(Guid From, Guid To, string Basis)
{
    /// <summary><c>service</c> or <c>resource</c>.</summary>
    public string ToKind { get; init; } = "service";

    /// <summary><c>calls</c>, <c>publishes-to</c>, <c>consumes-from</c> or <c>uses-database</c>.</summary>
    public string Relation { get; init; } = "calls";

    public Guid EnvironmentId { get; init; }

    public DateTimeOffset LastSeen { get; init; }
}

/// <summary>
/// The way a module reaches ClickHouse (D5, W-20, W-23). Singleton. The telemetry it makes is the host's: the platform tenant and the workers' reader
/// profile, a window bounded in time and rows, and only SQL that carries the tenant, window and limit placeholders (<see cref="TemplateSql"/>). Its queries are
/// tagged <c>log_comment = juice:&lt;module&gt;</c> in ClickHouse's query log, and in the platform's own metrics by the same caller.
/// <para>
/// Resolved only with the module's name as the key, <c>[FromKeyedServices("slos")]</c> or <c>GetRequiredKeyedService&lt;ITemplateTelemetryFactory&gt;("slos")</c>,
/// so the tag is the module's. There is no unkeyed form.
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
/// another module's name are refused (<see cref="ArgumentException"/>). Resolved only keyed by the module's name; there is no unkeyed form. The lease is
/// <c>module:&lt;worker&gt;</c>, except module <c>slos</c>'s worker <c>slos</c>, which keeps the lease <c>slos</c> of the core's counter.
/// </summary>
public interface ILeasedWorkerStatus
{
    Task<bool> IsHeldAsync(string worker, CancellationToken ct);
}
