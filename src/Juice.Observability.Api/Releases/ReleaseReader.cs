using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Releases
{
    /// <summary>
    /// <see cref="IReleases"/> over the change events of one tenant (see <see cref="ReleaseGrouping"/>). A run is read with <see cref="Lookback"/> of changes before the
    /// window, so one that began just before it keeps its start and id; a run that has been quiet longer than that reads as starting at its first change in range.
    /// </summary>
    internal sealed class ReleaseReader(PlatformDbContext db, TimeProvider clock, int maxChanges = ReleaseReader.MaxChanges) : IReleases
    {
        public static readonly TimeSpan Lookback = TimeSpan.FromDays(30);

        private IQueryable<ChangeEvent> Changes(Guid tenantId)
            => db.ChangeEvents.AsNoTracking().Where(c => c.TenantId == tenantId && (c.Kind == ChangeKind.Deployment || c.Kind == ChangeKind.Version)
                && c.ServiceId != null && c.Environment != null && c.ToVersion != null);

        public async Task<IReadOnlyList<Release>> ListAsync(Guid tenantId, Guid? serviceId, string? environment, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        {
            var floor = from - Lookback;
            var query = Changes(tenantId).Where(c => c.OccurredAt >= floor);
            // The next run decides a run's end state, so changes are read up to a margin past the window; a window that reaches the present needs no bound.
            var ceiling = to + Lookback;
            if (ceiling < clock.GetUtcNow()) query = query.Where(c => c.OccurredAt <= ceiling);
            if (serviceId is { } service) query = query.Where(c => c.ServiceId == service);
            if (!string.IsNullOrEmpty(environment))
            {
                var key = environment.ToLowerInvariant();
                query = query.Where(c => c.Environment == key);
            }
            return (await BuildAsync(tenantId, query, ct)).Where(r => r.StartedAt >= from && r.StartedAt <= to).OrderByDescending(r => r.StartedAt).ToList();
        }

        public async Task<Release?> GetAsync(Guid tenantId, Guid releaseId, CancellationToken ct)
        {
            var first = await Changes(tenantId).Where(c => c.Id == releaseId).Select(c => new { c.ServiceId, c.Environment, c.OccurredAt }).SingleOrDefaultAsync(ct);
            if (first is null)
            {
                return null;
            }
            var floor = first.OccurredAt - Lookback;
            var key = first.Environment!.ToLowerInvariant();
            var query = Changes(tenantId).Where(c => c.ServiceId == first.ServiceId && c.Environment == key && c.OccurredAt >= floor);
            return (await BuildAsync(tenantId, query, ct)).SingleOrDefault(r => r.Id == releaseId);
        }

        /// <summary>Most changes one read groups: the newest of them, so a very busy tenant costs a bounded read and the newest runs stay whole.</summary>
        public const int MaxChanges = 20_000;

        private async Task<List<Release>> BuildAsync(Guid tenantId, IQueryable<ChangeEvent> query, CancellationToken ct)
        {
            var changes = (await query.OrderByDescending(c => c.OccurredAt).Take(maxChanges).Select(c => new { c.Id, c.ServiceId, c.Environment, c.FromVersion, c.ToVersion, c.OccurredAt }).ToListAsync(ct))
                .Select(c => new ReleaseChange(c.Id, c.ServiceId!.Value, c.Environment!, c.FromVersion, c.ToVersion!, c.OccurredAt)).ToList();
            var services = changes.Select(c => c.ServiceId).Distinct().ToList();
            var instances = await db.Instances.AsNoTracking().Where(i => i.TenantId == tenantId && i.State == InstanceState.Active && services.Contains(i.ServiceId))
                .Join(db.Environments.Where(e => e.TenantId == tenantId), i => i.EnvironmentId, e => e.Id, (i, e) => new ReleaseInstance(i.ServiceId, e.Key, i.ServiceVersion, i.FirstSeen))
                .ToListAsync(ct);
            return ReleaseGrouping.Build(changes, instances, clock.GetUtcNow());
        }
    }
}
