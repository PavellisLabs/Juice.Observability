using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>
    /// The purge of references, mappings and relationship evidence (decision 5), run by the leased worker at most once per <c>RefSweepInterval</c>. A row is
    /// marked stale first and kept; it goes only after <c>RefRetention</c>. Each table gives up at most <see cref="Batch"/> rows per pass, so a large backlog is
    /// worked off over several passes. With nothing stored it is one query.
    /// </summary>
    internal sealed class IntegrationRefSweeper(IntegrationsDbContext db, PlatformDbContext platform, Health.IntegrationHealthState state, IOptions<IntegrationsOptions> options, TimeProvider clock)
    {
        public const int Batch = 1000;

        /// <summary>True when it looked at the tables: not yet due, or nothing stored, is false.</summary>
        public async Task<bool> SweepIfDueAsync(CancellationToken ct)
        {
            var settings = options.Value;
            var now = clock.GetUtcNow();
            var sweep = state.Sweep;
            lock (sweep)
            {
                if (sweep.Last is { } last && now - last < settings.RefSweepInterval)
                {
                    return false;
                }
                sweep.Last = now;
            }
            // One indexed query when there is nothing to look after: any row of the two tables that carry the retention.
            var any = await db.Database.SqlQuery<bool>(
                $"SELECT EXISTS (SELECT 1 FROM integrations.external_refs) OR EXISTS (SELECT 1 FROM integrations.relationship_evidence) AS \"Value\"").SingleAsync(ct);
            Interlocked.Increment(ref sweep.Gates);
            if (!any)
            {
                return false;
            }
            Interlocked.Increment(ref sweep.Purges);
            var cutoff = now - settings.RefRetention;
            // The rows are taken in id order, the order a run's commit locks references in, and a row that is locked right now (a run is refreshing it) is skipped,
            // so the purge never waits on a commit and the two can't deadlock. The test on the date is made again on the locked row: one refreshed meanwhile stays.
            await db.Database.ExecuteSqlAsync($"""
                WITH doomed AS (SELECT id FROM integrations.external_refs WHERE stale_at < {cutoff} ORDER BY id LIMIT {Batch} FOR UPDATE SKIP LOCKED)
                DELETE FROM integrations.external_refs r USING doomed WHERE r.id = doomed.id AND r.stale_at < {cutoff}
                """, ct);
            await db.Database.ExecuteSqlAsync($"""
                WITH doomed AS (SELECT id FROM integrations.relationship_evidence WHERE stale_at < {cutoff} ORDER BY id LIMIT {Batch} FOR UPDATE SKIP LOCKED)
                DELETE FROM integrations.relationship_evidence r USING doomed WHERE r.id = doomed.id AND r.stale_at < {cutoff}
                """, ct);
            await db.Database.ExecuteSqlAsync($"""
                WITH doomed AS (SELECT id FROM integrations.entity_mappings WHERE superseded_at < {cutoff} ORDER BY id LIMIT {Batch} FOR UPDATE SKIP LOCKED)
                DELETE FROM integrations.entity_mappings m USING doomed WHERE m.id = doomed.id AND m.superseded_at < {cutoff}
                """, ct);
            await SweepMappingSubjectsAsync(sweep, ct);
            await SweepEdgeEndpointsAsync(sweep, ct);
            return true;
        }

        /// <summary>A window of mappings (after the last pass's), those whose core entity no longer exists in their tenant are removed.</summary>
        private async Task SweepMappingSubjectsAsync(SweepState sweep, CancellationToken ct)
        {
            var after = sweep.MappingCursor;
            var window = await db.Mappings.AsNoTracking().Where(m => m.Id.CompareTo(after) > 0).OrderBy(m => m.Id).Take(Batch)
                .Select(m => new { m.Id, m.TenantId, m.SubjectType, m.SubjectId }).ToListAsync(ct);
            sweep.MappingCursor = window.Count < Batch ? Guid.Empty : window[^1].Id;
            var gone = new List<Guid>();
            foreach (var group in window.GroupBy(m => m.SubjectType))
            {
                var ids = group.Select(m => m.SubjectId).Distinct().ToList();
                var existing = await ExistingAsync(group.Key, ids, ct);
                gone.AddRange(group.Where(m => !existing.Contains((m.SubjectId, m.TenantId))).Select(m => m.Id));
            }
            if (gone.Count > 0)
            {
                // Locked rows (a commit is refreshing them) are skipped, as in the purge above. Unlike the date-based purge, a skipped row is not found by the next pass: the window has moved on, so it is
                // looked at again when the cursor comes round to it (about rows/Batch intervals later). That is late, not lost: the row is only waiting for a subject that is gone.
                var ids = gone.ToArray();
                await db.Database.ExecuteSqlAsync($"""
                    WITH doomed AS (SELECT id FROM integrations.entity_mappings WHERE id = ANY({ids}) ORDER BY id FOR UPDATE SKIP LOCKED)
                    DELETE FROM integrations.entity_mappings m USING doomed WHERE m.id = doomed.id
                    """, ct);
            }
        }

        /// <summary>The same for relationship evidence: its source and its target must still exist in the tenant.</summary>
        private async Task SweepEdgeEndpointsAsync(SweepState sweep, CancellationToken ct)
        {
            var after = sweep.EdgeCursor;
            var window = await db.Relationships.AsNoTracking().Where(r => r.Id.CompareTo(after) > 0).OrderBy(r => r.Id).Take(Batch)
                .Select(r => new { r.Id, r.TenantId, r.SourceServiceId, r.TargetServiceId, r.TargetResourceId }).ToListAsync(ct);
            sweep.EdgeCursor = window.Count < Batch ? Guid.Empty : window[^1].Id;
            if (window.Count == 0)
            {
                return;
            }
            var services = await ExistingAsync(MappingSubject.Service, window.SelectMany(r => new[] { r.SourceServiceId, r.TargetServiceId ?? Guid.Empty }).Where(i => i != Guid.Empty).Distinct().ToList(), ct);
            var resources = await ExistingAsync(MappingSubject.Resource, window.Where(r => r.TargetResourceId != null).Select(r => r.TargetResourceId!.Value).Distinct().ToList(), ct);
            var gone = window.Where(r => !services.Contains((r.SourceServiceId, r.TenantId))
                || (r.TargetServiceId is { } s && !services.Contains((s, r.TenantId)))
                || (r.TargetResourceId is { } t && !resources.Contains((t, r.TenantId)))).Select(r => r.Id).ToList();
            if (gone.Count > 0)
            {
                var ids = gone.ToArray();
                await db.Database.ExecuteSqlAsync($"""
                    WITH doomed AS (SELECT id FROM integrations.relationship_evidence WHERE id = ANY({ids}) ORDER BY id FOR UPDATE SKIP LOCKED)
                    DELETE FROM integrations.relationship_evidence r USING doomed WHERE r.id = doomed.id
                    """, ct);
            }
        }

        /// <summary>The (id, tenant) pairs of the core entities that exist: a retired service still does. A subject in another tenant doesn't count.</summary>
        private async Task<HashSet<(Guid Id, Guid TenantId)>> ExistingAsync(MappingSubject type, List<Guid> ids, CancellationToken ct)
        {
            if (ids.Count == 0)
            {
                return [];
            }
            var rows = type switch
            {
                MappingSubject.Service => await platform.Services.AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.TenantId }).ToListAsync(ct),
                MappingSubject.ServiceInstance => await platform.Instances.AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.TenantId }).ToListAsync(ct),
                MappingSubject.Resource => await platform.Resources.AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.TenantId }).ToListAsync(ct),
                MappingSubject.Environment => await platform.Environments.AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.TenantId }).ToListAsync(ct),
                _ => await platform.Applications.AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.TenantId }).ToListAsync(ct),
            };
            return rows.Select(r => (r.Id, r.TenantId)).ToHashSet();
        }
    }

    /// <summary>Where the sweep got to on this replica: when it last ran, and how far its two windows have read.</summary>
    internal sealed class SweepState
    {
        public DateTimeOffset? Last;
        public Guid MappingCursor;
        public Guid EdgeCursor;

        /// <summary>Looks at the tables (one query each) and purges that went on to delete or scan: what a test reads to see that an empty install costs one query.</summary>
        public int Gates, Purges;
    }
}
