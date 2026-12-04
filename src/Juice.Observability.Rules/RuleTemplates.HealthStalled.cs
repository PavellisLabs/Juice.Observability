using System.Globalization;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Rules
{
    public sealed partial class RuleTemplates
    {
        internal const string HealthStalledKey = "platform:health";

        /// <summary>
        /// HealthStalled: the age in minutes of the newest health state, one observation for the deployment. A successful health pass rewrites every state's
        /// <c>EvaluatedAt</c> in one transaction and a failed one writes nothing, so the newest is the last successful pass. It is read from PostgreSQL, not
        /// ClickHouse, the store whose outage it reports. No states, or a health worker switched off, is no data (null, never an age) and holds the alert.
        /// </summary>
        internal async Task<IReadOnlyList<RuleObservation>> ObserveHealthStalledAsync(TelemetryWindow window, CancellationToken cancellationToken)
        {
            if (scopes is null) throw new InvalidOperationException("HealthStalled reads the platform database; this RuleTemplates has no scope factory");
            await using var read = scopes.CreateAsyncScope();
            var db = read.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var tenantId = await db.Tenants.AsNoTracking().Where(t => t.Key == window.TenantKey).Select(t => t.Id).SingleAsync(cancellationToken);
            var last = await db.HealthSnapshots.AsNoTracking().Where(h => h.TenantId == tenantId).MaxAsync(h => (DateTimeOffset?)h.EvaluatedAt, cancellationToken);
            return [HealthStalled(window.To, last, health?.Value.Enabled ?? true)];
        }

        // Host kind with no host: a Service observation would make the evaluator create an "unspecified" environment.
        internal static RuleObservation HealthStalled(DateTimeOffset at, DateTimeOffset? last, bool enabled)
        {
            RuleObservation Of(double? value, Dictionary<string, string> detail) => new(HealthStalledKey, HealthSubject.Host, "", "", "", "", value, 1) { Detail = detail };
            if (!enabled) return Of(null, new() { ["held"] = "health_disabled" });
            if (last is not { } success) return Of(null, new() { ["held"] = "no_health_state" });
            // A state stamped ahead of this clock is a pass that just ran: age 0.
            return Of(Math.Max(0, (at - success).TotalMinutes), new() { ["lastSuccess"] = success.ToString("O", CultureInfo.InvariantCulture) });
        }
    }
}
