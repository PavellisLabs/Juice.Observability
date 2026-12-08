using System.Diagnostics;
using ClickHouse.Driver.ADO;
using Juice.Observability.Api.Retention;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Evidence
{
    /// <summary>The days ClickHouse keeps the gauge table's rows, or null when that isn't known (no monitor connection, or it can't be read). Unknown never makes a window gone.</summary>
    internal interface IMetricRetention
    {
        Task<int?> GaugeDaysAsync(CancellationToken ct);
    }

    internal sealed class MetricRetention(IOptions<ClickHouseOptions> options) : IMetricRetention
    {
        private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);
        private (int? Days, long At)? _known;

        public async Task<int?> GaugeDaysAsync(CancellationToken ct)
        {
            if (_known is { } known && Stopwatch.GetElapsedTime(known.At) < Fresh)
            {
                return known.Days;
            }
            int? days = null;
            if (!string.IsNullOrWhiteSpace(options.Value.MonitorConnectionString))
            {
                try
                {
                    await using var connection = options.Value.Open(options.Value.MonitorConnectionString);
                    await connection.OpenAsync(ct);
                    await using var command = connection.CreateCommand();
                    command.CommandText = """SELECT toInt32OrNull(extract(engine_full, 'toIntervalDay\\((\\d+)\\)')) FROM system.tables WHERE database = 'otel' AND name = 'otel_metrics_gauge'""";
                    days = await command.ExecuteScalarAsync(ct) is int value ? value : null;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // Left unknown until the next try.
                }
            }
            _known = (days, Stopwatch.GetTimestamp());
            return days;
        }
    }

    /// <summary>
    /// Reads canonical references in one tenant. Every query names the tenant, so another tenant's record is as unknown as one that never was. <c>Gone</c> is an
    /// unknown id that is old enough to have been purged: it is decided by the horizon alone, so it never depends on another tenant's rows.
    /// </summary>
    internal sealed class EvidenceResolver(PlatformDbContext db, IReleases releases, IMetricRetention metrics, IOptions<RetentionOptions> retention, TimeProvider clock) : IEvidenceResolver
    {
        public async Task<IReadOnlyDictionary<EvidenceRef, (EvidenceResolution State, EvidenceRecordDto? Record)>> ResolveAsync(Guid tenantId, IReadOnlyCollection<EvidenceRef> refs, CancellationToken ct)
        {
            var result = new Dictionary<EvidenceRef, (EvidenceResolution State, EvidenceRecordDto? Record)>();
            var now = clock.GetUtcNow();
            foreach (var kind in refs.Distinct().GroupBy(r => r.Kind))
            {
                if (kind.Key == EvidenceRefs.MetricWindowKind)
                {
                    var days = await metrics.GaugeDaysAsync(ct);
                    foreach (var r in kind)
                    {
                        result[r] = await WindowAsync(tenantId, r, days, now, ct);
                    }
                    continue;
                }
                var ids = kind.Select(r => Guid.TryParseExact(r.Id, "D", out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList();
                var found = kind.Key switch
                {
                    "alert" => await AlertsAsync(tenantId, ids, ct),
                    "change" => await ChangesAsync(tenantId, ids, ct),
                    "incident" => await IncidentsAsync(tenantId, ids, ct),
                    "health-transition" => await TransitionsAsync(tenantId, ids, ct),
                    "release" => await ReleasesAsync(tenantId, ids, ct),
                    _ => [],
                };
                foreach (var r in kind)
                {
                    var id = Guid.TryParseExact(r.Id, "D", out var parsed) ? parsed : Guid.Empty;
                    result[r] = found.TryGetValue(id, out var record) ? (EvidenceResolution.Found, record)
                        : (kind.Key == "incident" && IncidentGone(id, now) ? EvidenceResolution.Gone : EvidenceResolution.NotFound, null);
                }
            }
            return result;
        }

        /// <summary>Gone: retention is on and the id was made before the horizon, so the incident, if it ever existed, is past it.</summary>
        private bool IncidentGone(Guid id, DateTimeOffset now) => retention.Value.Enabled && Version7Time(id) < now.AddDays(-retention.Value.IncidentsDays);

        /// <summary>When a version 7 id was made; null for any other id, which is never old.</summary>
        internal static DateTimeOffset? Version7Time(Guid id)
        {
            Span<byte> bytes = stackalloc byte[16];
            id.TryWriteBytes(bytes, bigEndian: true, out _);
            return bytes[6] >> 4 == 7 ? DateTimeOffset.FromUnixTimeMilliseconds(bytes[..6].ToArray().Aggregate(0L, (t, b) => t << 8 | b)) : null;
        }

        private async Task<Dictionary<Guid, EvidenceRecordDto>> AlertsAsync(Guid tenantId, ICollection<Guid> ids, CancellationToken ct)
            => (await db.Alerts.AsNoTracking().Where(a => a.TenantId == tenantId && ids.Contains(a.Id))
                .Select(a => new { a.Id, a.FiredAt, a.BreachStartedAt, a.SubjectKey, a.Severity, a.State }).ToListAsync(ct))
                .ToDictionary(a => a.Id, a => new EvidenceRecordDto("alert", a.Id.ToString("D"), a.FiredAt ?? a.BreachStartedAt, $"Alert on {Clean(a.SubjectKey)}", $"{a.Severity}, {a.State}", new EvidenceLink($"alerts/{a.Id:D}")));

        private async Task<Dictionary<Guid, EvidenceRecordDto>> ChangesAsync(Guid tenantId, ICollection<Guid> ids, CancellationToken ct)
            => (await db.ChangeEvents.AsNoTracking().Where(c => c.TenantId == tenantId && ids.Contains(c.Id))
                .Select(c => new { c.Id, c.OccurredAt, c.Summary, c.Kind, c.Environment }).ToListAsync(ct))
                .ToDictionary(c => c.Id, c => new EvidenceRecordDto("change", c.Id.ToString("D"), c.OccurredAt, Clean(c.Summary), c.Environment is null ? c.Kind.ToString() : $"{c.Kind} in {Clean(c.Environment)}", null));

        private async Task<Dictionary<Guid, EvidenceRecordDto>> IncidentsAsync(Guid tenantId, ICollection<Guid> ids, CancellationToken ct)
            => (await db.Incidents.AsNoTracking().Where(i => i.TenantId == tenantId && ids.Contains(i.Id))
                .Select(i => new { i.Id, i.CreatedAt, i.Title, i.State }).ToListAsync(ct))
                .ToDictionary(i => i.Id, i => new EvidenceRecordDto("incident", i.Id.ToString("D"), i.CreatedAt, Clean(i.Title), i.State.ToString(), new EvidenceLink($"incidents/{i.Id:D}")));

        private async Task<Dictionary<Guid, EvidenceRecordDto>> TransitionsAsync(Guid tenantId, ICollection<Guid> ids, CancellationToken ct)
            => (await db.HealthTransitions.AsNoTracking().Where(t => t.TenantId == tenantId && ids.Contains(t.Id))
                .Select(t => new { t.Id, t.EvaluatedAt, t.FromState, t.ToState, t.ReasonCodes }).ToListAsync(ct))
                .ToDictionary(t => t.Id, t => new EvidenceRecordDto("health-transition", t.Id.ToString("D"), t.EvaluatedAt,
                    $"Health {(t.FromState is { } from ? from.ToString() : "unknown")} to {t.ToState}", t.ReasonCodes.Length == 0 ? null : Clean(string.Join(", ", t.ReasonCodes)), null));

        private async Task<Dictionary<Guid, EvidenceRecordDto>> ReleasesAsync(Guid tenantId, ICollection<Guid> ids, CancellationToken ct)
        {
            var found = new Dictionary<Guid, EvidenceRecordDto>();
            foreach (var id in ids)
            {
                if (await releases.GetAsync(tenantId, id, ct) is { } r)
                {
                    found[id] = new EvidenceRecordDto("release", r.Id.ToString("D"), r.StartedAt, $"{Clean(r.ToVersion)} in {Clean(r.Environment)}", r.State, new EvidenceLink($"services/{r.ServiceId:D}"));
                }
            }
            return found;
        }

        /// <summary>Gone when the window ended before the table's retention (whoever the subject is); found when its subject, a service, a resource or a dependency, is in the tenant.</summary>
        private async Task<(EvidenceResolution, EvidenceRecordDto?)> WindowAsync(Guid tenantId, EvidenceRef r, int? retentionDays, DateTimeOffset now, CancellationToken ct)
        {
            if (EvidenceRefs.ParseMetricWindow(r.Id) is not { } w)
            {
                return (EvidenceResolution.NotFound, null);
            }
            if (retentionDays is { } days && w.To < now.AddDays(-days))
            {
                return (EvidenceResolution.Gone, null);
            }
            return await db.Services.AnyAsync(s => s.TenantId == tenantId && s.Id == w.Subject, ct) || await db.Resources.AnyAsync(x => x.TenantId == tenantId && x.Id == w.Subject, ct)
                || await db.Dependencies.AnyAsync(x => x.TenantId == tenantId && x.Id == w.Subject, ct)
                ? (EvidenceResolution.Found, new EvidenceRecordDto(r.Kind, r.Id, w.To, w.Metric, $"{w.From:u} to {w.To:u}, every {w.Step} s", null))
                : (EvidenceResolution.NotFound, null);
        }

        private static string Clean(string text) => EvidenceSanitizer.Clean(text) ?? "";
    }
}
