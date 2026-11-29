using Juice.Observability.Data;
using Juice.Observability.Rules;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Modules.CoreServices
{
    /// <summary>
    /// <see cref="ICoreCorrelationReads"/>: the platform tenant's placements, changes, names and host health for a module that took correlation over (W-29). The tenant is read from
    /// <c>Platform:TenantKey</c>, never passed in, and every query carries it.
    /// </summary>
    internal sealed class CoreCorrelationReads(PlatformDbContext db, PlatformTenantCache tenant) : ICoreCorrelationReads
    {
        internal const int Max = 500;
        internal static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);

        private static List<Guid> Ids(IReadOnlyCollection<Guid> ids, string what)
        {
            ArgumentNullException.ThrowIfNull(ids);
            if (ids.Count > Max)
            {
                throw new ArgumentException($"At most {Max} {what} in one call.", nameof(ids));
            }
            return [.. ids.Distinct()];
        }

        public async Task<IReadOnlyList<CorePlacement>> PlacementsAsync(IReadOnlyCollection<CoreServiceEnvironment> pairs, CancellationToken ct)
            => (await PlacementsPageAsync(pairs, null, ct)).Items;

        private static int Compare(CorePlacement a, CorePlacement b)
        {
            var c = a.ServiceId.CompareTo(b.ServiceId);
            if (c == 0)
            {
                c = a.EnvironmentId.CompareTo(b.EnvironmentId);
            }
            return c != 0 ? c : a.HostResourceId.CompareTo(b.HostResourceId);
        }

        public async Task<CorePage<CorePlacement>> PlacementsPageAsync(IReadOnlyCollection<CoreServiceEnvironment> pairs, CorePlacement? after, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(pairs);
            if (pairs.Count > Max)
            {
                throw new ArgumentException($"At most {Max} pairs in one call.", nameof(pairs));
            }
            var wanted = pairs.ToHashSet();
            if (wanted.Count == 0)
            {
                return new CorePage<CorePlacement>([], false);
            }
            var services = wanted.Select(p => p.ServiceId).Distinct().ToList();
            var tenantId = await tenant.GetAsync(db, ct);
            var rows = await db.Instances.AsNoTracking()
                .Where(i => i.TenantId == tenantId && services.Contains(i.ServiceId) && i.State == InstanceState.Active && i.HostResourceId != null)
                .Select(i => new { i.ServiceId, i.EnvironmentId, Host = i.HostResourceId!.Value }).Distinct().ToListAsync(ct);
            // Ordered in memory with the same comparer the cursor uses (Guid.CompareTo), so a page ends and the next begins at the same place.
            var ordered = rows.Where(r => wanted.Contains(new CoreServiceEnvironment(r.ServiceId, r.EnvironmentId))).Select(r => new CorePlacement(r.ServiceId, r.EnvironmentId, r.Host)).ToList();
            ordered.Sort(Compare);
            var page = ordered.Where(p => after is null || Compare(p, after) > 0).Take(Max + 1).ToList();
            return new CorePage<CorePlacement>(page.Count > Max ? page[..Max] : page, page.Count > Max);
        }

        public async Task<IReadOnlyList<CoreChange>> RecentChangesAsync(IReadOnlyCollection<Guid> serviceIds, IReadOnlyCollection<Guid> resourceIds, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken ct)
            => (await RecentChangesPageAsync(serviceIds, resourceIds, from, to, limit, null, ct)).Items;

        public async Task<CorePage<CoreChange>> RecentChangesPageAsync(IReadOnlyCollection<Guid> serviceIds, IReadOnlyCollection<Guid> resourceIds, DateTimeOffset from, DateTimeOffset to, int limit, CoreChange? after, CancellationToken ct)
        {
            var services = Ids(serviceIds, "services");
            (from, to) = (from.ToUniversalTime(), to.ToUniversalTime());
            var resources = Ids(resourceIds, "resources");
            if (to < from || to - from > MaxWindow)
            {
                throw new ArgumentException($"The window is at most {MaxWindow.TotalDays:0} days and must not end before it starts.", nameof(from));
            }
            if (limit is < 1 or > Max)
            {
                throw new ArgumentOutOfRangeException(nameof(limit), limit, $"The limit is 1 to {Max}.");
            }
            if (services.Count == 0 && resources.Count == 0)
            {
                return new CorePage<CoreChange>([], false);
            }
            var tenantId = await tenant.GetAsync(db, ct);
            var query = db.ChangeEvents.AsNoTracking()
                .Where(c => c.TenantId == tenantId && c.OccurredAt >= from && c.OccurredAt <= to
                    && ((c.ServiceId != null && services.Contains(c.ServiceId.Value)) || (c.ResourceId != null && resources.Contains(c.ResourceId.Value))));
            if (after is not null)
            {
                var at = after.At.ToUniversalTime();
                var id = after.Id;
                query = query.Where(c => c.OccurredAt < at || (c.OccurredAt == at && c.Id.CompareTo(id) > 0));
            }
            // One more than asked, to know whether the limit cut the answer.
            var rows = await query.OrderByDescending(c => c.OccurredAt).ThenBy(c => c.Id).Take(limit + 1)
                .Select(c => new { c.Id, c.Kind, c.Summary, c.OccurredAt, c.Source, c.ServiceId, c.ResourceId, c.Environment }).ToListAsync(ct);
            return new CorePage<CoreChange>([.. rows.Take(limit).Select(c => new CoreChange(c.Id, c.Kind.ToString(), c.Summary, c.OccurredAt, c.Source, c.ServiceId, c.ResourceId, c.Environment))], rows.Count > limit);
        }

        public async Task<IReadOnlyDictionary<Guid, string>> ServiceNamesAsync(IReadOnlyCollection<Guid> serviceIds, CancellationToken ct)
        {
            var wanted = Ids(serviceIds, "services");
            if (wanted.Count == 0)
            {
                return new Dictionary<Guid, string>();
            }
            var tenantId = await tenant.GetAsync(db, ct);
            return await db.Services.AsNoTracking().Where(s => s.TenantId == tenantId && wanted.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        }

        public async Task<IReadOnlyDictionary<Guid, string>> ResourceNamesAsync(IReadOnlyCollection<Guid> resourceIds, CancellationToken ct)
        {
            var wanted = Ids(resourceIds, "resources");
            if (wanted.Count == 0)
            {
                return new Dictionary<Guid, string>();
            }
            var tenantId = await tenant.GetAsync(db, ct);
            return await db.Resources.AsNoTracking().Where(r => r.TenantId == tenantId && wanted.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.DisplayName, ct);
        }

        public async Task<IReadOnlyList<CoreResourceHealth>> ResourceHealthAsync(IReadOnlyCollection<Guid> resourceIds, CancellationToken ct)
        {
            var wanted = Ids(resourceIds, "resources");
            if (wanted.Count == 0)
            {
                return [];
            }
            var tenantId = await tenant.GetAsync(db, ct);
            var rows = await db.HealthSnapshots.AsNoTracking()
                .Where(h => h.TenantId == tenantId && h.SubjectType == HealthSubject.Host && h.EnvironmentId == null && wanted.Contains(h.SubjectId))
                .Select(h => new { h.SubjectId, h.State, h.EvaluatedAt, h.LastEvidenceAt }).ToListAsync(ct);
            return [.. rows.GroupBy(r => r.SubjectId).Select(g => g.OrderByDescending(r => r.EvaluatedAt).First()).OrderBy(r => r.SubjectId)
                .Select(r => new CoreResourceHealth(r.SubjectId, r.State.ToString()) { EvaluatedAt = r.EvaluatedAt, LastEvidenceAt = r.LastEvidenceAt })];
        }
    }
}
