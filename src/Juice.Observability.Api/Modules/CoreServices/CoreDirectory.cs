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

        internal const int MaxOpenAlerts = 500;

        // Every query below carries the platform tenant's id (read once from Platform:TenantKey) on the table it reads and on every table it joins:
        // an id of another tenant is no row, exactly as an unknown id.

        public async Task<CoreAlert?> AlertAsync(Guid id, CancellationToken ct)
        {
            var tenantId = await tenant.GetAsync(db, ct);
            var alert = await db.Alerts.AsNoTracking().SingleOrDefaultAsync(a => a.TenantId == tenantId && a.Id == id, ct);
            return alert is null ? null : (await ToCoreAsync(tenantId, [alert], ct))[0];
        }

        public async Task<IReadOnlyList<CoreAlert>> OpenAlertsAsync(int limit, CancellationToken ct)
        {
            if (limit is < 1 or > MaxOpenAlerts)
            {
                throw new ArgumentOutOfRangeException(nameof(limit), limit, $"The limit is 1 to {MaxOpenAlerts}.");
            }
            var tenantId = await tenant.GetAsync(db, ct);
            var alerts = await db.Alerts.AsNoTracking().Where(a => a.TenantId == tenantId && a.State == AlertState.Firing)
                .OrderByDescending(a => a.FiredAt).ThenByDescending(a => a.Id).Take(limit).ToListAsync(ct);
            return await ToCoreAsync(tenantId, alerts, ct);
        }

        public async Task<CoreAlertPage> OpenAlertsAfterAsync(CoreAlertCursor? after, int limit, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
        {
            if (limit is < 1 or > MaxOpenAlerts)
            {
                throw new ArgumentOutOfRangeException(nameof(limit), limit, $"The limit is 1 to {MaxOpenAlerts}.");
            }
            var tenantId = await tenant.GetAsync(db, ct);
            var open = db.Alerts.AsNoTracking().Where(a => a.TenantId == tenantId && a.State == AlertState.Firing && a.FiredAt != null);
            if (from is { } start)
            {
                var min = start.ToUniversalTime();
                open = open.Where(a => a.FiredAt >= min);
            }
            if (to is { } end)
            {
                var max = end.ToUniversalTime();
                open = open.Where(a => a.FiredAt <= max);
            }
            if (after is not null)
            {
                var at = after.FiredAt.ToUniversalTime();
                var id = after.Id;
                open = open.Where(a => a.FiredAt < at || (a.FiredAt == at && a.Id.CompareTo(id) < 0));
            }
            // One more than asked, to know whether there is a next page without a second query.
            var alerts = await open.OrderByDescending(a => a.FiredAt).ThenByDescending(a => a.Id).Take(limit + 1).ToListAsync(ct);
            var more = alerts.Count > limit;
            var page = await ToCoreAsync(tenantId, more ? alerts[..limit] : alerts, ct);
            return new CoreAlertPage(page, more && page.Count > 0 ? CoreAlertCursor.After(page[^1]) : null);
        }

        public async Task<CoreIncident?> IncidentAsync(Guid incidentId, CancellationToken ct)
        {
            var tenantId = await tenant.GetAsync(db, ct);
            var state = await db.Incidents.AsNoTracking().Where(i => i.TenantId == tenantId && i.Id == incidentId).Select(i => (IncidentState?)i.State).SingleOrDefaultAsync(ct);
            return state is { } found ? new CoreIncident(incidentId, found.ToString().ToLowerInvariant()) : null;
        }

        public async Task<IReadOnlyList<Guid>> OpenIncidentAlertsAsync(Guid incidentId, CancellationToken ct)
        {
            var tenantId = await tenant.GetAsync(db, ct);
            return await db.IncidentAlerts.AsNoTracking().Where(l => l.TenantId == tenantId && l.IncidentId == incidentId)
                .Join(db.Incidents.AsNoTracking().Where(i => i.TenantId == tenantId && i.State != IncidentState.Resolved), l => l.IncidentId, i => i.Id, (l, _) => l.AlertId)
                .OrderBy(id => id).ToListAsync(ct);
        }

        public async Task<CoreHost?> HostAsync(string hostname, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(hostname);
            var name = hostname.Trim().ToLowerInvariant();
            if (name.Length == 0 || name.Length > 256)
            {
                return null;
            }
            var tenantId = await tenant.GetAsync(db, ct);
            // The key is the host id or name in lower case (the resource's identity); the display name is what the Console shows.
            var host = await db.Resources.AsNoTracking().Where(r => r.TenantId == tenantId && r.Type == ResourceType.Host && (r.Key == name || r.DisplayName.ToLower() == name))
                .OrderBy(r => r.Key == name ? 0 : 1).ThenBy(r => r.Id).FirstOrDefaultAsync(ct);
            if (host is null)
            {
                return null;
            }
            var snapshot = await db.HealthSnapshots.AsNoTracking().Where(h => h.TenantId == tenantId && h.SubjectType == HealthSubject.Host && h.SubjectId == host.Id)
                .Select(h => new { h.State, h.EvaluatedAt, h.LastEvidenceAt }).FirstOrDefaultAsync(ct);
            return new CoreHost(host.Id, host.DisplayName, (snapshot?.State ?? HealthState.Unknown).ToString())
            {
                EvaluatedAt = snapshot?.EvaluatedAt,
                LastEvidenceAt = snapshot?.LastEvidenceAt,
            };
        }

        public async Task<IReadOnlyList<CoreEdge>> DependenciesAsync(IReadOnlyCollection<Guid> serviceIds, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(serviceIds);
            if (serviceIds.Count > MaxNames)
            {
                throw new ArgumentException($"At most {MaxNames} services in one call.", nameof(serviceIds));
            }
            var wanted = serviceIds.Distinct().ToList();
            if (wanted.Count == 0)
            {
                return [];
            }
            var tenantId = await tenant.GetAsync(db, ct);
            var rows = await db.Dependencies.AsNoTracking().Where(d => d.TenantId == tenantId && wanted.Contains(d.SourceServiceId)).OrderBy(d => d.Id).ToListAsync(ct);
            return [.. rows.Select(d => new CoreEdge(d.SourceServiceId, d.TargetServiceId ?? d.TargetResourceId!.Value, d.Confidence.ToString().ToLowerInvariant())
            {
                ToKind = d.TargetServiceId is null ? "resource" : "service",
                Relation = d.Relation switch
                {
                    DependencyRelation.PublishesTo => "publishes-to",
                    DependencyRelation.ConsumesFrom => "consumes-from",
                    DependencyRelation.UsesDatabase => "uses-database",
                    _ => "calls",
                },
                EnvironmentId = d.EnvironmentId,
                LastSeen = d.LastSeen,
            })];
        }

        public async Task<IReadOnlyList<CoreServiceHealth>> ServiceHealthAsync(IReadOnlyCollection<Guid> serviceIds, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(serviceIds);
            if (serviceIds.Count > MaxNames)
            {
                throw new ArgumentException($"At most {MaxNames} services in one call.", nameof(serviceIds));
            }
            var wanted = serviceIds.Distinct().ToList();
            if (wanted.Count == 0)
            {
                return [];
            }
            var tenantId = await tenant.GetAsync(db, ct);
            var rows = await db.HealthSnapshots.AsNoTracking()
                .Where(h => h.TenantId == tenantId && h.SubjectType == HealthSubject.Service && h.EnvironmentId != null && wanted.Contains(h.SubjectId))
                .Select(h => new { h.SubjectId, EnvironmentId = h.EnvironmentId!.Value, h.State, h.EvaluatedAt, h.LastEvidenceAt }).ToListAsync(ct);
            return [.. rows.OrderBy(r => r.SubjectId).ThenBy(r => r.EnvironmentId)
                .Select(r => new CoreServiceHealth(r.SubjectId, r.EnvironmentId, r.State.ToString()) { EvaluatedAt = r.EvaluatedAt, LastEvidenceAt = r.LastEvidenceAt })];
        }

        public Task<IReadOnlyList<CoreSubjectHealth>> InstanceHealthAsync(IReadOnlyCollection<Guid> instanceIds, CancellationToken ct)
            => SubjectHealthAsync(HealthSubject.Instance, instanceIds, "instances", ct);

        public Task<IReadOnlyList<CoreSubjectHealth>> ApplicationHealthAsync(IReadOnlyCollection<Guid> applicationIds, CancellationToken ct)
            => SubjectHealthAsync(HealthSubject.Application, applicationIds, "applications", ct);

        private async Task<IReadOnlyList<CoreSubjectHealth>> SubjectHealthAsync(HealthSubject type, IReadOnlyCollection<Guid> ids, string what, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(ids);
            if (ids.Count > MaxNames)
            {
                throw new ArgumentException($"At most {MaxNames} {what} in one call.", nameof(ids));
            }
            var wanted = ids.Distinct().ToList();
            if (wanted.Count == 0)
            {
                return [];
            }
            var tenantId = await tenant.GetAsync(db, ct);
            var rows = await db.HealthSnapshots.AsNoTracking().Where(h => h.TenantId == tenantId && h.SubjectType == type && wanted.Contains(h.SubjectId))
                .Select(h => new { h.SubjectId, h.EnvironmentId, h.State, h.EvaluatedAt, h.LastEvidenceAt }).ToListAsync(ct);
            return [.. rows.OrderBy(r => r.SubjectId).ThenBy(r => r.EnvironmentId)
                .Select(r => new CoreSubjectHealth(r.SubjectId, r.EnvironmentId, r.State.ToString(), r.EvaluatedAt, r.LastEvidenceAt))];
        }

        private async Task<IReadOnlyList<CoreAlert>> ToCoreAsync(Guid tenantId, IReadOnlyList<Alert> alerts, CancellationToken ct)
        {
            if (alerts.Count == 0)
            {
                return [];
            }
            var ids = alerts.Select(a => a.Id).ToList();
            var ruleIds = alerts.Select(a => a.RuleId).Distinct().ToList();
            var rules = await db.Rules.AsNoTracking().Where(r => r.TenantId == tenantId && ruleIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
            var environmentIds = alerts.Where(a => a.EnvironmentId is not null).Select(a => a.EnvironmentId!.Value).Distinct().ToList();
            var environments = await db.Environments.AsNoTracking().Where(e => e.TenantId == tenantId && environmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Key, ct);
            var incidents = (await db.IncidentAlerts.AsNoTracking().Where(l => l.TenantId == tenantId && ids.Contains(l.AlertId))
                    .Join(db.Incidents.AsNoTracking().Where(i => i.TenantId == tenantId && i.State != IncidentState.Resolved), l => l.IncidentId, i => i.Id, (l, i) => new { l.AlertId, IncidentId = i.Id })
                    .ToListAsync(ct))
                .GroupBy(x => x.AlertId).ToDictionary(g => g.Key, g => g.Min(x => x.IncidentId));
            return [.. alerts.Select(a =>
            {
                rules.TryGetValue(a.RuleId, out var rule);
                return new CoreAlert(a.Id, rule?.Key ?? "", rule?.Template.ToString() ?? "", a.Severity.ToString(),
                    a.State == AlertState.Firing && a.AcknowledgedAt is not null ? "acknowledged" : a.State.ToString().ToLowerInvariant(), a.SubjectKey,
                    a.SubjectType == HealthSubject.Service ? a.SubjectId : null, a.EnvironmentId is { } e && environments.TryGetValue(e, out var key) ? key : null,
                    a.BreachStartedAt, incidents.TryGetValue(a.Id, out var incident) ? incident : null)
                {
                    SubjectType = a.SubjectType.ToString().ToLowerInvariant(),
                    SubjectId = a.SubjectId,
                    EnvironmentId = a.EnvironmentId,
                    FiredAt = a.FiredAt,
                    ResolvedAt = a.ResolvedAt,
                    LastEvaluatedAt = a.LastEvaluatedAt,
                    NoData = a.NoData,
                };
            })];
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
