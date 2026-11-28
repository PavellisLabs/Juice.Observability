using System.Globalization;
using Juice.Observability.Api.Evidence;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Integrations.Views
{
    /// <summary>
    /// The mappings of external references to a core subject, as an evidence section. Read-only, tenant-filtered on every query, at most 50 items (newest sighting
    /// first), superseded mappings left out. Everything a plugin wrote is cleaned to plain text here again (the sinks checked it on the way in).
    /// </summary>
    internal abstract class RefsContributor(IntegrationsDbContext integrations, TimeProvider clock)
    {
        public const string Note = "Reported by integrations; external text, not verified.";

        protected async Task<EvidenceSection?> SectionAsync(Guid tenantId, Func<IQueryable<EntityMapping>, IQueryable<EntityMapping>> subjects, CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            var rows = await subjects(integrations.Mappings.AsNoTracking().Where(m => m.TenantId == tenantId && m.SupersededAt == null))
                .Join(integrations.ExternalRefs.AsNoTracking().Where(r => r.TenantId == tenantId), m => m.ExternalRefId, r => r.Id, (m, r) => new { m, r })
                // The reference's instance is this tenant's too: a row in this tenant that names another tenant's instance shows nothing (and links nowhere).
                .Where(x => integrations.Instances.Any(i => i.Id == x.r.InstanceId && i.TenantId == tenantId))
                .OrderByDescending(x => x.r.LastSeen).ThenBy(x => x.m.Id)
                .Take(EvidenceSanitizer.MaxItems)
                .Select(x => new { x.r.Id, x.r.InstanceId, x.r.Kind, x.r.DisplayName, x.r.StaleAt, x.m.Basis, x.m.Confidence, x.m.Evidence })
                .ToListAsync(ct);
            if (rows.Count == 0)
            {
                return null;
            }
            var items = rows.Select(x =>
            {
                var stale = x.StaleAt <= now;
                // An Inferred mapping never shows as its basis alone: its confidence and its evidence come with it.
                var value = x.Basis == StoredBasis.Inferred
                    ? $"inferred, confidence {Math.Round(x.Confidence * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)} %: {EvidenceSanitizer.Clean(x.Evidence)}"
                    : x.Basis.ToString().ToLowerInvariant();
                if (stale)
                {
                    value += $"; stale since {x.StaleAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
                }
                return new EvidenceItem($"{EvidenceSanitizer.Clean(x.Kind)} · {EvidenceSanitizer.Clean(x.DisplayName)}", value, null,
                    new EvidenceLink($"integrations/{x.InstanceId}/refs/{x.Id}"), stale ? "warning" : null);
            }).ToList();
            return new EvidenceSection("Integration references", items, Note);
        }
    }

    /// <summary>The mappings to a service and to its instances.</summary>
    internal sealed class ServiceRefsContributor(IntegrationsDbContext integrations, PlatformDbContext core, TimeProvider clock) : RefsContributor(integrations, clock), IEvidenceContributor
    {
        public string Key => "integrations.service-refs";

        public EvidenceTarget Target => EvidenceTarget.Service;

        public async Task<EvidenceSection?> ContributeAsync(EvidenceContext context, CancellationToken ct)
        {
            var service = context.SubjectId;
            var instances = await core.Instances.AsNoTracking().Where(i => i.TenantId == context.TenantId && i.ServiceId == service).Select(i => i.Id).ToListAsync(ct);
            return await SectionAsync(context.TenantId, q => q.Where(m => m.SubjectType == MappingSubject.Service && m.SubjectId == service
                || m.SubjectType == MappingSubject.ServiceInstance && instances.Contains(m.SubjectId)), ct);
        }
    }

    /// <summary>The mappings to a resource that is not a service.</summary>
    internal sealed class ResourceRefsContributor(IntegrationsDbContext integrations, TimeProvider clock) : RefsContributor(integrations, clock), IEvidenceContributor
    {
        public string Key => "integrations.resource-refs";

        public EvidenceTarget Target => EvidenceTarget.Resource;

        public Task<EvidenceSection?> ContributeAsync(EvidenceContext context, CancellationToken ct)
        {
            var resource = context.SubjectId;
            return SectionAsync(context.TenantId, q => q.Where(m => m.SubjectType == MappingSubject.Resource && m.SubjectId == resource), ct);
        }
    }
}
