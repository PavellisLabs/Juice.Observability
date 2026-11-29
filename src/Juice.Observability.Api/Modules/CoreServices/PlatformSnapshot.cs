using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Modules.CoreServices
{
    /// <summary>
    /// <see cref="IPlatformSnapshot"/>: this replica's last sample and the workers' status, in the shapes the capacity view reads (<see cref="PlatformOverview"/>).
    /// Read-only and tenant-free: counts and rates of the platform's stores, never a row of a tenant.
    /// </summary>
    internal sealed class PlatformSnapshot(PlatformSampler sampler, PlatformStatusService status) : IPlatformSnapshot
    {
        public PlatformSample? Latest => sampler.Latest is { } sample ? Map(sample) : null;

        public async Task<IReadOnlyList<PlatformWorker>> WorkersAsync(CancellationToken ct)
            => [.. (await status.GetAsync(ct)).Workers.Select(w => new PlatformWorker(w.Name, w.State, w.IntervalSeconds, w.PassSeconds,
                w.PassSeconds is { } pass && w.IntervalSeconds > 0 ? pass / w.IntervalSeconds : null))];

        internal static PlatformSample Map(PlatformSampler.Sample sample)
            => new(sample.At, new PlatformPostgres(sample.Postgres.Up, sample.Postgres.Rules, sample.Postgres.Services),
                sample.ClickHouse is { } ch ? new PlatformClickHouse(ch.Up, ch.Cores, ch.CoresAvailable, ch.MemoryTotal, ch.InsertsInFlight) : null,
                sample.Collector is { } co
                    ? new PlatformCollector(co.Up, [.. (co.Signals ?? []).Select(s => new PlatformSignal(s.Signal, s.AcceptedPerSecond))],
                        [.. (co.Queues ?? []).Select(q => new PlatformQueue(q.Exporter, q.Size, q.Capacity))])
                    : null);
    }
}
