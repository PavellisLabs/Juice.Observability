using System.Globalization;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Health;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Rules
{
    /// <summary>
    /// ServiceDown: one observation per service and environment, read from the health states in PostgreSQL (no ClickHouse query). Value 1 is a service
    /// that is Offline; a state that is not current, a whole environment that is silent, or a service Offline for more than <see cref="StaleOffline"/>
    /// is no data, so a pipeline outage raises one alert per environment, not a Critical per service, and an old Offline service opens nothing.
    /// </summary>
    public sealed partial class RuleTemplates
    {
        /// <summary>A service Offline for longer than this opens no new alert (a constant, not an option).</summary>
        internal static readonly TimeSpan StaleOffline = TimeSpan.FromDays(1);

        // An environment's alert has a key no service can have (a service key starts with "service:"). Builds before this one keyed it "service:*@<env>",
        // which a service named "*" shares: an alert still open under that key is resolved here, and the environment's own alert opens again under the new one.
        private const string EnvironmentSubjectPrefix = "environment:";
        private const string LegacyEnvironmentSubjectPrefix = "service:*@";

        internal sealed record ServiceHealth(string Namespace, string Name, string Environment, HealthState State, DateTimeOffset Since,
            DateTimeOffset? LastEvidenceAt, DateTimeOffset EvaluatedAt, string[] ReasonCodes);

        internal async Task<IReadOnlyList<RuleObservation>> ObserveServiceDownAsync(TelemetryWindow window, Dictionary<string, object> scope, CancellationToken cancellationToken)
        {
            if (scopes is null) throw new InvalidOperationException("ServiceDown reads the platform database; this RuleTemplates has no scope factory");
            var (svc, ns, env) = ((string)scope["svc"], (string)scope["ns"], (string)scope["env"]);
            await using var read = scopes.CreateAsyncScope();
            var db = read.ServiceProvider.GetRequiredService<PlatformDbContext>();
            if (Previewing.Value) return [];   // the health states are today's: a preview would replay them at every past instant
            var tenantId = await db.Tenants.AsNoTracking().Where(t => t.Key == window.TenantKey).Select(t => t.Id).SingleAsync(cancellationToken);

            // One statement, so a health pass committing meanwhile is seen whole or not at all. A retired service's states are deleted by the pass.
            var states = await (from h in db.HealthSnapshots.AsNoTracking()
                                join s in db.Services.AsNoTracking() on h.SubjectId equals s.Id
                                join e in db.Environments.AsNoTracking() on h.EnvironmentId equals e.Id
                                where h.TenantId == tenantId && s.TenantId == tenantId && e.TenantId == tenantId && h.SubjectType == HealthSubject.Service
                                    && s.RetiredAt == null && (env == "" || e.Key == env)
                                orderby e.Key, s.Namespace, s.Name
                                select new ServiceHealth(s.Namespace, s.Name, e.Key, h.State, h.Since, h.LastEvidenceAt, h.EvaluatedAt, h.ReasonCodes))
                .Take(window.Limit + 1).ToListAsync(cancellationToken);
            // Ordered by environment, so a cut leaves one environment partial: it is left out whole and not observed, so its alerts are held, not resolved as silent.
            string? cutEnvironment = null;
            if (states.Count > window.Limit)
            {
                cutEnvironment = states[^1].Environment;
                states = [.. states.Where(s => s.Environment != cutEnvironment)];
                CountCut(nameof(RuleTemplate.ServiceDown));
            }
            // A service retired while its alert is open has no state left to read: it reads 0 so the alert closes.
            var retired = await (from a in db.Alerts.AsNoTracking()
                                 join s in db.Services.AsNoTracking() on a.SubjectId equals s.Id
                                 join e in db.Environments.AsNoTracking() on a.EnvironmentId equals e.Id
                                 where a.TenantId == tenantId && a.State != AlertState.Resolved && a.SubjectType == HealthSubject.Service && s.RetiredAt != null
                                 select new { s.Namespace, s.Name, Environment = e.Key }).Distinct().Take(window.Limit).ToListAsync(cancellationToken);

            // The same for an environment's alert once no service of it has a state left (all retired).
            var openKeys = await db.Alerts.AsNoTracking().Where(a => a.TenantId == tenantId && a.State != AlertState.Resolved
                    && (a.SubjectKey.StartsWith(EnvironmentSubjectPrefix) || a.SubjectKey.StartsWith(LegacyEnvironmentSubjectPrefix)))
                .Select(a => a.SubjectKey).Distinct().Take(window.Limit).ToListAsync(cancellationToken);
            List<string> Environments(string prefix) => [.. openKeys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => k[prefix.Length..]).Where(e => e != cutEnvironment)];

            return ServiceDown(window.To, window.To - window.From, (health?.Value ?? new HealthPolicy()).FreshnessGrace, states,
                [.. retired.Select(r => (r.Namespace, r.Name, r.Environment))], svc, ns, Environments(EnvironmentSubjectPrefix), Environments(LegacyEnvironmentSubjectPrefix));
        }

        /// <summary>
        /// The environment's states are all read whatever the rule's service: whether it is silent doesn't depend on which service the rule watches.
        /// A rule scoped to a service reports that service only, even when its environment is silent; the environment's alert, and the hold it brings, are the unscoped rule's.
        /// </summary>
        internal static IReadOnlyList<RuleObservation> ServiceDown(DateTimeOffset at, TimeSpan window, TimeSpan grace, IReadOnlyList<ServiceHealth> states,
            IReadOnlyList<(string Namespace, string Name, string Environment)> retired, string svc = "", string ns = "",
            IReadOnlyCollection<string>? openEnvironments = null, IReadOnlyCollection<string>? legacyEnvironments = null)
        {
            // Whole seconds: the Console formats from and to, not other keys, and a raw ".0000000" fraction reads as an unformatted number.
            string Stamp(DateTimeOffset? t) => t?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) ?? "";
            RuleObservation Of(string ns, string name, string env, double? value, Dictionary<string, string> detail)
                => new(ServiceSubjectKey(ns, name, env), HealthSubject.Service, ns, name, env, "", value, 1) { Detail = detail };
            RuleObservation OfEnvironment(string prefix, string env, double? value, Dictionary<string, string> detail)
                => new(prefix + env, HealthSubject.Service, "", "*", env, "", value, 1) { Detail = detail };

            // Health that wasn't evaluated in the window says nothing: everything is held.
            var held = states.Any(s => s.EvaluatedAt < at - window) ? "health_stale" : null;
            Dictionary<string, string> Held(string reason, string env) => new() { ["held"] = reason, ["environment"] = env };
            double? Value(double v) => held is null ? v : null;

            var result = new List<RuleObservation>();
            foreach (var (gone, name, env) in retired)
            {
                result.Add(Of(gone, name, env, Value(0), held is null ? new() { ["state"] = "retired" } : Held(held, env)));
            }
            foreach (var environment in states.GroupBy(s => s.Environment))
            {
                var recentlyOffline = environment.Where(s => s.State == HealthState.Offline && s.Since >= at - StaleOffline).ToList();
                // No service of the environment has telemetry: the services or our pipeline are down, which these alerts can't tell apart.
                var noTelemetry = !environment.Any(s => s.State is HealthState.Healthy or HealthState.Degraded or HealthState.Unhealthy or HealthState.Critical);
                var silent = noTelemetry && recentlyOffline.Count > 0;
                // Every Offline service is past the day: the environment's alert is held like theirs (an open one stays open, none opens).
                var longDead = noTelemetry && !silent && environment.Any(s => s.State == HealthState.Offline);
                // A rule that names a service raises one alert for it whatever the environment: there is no storm to avoid.
                var holdsSilent = silent && svc == "";
                foreach (var s in environment.Where(s => svc == "" || (s.Name == svc && s.Namespace == ns)))
                {
                    var detail = new Dictionary<string, string> { ["state"] = s.State.ToString() };
                    if (s.State != HealthState.Offline) result.Add(Of(s.Namespace, s.Name, s.Environment, Value(0), held is null ? detail : Held(held, s.Environment)));
                    else if (s.Since < at - StaleOffline) result.Add(Of(s.Namespace, s.Name, s.Environment, null, Held("offline_over_1d", s.Environment)));
                    else if (holdsSilent || held is not null) result.Add(Of(s.Namespace, s.Name, s.Environment, null, Held(held ?? "environment_silent", s.Environment)));
                    else
                    {
                        detail["offlineSince"] = Stamp(s.Since);
                        detail["lastEvidence"] = Stamp(s.LastEvidenceAt);
                        detail["grace"] = grace.ToString("c", CultureInfo.InvariantCulture);
                        detail["reasons"] = string.Join(", ", s.ReasonCodes);
                        result.Add(Of(s.Namespace, s.Name, s.Environment, 1, detail));
                    }
                }
                if (svc != "") continue;
                // Always observed, so the environment's alert resolves when a service has telemetry again.
                var envHeld = held ?? (longDead ? "offline_over_1d" : null);
                var envDetail = envHeld is null
                    ? new Dictionary<string, string> { ["scope"] = "environment", ["environment"] = environment.Key, ["services"] = recentlyOffline.Count.ToString(CultureInfo.InvariantCulture),
                        ["lastEvidence"] = Stamp(recentlyOffline.Max(s => s.LastEvidenceAt)), ["grace"] = grace.ToString("c", CultureInfo.InvariantCulture) }
                    : new(Held(envHeld, environment.Key)) { ["scope"] = "environment" };
                result.Add(OfEnvironment(EnvironmentSubjectPrefix, environment.Key, envHeld is null ? silent ? 1 : 0 : null, envDetail));
            }
            if (svc == "")
            {
                foreach (var gone in (openEnvironments ?? []).Except(states.Select(s => s.Environment)))
                {
                    result.Add(OfEnvironment(EnvironmentSubjectPrefix, gone, Value(0), held is null ? new() { ["scope"] = "environment", ["environment"] = gone } : Held(held, gone)));
                }
                // An alert left open under the previous key is closed (a real service named "*" that reads under that key keeps its own reading: the first wins).
                foreach (var legacy in legacyEnvironments ?? [])
                {
                    result.Add(OfEnvironment(LegacyEnvironmentSubjectPrefix, legacy, Value(0), held is null ? new() { ["scope"] = "environment", ["environment"] = legacy } : Held(held, legacy)));
                }
            }
            return result;
        }
    }
}
