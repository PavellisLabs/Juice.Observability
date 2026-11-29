using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Modules.Incidents
{
    /// <summary>
    /// The merge of two alerts into one incident (core 2.0 M5), as the correlation suggestions accepted it before it moved: the one write code, used by the core's own
    /// accept path and by <see cref="ICoreIncidents"/>. The caller holds the alerts' membership locks (<see cref="IncidentEndpoints.LockMembershipAsync"/>) in an open
    /// transaction; the incident, its events and its alerts are staged on the core's context and saved by the caller. A refusal stages nothing.
    /// </summary>
    internal static class IncidentMerges
    {
        public const string NotFound = "not_found", Resolved = "incident_resolved", Full = "incident_full", InIncidents = "in_incidents";

        /// <summary>
        /// The unresolved incident either alert is in takes the other (its row is locked first, as a transition does, so it can't be resolved while the alert joins
        /// it), otherwise a new open one is made, titled <paramref name="title"/> or, when that is empty, by the two alerts.
        /// </summary>
        public static async Task<IncidentMerge> JoinOrOpenAsync(PlatformDbContext db, Guid tenantId, Alert alert, Alert other, string title, string? note, string actor,
            DateTimeOffset now, CancellationToken ct)
        {
            var members = await OpenIncidentsAsync(db, [alert.Id, other.Id], ct);
            if (members.ContainsKey(alert.Id) && members.ContainsKey(other.Id))
            {
                return new IncidentMerge(null, InIncidents);
            }
            if (members.TryGetValue(alert.Id, out var existing) || members.TryGetValue(other.Id, out existing))
            {
                await db.Database.ExecuteSqlAsync($"SELECT 1 FROM incidents WHERE id = {existing} FOR UPDATE", ct);
                var incident = await db.Incidents.SingleAsync(i => i.TenantId == tenantId && i.Id == existing, ct);
                if (incident.State == IncidentState.Resolved)
                {
                    return new IncidentMerge(null, Resolved);
                }
                if (await db.IncidentAlerts.CountAsync(l => l.IncidentId == existing, ct) >= IncidentEndpoints.MaxAlerts)
                {
                    return new IncidentMerge(null, Full);
                }
                IncidentEndpoints.Join(db, incident, members.ContainsKey(alert.Id) ? other.Id : alert.Id, actor, now, note);
                return new IncidentMerge(existing, null);
            }
            if (title.Length == 0)
            {
                title = await DefaultTitleAsync(db, tenantId, alert, other, ct);
            }
            var severity = (AlertSeverity)Math.Max((int)alert.Severity, (int)other.Severity);
            return new IncidentMerge(IncidentEndpoints.Open(db, tenantId, title, severity, actor, note, [alert.Id, other.Id], now).Id, null);
        }

        /// <summary>The unresolved incident each alert is in, if any (the lowest id when an alert is in several).</summary>
        public static async Task<Dictionary<Guid, Guid>> OpenIncidentsAsync(PlatformDbContext db, IReadOnlyCollection<Guid> alertIds, CancellationToken ct)
            => (await db.IncidentAlerts.AsNoTracking().Where(l => alertIds.Contains(l.AlertId))
                    .Join(db.Incidents.AsNoTracking().Where(i => i.State != IncidentState.Resolved), l => l.IncidentId, i => i.Id, (l, i) => new { l.AlertId, IncidentId = i.Id })
                    .ToListAsync(ct))
                .GroupBy(x => x.AlertId).ToDictionary(g => g.Key, g => g.Min(x => x.IncidentId));

        /// <summary>"error-rate on service:shop/orders@production and slo-fast-burn on service:shop/payments@production", cut to fit.</summary>
        public static async Task<string> DefaultTitleAsync(PlatformDbContext db, Guid tenantId, Alert a, Alert b, CancellationToken ct)
        {
            var rules = await db.Rules.AsNoTracking().Where(r => r.TenantId == tenantId && (r.Id == a.RuleId || r.Id == b.RuleId)).ToDictionaryAsync(r => r.Id, r => r.Key, ct);
            var title = $"{rules.GetValueOrDefault(a.RuleId, "alert")} on {a.SubjectKey} and {rules.GetValueOrDefault(b.RuleId, "alert")} on {b.SubjectKey}";
            return title.Length <= IncidentEndpoints.MaxTitle ? title : title[..(IncidentEndpoints.MaxTitle - 1)] + "…";
        }
    }

    /// <summary>
    /// <see cref="ICoreIncidents"/> for one module: the platform tenant's alerts only, the actor of the module's own request (the mutation it began), the same
    /// locks and limits as the page, in the module's transaction.
    /// </summary>
    internal sealed class CoreIncidents(PlatformDbContext db, PlatformTenantCache tenant, ModuleMutations mutations, TimeProvider clock, string module) : ICoreIncidents
    {
        public Task<IncidentMerge> MergeAsync(Guid alertId, Guid otherId, string? title, CancellationToken ct) => MergeAsync(alertId, otherId, title, null, ct);

        public async Task<IncidentMerge> MergeAsync(Guid alertId, Guid otherId, string? title, string? note, CancellationToken ct)
        {
            if (alertId == otherId)
            {
                throw new ArgumentException("A merge is two different alerts.", nameof(otherId));
            }
            // The actor is the module's own request's, never a parameter: nothing a module passes can make an incident say someone else did it.
            var actor = mutations.Current is { } current && current.Module == module
                ? current : throw new InvalidOperationException($"Module '{module}' merges incidents only in a request it began with IModuleMutations.Begin.");
            // What the page asks of whoever merges (operator or admin): the module's request must have passed RequireAsync for those roles alone. A caller it denied,
            // or one it never asked, merges nothing, whatever the module does with the denial.
            if (!current.Operator)
            {
                throw new InvalidOperationException($"Module '{module}' merges incidents only for a caller its request checked with IModuleMutation.RequireAsync for operator or admin.");
            }
            if (db.Database.CurrentTransaction is null)
            {
                throw new InvalidOperationException("Open the module's transaction first (IModuleMutation.BeginTransactionAsync): the merge joins it.");
            }
            var tenantId = await tenant.GetAsync(db, ct);
            if (current.TenantId != tenantId)
            {
                throw new InvalidOperationException("A merge is for the platform tenant's alerts.");
            }
            await IncidentEndpoints.LockMembershipAsync(db, [alertId, otherId], ct);
            var alerts = await db.Alerts.AsNoTracking().Where(a => a.TenantId == tenantId && (a.Id == alertId || a.Id == otherId)).ToListAsync(ct);
            if (alerts.Count != 2)
            {
                return new IncidentMerge(null, IncidentMerges.NotFound);
            }
            var text = ChangeSanitizer.Text(title, IncidentEndpoints.MaxTitle);
            var from = ChangeSanitizer.Text(note, IncidentEndpoints.MaxText) is { Length: > 0 } given ? given : null;
            var merge = await IncidentMerges.JoinOrOpenAsync(db, tenantId, alerts.Single(a => a.Id == alertId), alerts.Single(a => a.Id == otherId), text, from, current.Actor, clock.GetUtcNow(), ct);
            if (merge.IncidentId is not null)
            {
                // Flushed, not committed: the request's save writes the module's rows before the core's, so a module row that references the incident (a foreign key) needs the incident
                // to exist in the transaction already. The commit stays the module's SaveAsync, and a failure after this rolls the incident back with everything else.
                await db.SaveChangesAsync(ct);
            }
            return merge;
        }
    }
}
