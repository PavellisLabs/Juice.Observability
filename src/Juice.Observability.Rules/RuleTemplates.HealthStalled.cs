using System.Globalization;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Health;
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
        /// ClickHouse, the store whose outage it reports. No states is no data (null, never an age) and holds the alert.
        /// </summary>
        internal async Task<IReadOnlyList<RuleObservation>> ObserveHealthStalledAsync(TelemetryWindow window, CancellationToken cancellationToken)
        {
            if (scopes is null) throw new InvalidOperationException("HealthStalled reads the platform database; this RuleTemplates has no scope factory");
            if (Previewing.Value) return [];   // the newest health state is today's: a preview would read the same age at every past instant
            await using var read = scopes.CreateAsyncScope();
            var db = read.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var tenantId = await db.Tenants.AsNoTracking().Where(t => t.Key == window.TenantKey).Select(t => t.Id).SingleAsync(cancellationToken);
            var last = await db.HealthSnapshots.AsNoTracking().Where(h => h.TenantId == tenantId).MaxAsync(h => (DateTimeOffset?)h.EvaluatedAt, cancellationToken);
            // Both workers run a pass the moment the host starts, and the rules may read first: after an outage the old states would page before the first pass commits.
            return [HealthStalled(window.To, last, Starting)];
        }

        /// <summary>When this host started, on the host's clock (a test sets it).</summary>
        internal DateTimeOffset Started { get; init; } = (clock ?? TimeProvider.System).GetUtcNow();

        /// <summary>
        /// The first health pass may not have written yet: the health interval and a minute after the start, measured from the host's own clock now
        /// (not the evaluation's time, which lags it by <see cref="RulesOptions.Lag"/> and is in the past when a rule catches up).
        /// </summary>
        internal bool Starting => (clock ?? TimeProvider.System).GetUtcNow() - Started < (health?.Value.Interval ?? new HealthPolicy().Interval) + TimeSpan.FromMinutes(1);

        // Host kind with no host: a Service observation would make the evaluator create an "unspecified" environment.
        internal static RuleObservation HealthStalled(DateTimeOffset at, DateTimeOffset? last, bool starting = false)
        {
            RuleObservation Of(double? value, Dictionary<string, string> detail) => new(HealthStalledKey, HealthSubject.Host, "", "", "", "", value, 1) { Detail = detail };
            if (starting) return Of(null, new() { ["held"] = "host_starting" });
            if (last is not { } success) return Of(null, new() { ["held"] = "no_health_state" });
            // The age is rounded to 0.01 min: the Console shows evidence as written, and a long fraction fails ux2-alerts.
            // A state stamped ahead of this clock is a pass that just ran: age 0.
            return Of(Math.Max(0, Math.Round((at - success).TotalMinutes, 2)), new() { ["lastSuccess"] = success.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) });
        }
    }
}
