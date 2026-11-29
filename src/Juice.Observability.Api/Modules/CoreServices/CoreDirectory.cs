using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules;
using Juice.Observability.Signals;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Modules.CoreServices
{
    /// <summary>
    /// <see cref="ICoreDirectory"/>: the platform tenant's services and environments, and nothing of another tenant's (W-28). The tenant is read from
    /// <c>Platform:TenantKey</c>, never passed in, and every query carries it.
    /// </summary>
    internal sealed class CoreDirectory(PlatformDbContext db, PlatformTenantCache tenant, SignalPacks packs) : ICoreDirectory
    {
        internal const int MaxNames = 500;

        public Guid PlatformTenantId => tenant.Get(db);

        public string TenantKey => tenant.Key;

        public bool JuiceSignalPack => packs.Juice;

        public async Task<IReadOnlyList<CoreService>> ServicesByNameAsync(IReadOnlyCollection<string> names, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(names);
            if (names.Count > MaxNames)
            {
                throw new ArgumentException($"At most {MaxNames} names in one call.", nameof(names));
            }
            var wanted = names.Where(n => !string.IsNullOrEmpty(n)).Select(ClickHouseTelemetrySource.SplitService).ToHashSet();
            if (wanted.Count == 0)
            {
                return [];
            }
            var tenantId = await tenant.GetAsync(db, ct);
            var simple = wanted.Select(w => w.Name).Distinct().ToList();
            // By name in the query, then the pair exactly: a name with no namespace is the service with an empty one, not any service of that name.
            var found = await db.Services.AsNoTracking().Where(s => s.TenantId == tenantId && simple.Contains(s.Name)).Select(s => new { s.Id, s.Namespace, s.Name }).ToListAsync(ct);
            return [.. found.Where(s => wanted.Contains((s.Namespace, s.Name))).OrderBy(s => s.Namespace, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal)
                .Select(s => new CoreService(s.Id, s.Namespace, s.Name))];
        }

        public async Task<IReadOnlyDictionary<string, Guid>> EnvironmentsByKeyAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(keys);
            if (keys.Count > MaxNames)
            {
                throw new ArgumentException($"At most {MaxNames} keys in one call.", nameof(keys));
            }
            var wanted = keys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal).ToList();
            if (wanted.Count == 0)
            {
                return new Dictionary<string, Guid>();
            }
            var tenantId = await tenant.GetAsync(db, ct);
            return await db.Environments.AsNoTracking().Where(e => e.TenantId == tenantId && wanted.Contains(e.Key)).ToDictionaryAsync(e => e.Key, e => e.Id, StringComparer.Ordinal, ct);
        }
    }
}
