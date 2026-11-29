using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>The core entities a batch names that exist in the instance's tenant (and nothing else): the keys that matched, with their ids.</summary>
    internal sealed record ResolvedEntities(IReadOnlyDictionary<CoreEntityRef, Guid> Entities, IReadOnlyDictionary<string, Guid> Environments)
    {
        public static ResolvedEntities None { get; } = new(new Dictionary<CoreEntityRef, Guid>(), new Dictionary<string, Guid>());

        public bool TryGet(CoreEntityRef entity, out Guid id) => Entities.TryGetValue(entity, out id);

        public Guid? Environment(string? key) => key is not null && Environments.TryGetValue(key.ToLowerInvariant(), out var id) ? id : null;
    }

    /// <summary>
    /// Turns the natural keys a plugin named into ids (decision 2), reading the core's tables with the instance's tenant in every query. It only reads: a key that
    /// matches nothing is left out, and nothing is ever created for it. A retired service doesn't resolve.
    /// </summary>
    internal static class RefResolver
    {
        public static async Task<ResolvedEntities> ResolveAsync(PlatformDbContext db, Guid tenantId, SinkBatch batch, CancellationToken ct)
        {
            var wanted = new HashSet<CoreEntityRef>();
            var environmentKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mapping in batch.Mappings)
            {
                wanted.Add(mapping.Subject);
            }
            foreach (var change in batch.Changes)
            {
                if (change.Subject is { } subject)
                {
                    wanted.Add(subject);
                }
            }
            foreach (var relationship in batch.Relationships)
            {
                wanted.Add(relationship.Source);
                wanted.Add(relationship.Target);
                if (relationship.Environment is { } environment)
                {
                    environmentKeys.Add(environment.ToLowerInvariant());
                }
            }
            if (wanted.Count == 0)
            {
                return ResolvedEntities.None;
            }
            foreach (var entity in wanted)
            {
                if (entity.Kind == CoreEntityKind.Environment)
                {
                    environmentKeys.Add(entity.Key!.ToLowerInvariant());
                }
                else if (entity.Kind == CoreEntityKind.ServiceInstance)
                {
                    environmentKeys.Add(entity.EnvironmentKey!.ToLowerInvariant());
                }
            }

            var found = new Dictionary<CoreEntityRef, Guid>();

            // Services (not retired): by name, then matched on namespace.
            var serviceNames = wanted.Where(e => e.Kind is CoreEntityKind.Service or CoreEntityKind.ServiceInstance).Select(e => e.Name!).Distinct().ToList();
            var services = new Dictionary<(string, string), Guid>();
            if (serviceNames.Count > 0)
            {
                foreach (var s in await db.Services.AsNoTracking().Where(s => s.TenantId == tenantId && s.RetiredAt == null && serviceNames.Contains(s.Name))
                    .Select(s => new { s.Id, s.Namespace, s.Name }).ToListAsync(ct))
                {
                    services[(s.Namespace, s.Name)] = s.Id;
                }
            }

            var environments = new Dictionary<string, Guid>(StringComparer.Ordinal);
            if (environmentKeys.Count > 0)
            {
                var keys = environmentKeys.ToList();
                foreach (var e in await db.Environments.AsNoTracking().Where(e => e.TenantId == tenantId && keys.Contains(e.Key)).Select(e => new { e.Id, e.Key }).ToListAsync(ct))
                {
                    environments[e.Key.ToLowerInvariant()] = e.Id;
                }
            }

            var resourceKeys = wanted.Where(e => e.Kind == CoreEntityKind.Resource).Select(e => e.Key!).Distinct().ToList();
            var resources = new Dictionary<(ResourceType, string), Guid>();
            if (resourceKeys.Count > 0)
            {
                foreach (var r in await db.Resources.AsNoTracking().Where(r => r.TenantId == tenantId && resourceKeys.Contains(r.Key)).Select(r => new { r.Id, r.Type, r.Key }).ToListAsync(ct))
                {
                    resources[(r.Type, r.Key)] = r.Id;
                }
            }

            var applicationKeys = wanted.Where(e => e.Kind == CoreEntityKind.Application).Select(e => e.Key!).Distinct().ToList();
            var applications = new Dictionary<string, Guid>(StringComparer.Ordinal);
            if (applicationKeys.Count > 0)
            {
                foreach (var a in await db.Applications.AsNoTracking().Where(a => a.TenantId == tenantId && applicationKeys.Contains(a.Key)).Select(a => new { a.Id, a.Key }).ToListAsync(ct))
                {
                    applications[a.Key] = a.Id;
                }
            }

            // Service instances: the service, the environment and the instance key, all in the tenant.
            var wantedInstances = wanted.Where(e => e.Kind == CoreEntityKind.ServiceInstance).ToList();
            var instances = new Dictionary<(Guid, Guid, string), Guid>();
            if (wantedInstances.Count > 0)
            {
                var serviceIds = wantedInstances.Select(e => services.GetValueOrDefault((e.ServiceNamespace!, e.Name!))).Where(id => id != Guid.Empty).Distinct().ToList();
                var environmentIds = environments.Values.ToList();
                var instanceKeys = wantedInstances.Select(e => e.InstanceKey!).Distinct().ToList();
                if (serviceIds.Count > 0 && environmentIds.Count > 0)
                {
                    foreach (var i in await db.Instances.AsNoTracking().Where(i => i.TenantId == tenantId && serviceIds.Contains(i.ServiceId) && environmentIds.Contains(i.EnvironmentId)
                        && instanceKeys.Contains(i.InstanceKey)).Select(i => new { i.Id, i.ServiceId, i.EnvironmentId, i.InstanceKey }).ToListAsync(ct))
                    {
                        instances[(i.ServiceId, i.EnvironmentId, i.InstanceKey)] = i.Id;
                    }
                }
            }

            foreach (var entity in wanted)
            {
                Guid id;
                var ok = entity.Kind switch
                {
                    CoreEntityKind.Service => services.TryGetValue((entity.ServiceNamespace!, entity.Name!), out id),
                    CoreEntityKind.Resource => resources.TryGetValue((Enum.Parse<ResourceType>(entity.ResourceType!.Value.ToString()), entity.Key!), out id),
                    CoreEntityKind.Environment => environments.TryGetValue(entity.Key!.ToLowerInvariant(), out id),
                    CoreEntityKind.Application => applications.TryGetValue(entity.Key!, out id),
                    _ => ResolveInstance(entity, out id),
                };
                if (ok)
                {
                    found[entity] = id;
                }
            }
            return new ResolvedEntities(found, environments);

            bool ResolveInstance(CoreEntityRef entity, out Guid id)
            {
                id = Guid.Empty;
                return services.TryGetValue((entity.ServiceNamespace!, entity.Name!), out var service)
                    && environments.TryGetValue(entity.EnvironmentKey!.ToLowerInvariant(), out var environment)
                    && instances.TryGetValue((service, environment, entity.InstanceKey!), out id);
            }
        }
    }
}
