using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Tests.CoreOnly
{
    /// <summary>
    /// The rows of the correlation and capacity features as an alpha database holds them, written by the tables' own SQL: the core's model has no entity for
    /// <c>correlation_decisions</c> or <c>load_runs</c> since D1 (core 2.0 M5), and the historical migrations still make them.
    /// </summary>
    internal static class MovedRows
    {
        public static readonly string[] CorrelationTables = ["correlation_decisions"];
        public static readonly string[] CapacityTables = ["load_runs"];

        private const string Evidence = """[{"code":"same-host","text":"Both on host a","weight":0.3}]""";

        /// <summary>A dismissed decision on a pair of the tenant's alerts (low id first, as the module stored them), and optionally the incident it was accepted into.</summary>
        public static async Task<Guid> AddDecisionAsync(PlatformDbContext db, Guid tenant, Guid first, Guid second, Guid? incident, CancellationToken ct)
        {
            var (low, high) = first.CompareTo(second) < 0 ? (first, second) : (second, first);
            var id = Guid.CreateVersion7();
            if (incident is { } accepted)
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO correlation_decisions (id, tenant_id, first_alert_id, second_alert_id, decision, score, evidence, weights_version, reason, incident_id, decided_by, decided_at)
                    VALUES ({id}, {tenant}, {low}, {high}, 'Accepted', 0.6, {Evidence}::jsonb, 'phase9-1', NULL, {accepted}, 'erin', now())
                    """, ct);
            }
            else
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO correlation_decisions (id, tenant_id, first_alert_id, second_alert_id, decision, score, evidence, weights_version, reason, incident_id, decided_by, decided_at)
                    VALUES ({id}, {tenant}, {low}, {high}, 'Dismissed', 0.6, {Evidence}::jsonb, 'phase9-1', 'no', NULL, 'erin', now())
                    """, ct);
            }
            return id;
        }

        /// <summary>
        /// An escalation selection as a 1.x or alpha build wrote it, in <c>escalation_policies</c>: the core's model has no entity for it since D3, and the escalation module
        /// adopts the table as it is.
        /// </summary>
        public static async Task<Guid> AddEscalationPolicyAsync(PlatformDbContext db, Guid tenant, string key, CancellationToken ct, bool enabled = true)
        {
            var id = Guid.CreateVersion7();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO escalation_policies (id, tenant_id, key, name, enabled, rule_keys, environments, minimum_severity, updated_at)
                VALUES ({id}, {tenant}, {key}, {key}, {enabled}, ARRAY[]::text[], ARRAY[]::text[], 'Info', now())
                """, ct);
            return id;
        }

        public static async Task<Guid> AddLoadRunAsync(PlatformDbContext db, Guid tenant, string name, CancellationToken ct)
        {
            var id = Guid.CreateVersion7();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO load_runs (id, tenant_id, name, environment, started_at, ended_at, started_by)
                VALUES ({id}, {tenant}, {name}, 'production', now() - interval '10 minutes', now() - interval '5 minutes', 'erin')
                """, ct);
            return id;
        }
    }
}
