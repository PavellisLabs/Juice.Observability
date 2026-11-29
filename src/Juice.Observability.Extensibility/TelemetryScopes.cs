using System.Data.Common;

namespace Juice.Observability.Extensibility;

/// <summary>
/// The scopes a module that took capacity over queries ClickHouse through (core 2.0 M5, W-29, D5, W-23). Scoped; resolved only with the module's name as the key
/// (<c>[FromKeyedServices("capacity")]</c>), so its queries carry <c>log_comment = juice:&lt;module&gt;</c> in ClickHouse's query log and the platform's own metrics.
/// There is no unkeyed form.
/// <para>
/// The core builds every predicate of a scope: the tenant (always the platform tenant's), the window, the row limit, and the service and environment the scope
/// was asked for. The module writes only its SELECT, its own constant text, and puts the scope's <see cref="TelemetryScope.Where"/> in it.
/// </para>
/// </summary>
public interface ITelemetryScopes
{
    /// <summary>
    /// A service of the platform tenant, in one environment or all of them. Null when the service isn't the platform tenant's (another tenant's id answers as an
    /// unknown one). The window is a non-empty span of at most 7 days, and <paramref name="limit"/> 1 to 100,000 rows (<see cref="ArgumentException"/> otherwise).
    /// </summary>
    Task<TelemetryScope?> ServiceAsync(Guid serviceId, string? environment, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken ct);

    /// <summary>The platform tenant's telemetry of one environment, or of all of them. The same bounds as <see cref="ServiceAsync"/>.</summary>
    Task<TelemetryScope> EnvironmentAsync(string? environment, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken ct);
}

/// <summary>
/// One bounded, tenant-scoped read. <see cref="Where"/> is the predicate for a table's time column (the tenant, the window, the service and the environment);
/// values go in as parameters (<see cref="Param"/>), never into the text. <see cref="QueryAsync{T}"/> refuses SQL that doesn't carry a <see cref="Where"/> text
/// this scope made, or <c>{limit:UInt32}</c>, and any parameter of the host's (<c>tenant</c>, <c>from</c>, <c>to</c>, <c>limit</c>).
/// </summary>
public abstract class TelemetryScope
{
    /// <summary>The predicate for <paramref name="timeColumn"/>, for the table's rows: put it in the query's <c>WHERE</c>, joined to the rest with <c>AND</c> only.</summary>
    public abstract string Where(string timeColumn);

    /// <summary>
    /// A parameter placeholder for a value of ClickHouse type <paramref name="type"/> (<c>String</c>, <c>UInt32</c>, <c>DateTime64(9)</c>...): <c>{p0:String}</c>. The
    /// value travels as a parameter, so it can't change the query.
    /// </summary>
    public abstract string Param(string type, object value);

    /// <summary>Whether the Juice signal pack is on (<c>Signals:Juice:Enabled</c>): without it there are no outbox spans to read.</summary>
    public abstract bool JuiceSignalPack { get; }

    public abstract Task<IReadOnlyList<T>> QueryAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken ct);

    /// <summary>
    /// <see cref="QueryAsync{T}"/> for a read that answers a request of the module's own API (an interactive read), not a worker's pass: it takes one of the core's API
    /// query slots, the same as the core's telemetry endpoints (<c>ClickHouse:Api:MaxConcurrent</c>), runs with the API's <c>max_execution_time</c> and <c>max_threads</c>,
    /// and is tagged <c>api:/modules/&lt;module&gt;</c> in the query log and the platform metrics. The same checks of the SQL apply. Throws
    /// <see cref="ScopedQueryBusyException"/> when the slots stay taken, ClickHouse refuses or cuts the query under load, or the client times out: answer it 503
    /// (<see cref="ScopedQueryBusyException.ToResult"/>). A worker keeps <see cref="QueryAsync{T}"/>, which the API's limits don't bound.
    /// </summary>
    /// <exception cref="NotSupportedException">The scope was made by a host that predates this member.</exception>
    public virtual Task<IReadOnlyList<T>> QueryInteractiveAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken ct)
        => throw new NotSupportedException("This host's telemetry scope has no interactive read.");
}

/// <summary>
/// SQL fragments of the core's own telemetry reads, the same text <c>/telemetry/capacity</c> uses, so a module's figures are the core's. Constants of the core,
/// never input.
/// </summary>
public static class TelemetrySql
{
    /// <summary>The instance of a row: the instance id, the host name and the process id, joined.</summary>
    public const string InstanceOfRow = "concat(JuiceServiceInstance, '|', JuiceHostName, '|', JuiceProcessPid)";

    /// <summary>A span of a message written to the outbox (the Juice signal pack).</summary>
    public const string OutboxCreated = "SpanKind = 'Producer' AND SpanName LIKE 'create %' AND ScopeName = 'Juice'";

    /// <summary>A span of a delivery that was sent (the Juice signal pack).</summary>
    public const string OutboxDelivered = "SpanName LIKE 'deliver %' AND ScopeName = 'Juice' AND SpanAttributes['juice.delivery.outcome'] = 'published'";
}
