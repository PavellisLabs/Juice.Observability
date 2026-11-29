namespace Juice.Observability.Extensibility;

/// <summary>
/// The platform's own state, read-only and with no tenant data (core 2.0 M5, W-29): the last sample of its stores and the workers' status, which the capacity view
/// judges the platform by. Singleton; the same figures as <c>/api/v1/platform/overview</c> reads. Nothing here names a tenant, an alert or a row.
/// </summary>
public interface IPlatformSnapshot
{
    /// <summary>This replica's last sample, or null before the first; it may be stale (<see cref="PlatformSample.At"/> says when).</summary>
    PlatformSample? Latest { get; }

    /// <summary>The platform's workers as the heartbeats show them now.</summary>
    Task<IReadOnlyList<PlatformWorker>> WorkersAsync(CancellationToken ct);
}

/// <summary>One sample: <see cref="ClickHouse"/> is null when it isn't sampled, <see cref="Collector"/> when the Collector isn't checked.</summary>
public sealed record PlatformSample(DateTimeOffset At, PlatformPostgres Postgres, PlatformClickHouse? ClickHouse, PlatformCollector? Collector);

/// <summary>PostgreSQL: <see cref="Rules"/> (enabled) and <see cref="Services"/> count the deployment's tenant (the mix a calibration is set beside).</summary>
public sealed record PlatformPostgres(bool Up, long? Rules, long? Services);

/// <summary>ClickHouse: <see cref="Cores"/> in use, <see cref="CoresAvailable"/> and <see cref="MemoryTotal"/> of its machine, the Collector's inserts in flight.</summary>
public sealed record PlatformClickHouse(bool Up, double? Cores, double? CoresAvailable, double? MemoryTotal, double? InsertsInFlight);

/// <summary>The Collector: the signals' rates and the exporters' queues.</summary>
public sealed record PlatformCollector(bool Up, IReadOnlyList<PlatformSignal> Signals, IReadOnlyList<PlatformQueue> Queues);

/// <summary>One signal (<c>spans</c>, <c>points</c>, <c>logs</c>): accepted per second since the previous sample, null on the first or after a restart.</summary>
public sealed record PlatformSignal(string Name, double? AcceptedPerSecond);

/// <summary>An exporter's sending queue against its bound.</summary>
public sealed record PlatformQueue(string Exporter, double Size, double Capacity);

/// <summary>
/// A worker of the platform: <see cref="Utilisation"/> is its pass time over its interval (null with no pass yet); <see cref="State"/> is <c>ok</c>, <c>starting</c>,
/// <c>handing_over</c>, <c>off</c>, or one of the bad ones (<c>stale</c>, <c>stuck</c>, <c>unheld</c>, <c>gone</c>).
/// </summary>
public sealed record PlatformWorker(string Name, string State, double IntervalSeconds, double? PassSeconds, double? Utilisation);
