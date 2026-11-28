using System.Text.Json;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>A mapping as the API shows it: the basis in lower case, a subject type in camel case, the subject's name when it still exists.</summary>
    internal sealed record MappingDto(Guid Id, string SubjectType, Guid SubjectId, string? SubjectName, string Basis, double Confidence, string Evidence, string CreatedBy,
        DateTimeOffset FirstSeen, DateTimeOffset LastSeen, DateTimeOffset? SupersededAt);

    /// <summary>
    /// A reference with its mappings: active ones, and in the detail the last 20 superseded. Every text is the plugin's (or an admin's note) and is shown as text only.
    /// </summary>
    internal sealed record ExternalRefDto(Guid Id, Guid InstanceId, string? InstanceName, string Kind, string ExternalId, string DisplayName, IReadOnlyDictionary<string, string> Attributes,
        DateTimeOffset FirstSeen, DateTimeOffset LastSeen, DateTimeOffset StaleAt, bool Stale, IReadOnlyList<MappingDto> Mappings, string Etag);

    internal sealed record DeclareMappingRequest(Guid? SubjectId, string? Note);

    internal static class RefMapping
    {
        public static string Etag(ExternalRef r) => $"\"{r.RowVersion}\"";

        public static string Lower(string name) => char.ToLowerInvariant(name[0]) + name[1..];

        /// <summary>The route's subject type (case does not matter): one of the five, never a number.</summary>
        public static bool TryParseSubject(string? text, out MappingSubject subject)
        {
            subject = default;
            return !string.IsNullOrEmpty(text) && !char.IsDigit(text[0]) && Enum.TryParse(text, true, out subject) && Enum.IsDefined(subject);
        }

        public static string Basis(StoredBasis basis) => basis.ToString().ToLowerInvariant();

        /// <summary>The names of the subjects that still exist in the tenant (a missing one has no entry): one query per type, never across tenants.</summary>
        public static async Task<Dictionary<(MappingSubject, Guid), string>> NamesAsync(PlatformDbContext platform, Guid tenantId, IEnumerable<EntityMapping> mappings, CancellationToken ct)
        {
            var names = new Dictionary<(MappingSubject, Guid), string>();
            foreach (var group in mappings.GroupBy(m => m.SubjectType))
            {
                var ids = group.Select(m => m.SubjectId).Distinct().ToList();
                switch (group.Key)
                {
                    case MappingSubject.Service:
                        foreach (var s in await platform.Services.AsNoTracking().Where(s => s.TenantId == tenantId && ids.Contains(s.Id)).Select(s => new { s.Id, s.Namespace, s.Name }).ToListAsync(ct))
                        {
                            names[(group.Key, s.Id)] = s.Namespace.Length == 0 ? s.Name : $"{s.Namespace}/{s.Name}";
                        }
                        break;
                    case MappingSubject.ServiceInstance:
                        var instances = await platform.Instances.AsNoTracking().Where(i => i.TenantId == tenantId && ids.Contains(i.Id)).Select(i => new { i.Id, i.ServiceId, i.InstanceKey }).ToListAsync(ct);
                        var serviceIds = instances.Select(i => i.ServiceId).Distinct().ToList();
                        var services = await platform.Services.AsNoTracking().Where(s => s.TenantId == tenantId && serviceIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
                        foreach (var i in instances)
                        {
                            names[(group.Key, i.Id)] = $"{services.GetValueOrDefault(i.ServiceId, "?")}/{i.InstanceKey}";
                        }
                        break;
                    case MappingSubject.Resource:
                        foreach (var r in await platform.Resources.AsNoTracking().Where(r => r.TenantId == tenantId && ids.Contains(r.Id)).Select(r => new { r.Id, r.DisplayName }).ToListAsync(ct))
                        {
                            names[(group.Key, r.Id)] = r.DisplayName;
                        }
                        break;
                    case MappingSubject.Environment:
                        foreach (var e in await platform.Environments.AsNoTracking().Where(e => e.TenantId == tenantId && ids.Contains(e.Id)).Select(e => new { e.Id, e.Key }).ToListAsync(ct))
                        {
                            names[(group.Key, e.Id)] = e.Key;
                        }
                        break;
                    default:
                        foreach (var a in await platform.Applications.AsNoTracking().Where(a => a.TenantId == tenantId && ids.Contains(a.Id)).Select(a => new { a.Id, a.DisplayName }).ToListAsync(ct))
                        {
                            names[(group.Key, a.Id)] = a.DisplayName;
                        }
                        break;
                }
            }
            return names;
        }

        /// <summary>True when the entity exists in the tenant: what a Declared mapping's subject must satisfy.</summary>
        public static Task<bool> ExistsAsync(PlatformDbContext platform, Guid tenantId, MappingSubject type, Guid id, CancellationToken ct) => type switch
        {
            MappingSubject.Service => platform.Services.AnyAsync(e => e.TenantId == tenantId && e.Id == id, ct),
            MappingSubject.ServiceInstance => platform.Instances.AnyAsync(e => e.TenantId == tenantId && e.Id == id, ct),
            MappingSubject.Resource => platform.Resources.AnyAsync(e => e.TenantId == tenantId && e.Id == id, ct),
            MappingSubject.Environment => platform.Environments.AnyAsync(e => e.TenantId == tenantId && e.Id == id, ct),
            _ => platform.Applications.AnyAsync(e => e.TenantId == tenantId && e.Id == id, ct),
        };

        public static MappingDto ToDto(EntityMapping m, IReadOnlyDictionary<(MappingSubject, Guid), string> names)
            => new(m.Id, Lower(m.SubjectType.ToString()), m.SubjectId, names.GetValueOrDefault((m.SubjectType, m.SubjectId)), Basis(m.Basis), Math.Round(m.Confidence, 2), m.Evidence, m.CreatedBy,
                m.FirstSeen, m.LastSeen, m.SupersededAt);

        public static ExternalRefDto ToDto(ExternalRef r, string? instanceName, IReadOnlyList<MappingDto> mappings, DateTimeOffset now)
            => new(r.Id, r.InstanceId, instanceName, r.Kind, r.ExternalId, r.DisplayName,
                JsonSerializer.Deserialize<Dictionary<string, string>>(r.Attributes) ?? [], r.FirstSeen, r.LastSeen, r.StaleAt, r.StaleAt <= now, mappings, Etag(r));
    }
}
