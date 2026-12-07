using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Rules
{
    /// <summary>At most <see cref="BaselineOptions.MaxRules"/> enabled baseline rules per tenant (W-53): each one samples its telemetry every pass.</summary>
    internal static class BaselineCap
    {
        public static string Refusal(int maxRules)
            => $"this deployment has at most {maxRules} enabled baseline rules (Baselines:MaxRules): each one learns from its telemetry every pass";

        /// <summary>
        /// Why <paramref name="definition"/>, created or saved as an enabled baseline rule, would be over the cap; null when it isn't one, or fits. The
        /// rule's own stored version is not counted, so a save of a rule already counted always fits.
        /// <para>Call it inside the transaction that saves the rule: it takes the tenant's cap lock until that transaction ends, so two saves can't both
        /// count the same rules and pass the cap together.</para>
        /// </summary>
        public static async Task<string?> RefusalAsync(PlatformDbContext db, Guid tenantId, RuleDefinition definition, int maxRules, CancellationToken ct)
        {
            if (!definition.Enabled || !BaselineSettings.Names(definition)) return null;
            await LockAsync(db, tenantId, ct);
            var others = await db.Rules.AsNoTracking().Where(r => r.TenantId == tenantId && r.Enabled && r.Key != definition.Key).Select(r => r.Definition).ToListAsync(ct);
            return others.Count(d => BaselineSettings.Names(RuleDefinition.FromJson(d))) >= maxRules ? Refusal(maxRules) : null;
        }

        /// <summary>The tenant's cap lock, held until the current transaction ends.</summary>
        public static async Task LockAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct)
            => await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({WorkerLease.KeyOf($"baseline-cap:{tenantId}")})", ct);
    }
}
