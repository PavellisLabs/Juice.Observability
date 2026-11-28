using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Integrations.Views
{
    /// <summary>
    /// The relationship evidence plugins reported, for the topology: this tenant's, not stale, for the environment or with none, newest first. An edge whose service
    /// or target is retired, missing or another tenant's is skipped here (so the cap counts only edges that can be drawn). Reads only; never <c>dependencies</c>.
    /// </summary>
    internal sealed class IntegrationTopologyEdges(IntegrationsDbContext integrations, PlatformDbContext core, TimeProvider clock) : ITopologyEdgeSource
    {
        private const int MaxPages = 5;

        public async Task<TopologySourceEdges> EdgesAsync(Guid tenantId, Guid? environmentId, int max, CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            var query = integrations.Relationships.AsNoTracking().Where(e => e.TenantId == tenantId && e.StaleAt > now
                && (environmentId == null || e.EnvironmentId == null || e.EnvironmentId == environmentId))
                .OrderByDescending(e => e.LastSeen).ThenBy(e => e.Id);
            var result = new List<TopologySourceEdge>();
            // A page is one more than the cap, so a full set of edges that fit is told from one that was cut.
            var pageSize = max + 1;
            var scanCut = false;
            for (var page = 0; page < MaxPages && result.Count <= max; page++)
            {
                var rows = await query.Skip(page * pageSize).Take(pageSize).ToListAsync(ct);
                if (rows.Count == 0)
                {
                    scanCut = false;
                    break;
                }
                var serviceIds = rows.Select(r => r.SourceServiceId).Concat(rows.Where(r => r.TargetServiceId is not null).Select(r => r.TargetServiceId!.Value)).Distinct().ToList();
                var resourceIds = rows.Where(r => r.TargetResourceId is not null).Select(r => r.TargetResourceId!.Value).Distinct().ToList();
                var services = (await core.Services.AsNoTracking().Where(s => s.TenantId == tenantId && s.RetiredAt == null && serviceIds.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct)).ToHashSet();
                var resources = (await core.Resources.AsNoTracking().Where(r => r.TenantId == tenantId && resourceIds.Contains(r.Id)).Select(r => r.Id).ToListAsync(ct)).ToHashSet();
                var valid = rows.Where(r => services.Contains(r.SourceServiceId)
                    && (r.TargetServiceId is { } s ? services.Contains(s) : r.TargetResourceId is { } t && resources.Contains(t))).ToList();
                var instanceIds = valid.Select(r => r.InstanceId).Distinct().ToList();
                var names = await integrations.Instances.AsNoTracking().Where(i => i.TenantId == tenantId && instanceIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.Name, ct);
                foreach (var r in valid.Where(r => names.ContainsKey(r.InstanceId)))
                {
                    var relation = r.Relation.ToString();
                    result.Add(new TopologySourceEdge(r.Id, r.SourceServiceId, char.ToLowerInvariant(relation[0]) + relation[1..], r.TargetServiceId,
                        r.TargetResourceId, r.InstanceId, names[r.InstanceId], r.Evidence, r.FirstSeen, r.LastSeen));
                }
                scanCut = rows.Count == pageSize;
                if (rows.Count < pageSize)
                {
                    break;
                }
            }
            // Cut when more than the cap was found, or when the scan stopped at its page limit with rows left (it can no longer say whether more edges would have shown).
            return new TopologySourceEdges(result.Take(max).ToList(), result.Count > max || scanCut);
        }
    }
}
