using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Discovery
{
    /// <summary>
    /// Creates environments without racing: discovery and the rule evaluator can both meet a new environment at the same time, and neither may fail
    /// on the other's row. The insert is <c>ON CONFLICT (tenant_id, key) DO NOTHING</c>, then the rows are read back.
    /// </summary>
    public static class EnvironmentStore
    {
        /// <summary>
        /// Makes sure each key (already normalized) has an environment in the tenant, and returns the stored rows (tracked), whoever created them.
        /// Runs in the context's current transaction, if any.
        /// </summary>
        public static async Task<Dictionary<string, DeploymentEnvironment>> EnsureAsync(PlatformDbContext db, Guid tenantId,
            IReadOnlyCollection<string> keys, DateTimeOffset at, CancellationToken cancellationToken)
        {
            if (keys.Count == 0) return [];
            var existing = await db.Environments.Where(e => e.TenantId == tenantId && keys.Contains(e.Key)).ToDictionaryAsync(e => e.Key, cancellationToken);
            // In key order, so two callers inserting overlapping sets take their locks in the same order and cannot deadlock.
            var missing = keys.Distinct().Order(StringComparer.Ordinal).Where(k => !existing.ContainsKey(k)).ToList();
            foreach (var key in missing)
            {
                var id = Guid.CreateVersion7();
                var type = Normalizer.EnvironmentTypeOf(key).ToString();
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO environments (id, tenant_id, key, type, first_seen, last_seen) VALUES ({id}, {tenantId}, {key}, {type}, {at}, {at})
                    ON CONFLICT (tenant_id, key) DO NOTHING
                    """, cancellationToken);
            }
            if (missing.Count > 0)
            {
                foreach (var e in await db.Environments.Where(e => e.TenantId == tenantId && missing.Contains(e.Key)).ToListAsync(cancellationToken))
                {
                    existing[e.Key] = e;
                }
            }
            return existing;
        }
    }
}
