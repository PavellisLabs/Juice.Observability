using static Juice.Observability.Api.PlatformSampler;

namespace Juice.Observability.Api
{
    /// <summary>
    /// The Overview's "Platform" panel (Phase 11 R8), from the heartbeats' status and this replica's last sample: never a query of their own. Each
    /// figure has a level, <c>ok</c>, <c>warn</c> or <c>bad</c> (green, amber, red), at fixed shares of its bound. The capacity view and its calibration
    /// (Phase 11 R9) moved to the <c>capacity</c> module with core 2.0 M5 (W-29): the core keeps the fixed shares, and the module reads the same last sample
    /// through <c>IPlatformSnapshot</c>.
    /// </summary>
    public static class PlatformOverview
    {
        public const string Ok = "ok", Warn = "warn", Bad = "bad", Unknown = "unknown";

        /// <summary>
        /// The panel's figures. <see cref="At"/> is when the status was judged (the request's time); <see cref="SampledAt"/> is when this
        /// replica's last sample was taken (every 15 s), stale or not, so a sampler that stopped shows its age. None before the first.
        /// </summary>
        public sealed record Overview(DateTimeOffset At, string Status, IReadOnlyList<Worker> Workers, IReadOnlyList<Backlog> Backlogs,
            Ingestion? Ingestion, ClickHouse? ClickHouse, Disk? Disk, DateTimeOffset? SampledAt = null);

        /// <summary>A worker: its state, last pass, its pass time against its interval (utilisation), and its level.</summary>
        public sealed record Worker(string Name, string State, string Level, DateTimeOffset? LastPassEndedAt, double IntervalSeconds, double? PassSeconds,
            double? Utilisation);

        /// <summary>A backlog's oldest age against its line (discovery's lag past its configured delay).</summary>
        public sealed record Backlog(string Name, string State, string Level, double? AgeSeconds, double LineSeconds);

        public sealed record Ingestion(IReadOnlyList<Signal> Signals, IReadOnlyList<Queue> Queues);

        public sealed record Signal(string Name, double? AcceptedPerSecond, double? RefusedPerSecond, double? DroppedPerSecond, double Refused, double Dropped,
            string Level);

        public sealed record Queue(string Exporter, double Size, double Capacity, double Fill, string Level);

        public sealed record ClickHouse(double? Cores, double? CoresAvailable, string CpuLevel, long RunningQueries, double? InsertsInFlight,
            double? InsertP95Seconds, string InsertLevel, IReadOnlyList<Caller> Reads);

        public sealed record Caller(string Name, long Count, double P95Seconds, string Level);

        /// <summary>
        /// Disk: used and free, what the tables add a day, what they need at their retention in the steady state, and the days until full at
        /// that rate (null when nothing grows, or when the tables reach their retention before the disk is full). <see cref="Estimated"/>: some
        /// table has no whole day yet, so its day is scaled from today's.
        /// </summary>
        public sealed record Disk(double Used, double Free, double Total, double? BytesPerDay, double? NeedAtRetention, double? DaysUntilFull, bool Estimated,
            string Level, IReadOnlyList<DiskTable> Tables);

        public sealed record DiskTable(string Name, double Bytes, double? BytesPerDay, int? RetentionDays, double? NeedAtRetention);

        /// <summary>An exporter's queue amber and red shares of its bound; ClickHouse's CPU's of its cores.</summary>
        public const double QueueWarn = 0.5, QueueBad = 0.9, CpuWarn = 0.5, CpuBad = 0.8;

        /// <summary>
        /// The Collector's insert p95 lines, from the final rerun (docs/scale-tests.md): 109 ms at 5×, where every line held; 243 ms at 6×,
        /// where a burst dropped points; 347 ms at 10×, where the export was saturated.
        /// </summary>
        public const double InsertWarnSeconds = 0.2, InsertBadSeconds = 0.35;

        /// <summary>The <c>log_comment</c> every API telemetry read carries (ClickHouseTelemetrySource: callers named <c>api:...</c>).</summary>
        private static readonly string ApiCaller = Discovery.ClickHouseTelemetrySource.LogComment("api:");

        /// <summary>An API search's p95: amber past the §9 API line (500 ms), red past 5 s.</summary>
        public const double SearchWarnSeconds = 0.5, SearchBadSeconds = 5;

        /// <summary>Days until the disk is full: red under a week, amber under a month.</summary>
        public const double DiskBadDays = 7, DiskWarnDays = 30;

        public static Overview Build(PlatformStatus.Report status, Sample? sample, DateTimeOffset localNow)
        {
            var fresh = sample is not null && localNow - sample.At <= Fresh ? sample : null;
            var clickHouse = fresh?.ClickHouse is { Up: true } ch ? ch : null;
            var collector = fresh?.Collector is { Up: true } co ? co : null;

            var workers = status.Workers.Select(w =>
            {
                var utilisation = w.PassSeconds is { } pass && w.IntervalSeconds > 0 ? pass / w.IntervalSeconds : (double?)null;
                var level = PlatformStatus.BadStates.Contains(w.State) || utilisation >= 1 ? Bad : utilisation >= 0.8 ? Warn : Ok;
                return new Worker(w.Name, w.State, level, w.LastPassEndedAt, w.IntervalSeconds, w.PassSeconds, utilisation);
            }).ToList();
            var backlogs = status.Backlogs.Select(b => new Backlog(b.Name, b.State, b.State switch { "behind" => Bad, "ok" or "off" => Ok, _ => Unknown },
                b.AgeSeconds, b.LineSeconds)).ToList();

            Ingestion? ingestion = collector?.Signals is { } signals
                ? new Ingestion(
                    [.. signals.Select(s => new Signal(s.Signal, s.AcceptedPerSecond, s.RefusedPerSecond, s.DroppedPerSecond, s.Refused, s.Dropped,
                        s.RefusedPerSecond > 0 || s.DroppedPerSecond > 0 ? Bad : s.AcceptedPerSecond is null ? Unknown : Ok))],
                    [.. (collector.Queues ?? []).Select(q =>
                    {
                        var fill = q.Capacity > 0 ? q.Size / q.Capacity : 0;
                        // One exporter's queue, against fixed shares of its own bound.
                        return new Queue(q.Exporter, q.Size, q.Capacity, fill, q.Capacity > 0 ? Level(fill, (QueueWarn, QueueBad)) : Unknown);
                    })])
                : null;

            ClickHouse? clickHouseFigures = null;
            if (clickHouse is not null)
            {
                var insertP95 = clickHouse.Finished.Where(f => f.User == "otel_writer" && f.Kind == "Insert").Select(f => f.P95).Max();
                var cpuLevel = Level(clickHouse.Cores, CpuLines(clickHouse));
                clickHouseFigures = new ClickHouse(clickHouse.Cores, clickHouse.CoresAvailable, cpuLevel, clickHouse.Running.Values.Sum(), clickHouse.InsertsInFlight,
                    insertP95, insertP95 is { } p ? Level(p, (InsertWarnSeconds, InsertBadSeconds)) : Unknown,
                    [.. (clickHouse.Callers ?? []).Select(c => new Caller(c.Caller, c.Count, c.P95,
                        c.Caller.StartsWith(ApiCaller, StringComparison.Ordinal) ? Level(c.P95, (SearchWarnSeconds, SearchBadSeconds)) : Ok))]);
            }

            var disk = clickHouse is null ? null : DiskOf(clickHouse);
            return new Overview(status.At, status.Status, workers, backlogs, ingestion, clickHouseFigures, disk, sample?.At);
        }

        private static Disk? DiskOf(ClickHouseSample sample)
        {
            if (sample.Disks.FirstOrDefault(d => d.Name == "default") is not { Total: > 0 } disk)
            {
                return null;
            }
            var bytes = sample.Tables.ToDictionary(t => t.Name, t => t.Bytes, StringComparer.Ordinal);
            var tables = (sample.Growth ?? []).Select(g => new DiskTable(g.Name, bytes.GetValueOrDefault(g.Name), g.BytesPerDay, g.RetentionDays,
                g.BytesPerDay is { } day && g.RetentionDays is { } days ? day * days : null)).OrderByDescending(t => t.Bytes).ToList();
            var perDay = tables.Any(t => t.BytesPerDay is not null) ? tables.Sum(t => t.BytesPerDay ?? 0) : (double?)null;
            var need = tables.Any(t => t.NeedAtRetention is not null) ? tables.Sum(t => t.NeedAtRetention ?? 0) : (double?)null;
            // Once a table holds its retention, old partitions go as new ones come: the disk fills only if what the tables still have to grow
            // to reach their retention is more than is free. Without a retention known for some table, the plain rate.
            var toGrow = need is { } n && tables.All(t => t.BytesPerDay is null || t.NeedAtRetention is not null) ? n - tables.Sum(t => t.Bytes) : (double?)null;
            var daysUntilFull = perDay is > 0 && (toGrow is null || toGrow > disk.Free) ? disk.Free / perDay : null;
            var used = disk.Total - disk.Free;
            // Full before retention lets old data go: the steady state needs more than the disk holds.
            var level = daysUntilFull < DiskBadDays ? Bad : daysUntilFull < DiskWarnDays || need > disk.Total ? Warn : Ok;
            return new Disk(used, disk.Free, disk.Total, perDay, need, daysUntilFull, (sample.Growth ?? []).Any(g => g.Estimated), level, tables);
        }

        /// <summary>ClickHouse's CPU lines: fixed shares of its cores (the calibrated lines are the capacity module's).</summary>
        private static (double Warn, double Bad)? CpuLines(ClickHouseSample clickHouse)
            => clickHouse.CoresAvailable is { } available and > 0 ? (CpuWarn * available, CpuBad * available) : null;

        private static string Level(double? value, (double Warn, double Bad)? lines)
            => value is not { } v || lines is not { } l ? Unknown : v >= l.Bad ? Bad : v >= l.Warn ? Warn : Ok;
    }

    /// <summary>The panel's data for <c>/api/v1/platform/overview</c>: the status (cached, <see cref="PlatformStatusService"/>) and this replica's last sample.</summary>
    public sealed class PlatformOverviewService(PlatformStatusService status, PlatformSampler sampler, TimeProvider clock)
    {
        public async Task<PlatformOverview.Overview> GetAsync(CancellationToken cancellationToken)
            => PlatformOverview.Build(await status.GetAsync(cancellationToken), sampler.Latest, clock.GetUtcNow());
    }
}
