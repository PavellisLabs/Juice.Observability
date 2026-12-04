using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Juice.Observability.Discovery.ClickHouseTelemetrySource;

namespace Juice.Observability.Rules
{
    public sealed partial class RuleTemplates
    {
        /// <summary>
        /// ScrapeTargetDown: one observation per scraped target (job and instance), the highest <c>up</c> in the window. The Prometheus receiver stores
        /// <c>up</c> as a gauge under the job's service (service.name) and the target (service.instance.id), 1 for a scrape that worked and 0 for one that
        /// failed, so the value is 0 only when every scrape in the window failed. A target that is no longer scraped has no points, so it is no data
        /// (not 0), and so is a stopped Collector. A staleness marker (the receiver's end of a series: flag NoRecordedValue, value 0) is not a failed scrape.
        /// The scope filter keeps an application's own gauge named <c>up</c> out
        /// (the receiver's scope name has ended in <c>prometheusreceiver</c> in every Collector version). The instance is a label of the target, so it is cut to 256 and otherwise kept verbatim.
        /// </summary>
        internal static readonly string ScrapeTargetUp = $"""
            SELECT {ServiceKeys}, substringUTF8(JuiceServiceInstance, 1, 256) AS inst, max(Value) AS up, count() AS n
            FROM otel.otel_metrics_gauge
            WHERE {Tenant} AND TimeUnix >= {From} AND TimeUnix < {To} AND MetricName = 'up' AND endsWith(ScopeName, 'prometheusreceiver')
              AND bitAnd(Flags, 1) = 0 AND JuiceServiceInstance != '' AND {ServiceScope}
            GROUP BY ns, svc, env, inst
            ORDER BY ns, svc, env, inst
            LIMIT {Limit}
            """;

        /// <summary>The longest subject key an alert stores.</summary>
        private const int SubjectKeyMax = 512;

        internal static RuleObservation ScrapeTarget(string ns, string svc, string env, string instance, double up, long samples)
        {
            var key = $"{ServiceSubjectKey(ns, svc, env)}#{instance}";
            return Service(ns, svc, env, up, samples) with
            {
                SubjectKey = key.Length > SubjectKeyMax ? key[..SubjectKeyMax] : key,
                Detail = new Dictionary<string, string> { ["job"] = ns.Length == 0 ? svc : $"{ns}/{svc}", ["instance"] = instance },
            };
        }

        /// <summary>
        /// Without points a target is no data and its open alert is held. When the job's service is retired (no telemetry for <c>Discovery:ServiceRetireAfter</c>)
        /// that alert reads 0 and closes. A target removed from a job that still reports has no such end: its alert stays held.
        /// </summary>
        internal async Task<IReadOnlyList<RuleObservation>> ObserveScrapeTargetDownAsync(string ruleKey, TelemetryWindow window, Dictionary<string, object> scope,
            CancellationToken cancellationToken)
        {
            var observed = await QueryBoundedAsync(RuleTemplate.ScrapeTargetDown, ScrapeTargetUp, window, r =>
                ScrapeTarget(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), Convert.ToDouble(r.GetValue(4)), Convert.ToInt64(r.GetValue(5))),
                cancellationToken, scope);
            // A preview reads historical points: today's open alerts don't belong in it.
            if (scopes is null || Previewing.Value) return observed;

            await using var read = scopes.CreateAsyncScope();
            var db = read.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var retired = await (from a in db.Alerts.AsNoTracking()
                                 join t in db.Tenants.AsNoTracking() on a.TenantId equals t.Id
                                 join s in db.Services.AsNoTracking() on a.SubjectId equals s.Id
                                 join e in db.Environments.AsNoTracking() on a.EnvironmentId equals e.Id
                                 where t.Key == window.TenantKey && a.State != AlertState.Resolved && a.SubjectType == HealthSubject.Service
                                     && a.DedupKey.StartsWith(ruleKey + "|") && s.RetiredAt != null
                                 orderby a.SubjectKey
                                 select new { a.SubjectKey, s.Namespace, s.Name, Environment = e.Key }).Take(window.Limit).ToListAsync(cancellationToken);
            var seen = observed.Select(o => o.SubjectKey).ToHashSet();
            return [.. observed, .. retired.Where(r => !seen.Contains(r.SubjectKey)).Select(r => Retired(r.SubjectKey, r.Namespace, r.Name, r.Environment))];
        }

        // Value 1 is a working scrape: with this rule's thresholds (0 and 0, validated) it classifies as Recovered, so the alert resolves after RecoveryDuration.
        internal static RuleObservation Retired(string subjectKey, string ns, string name, string environment)
            => new(subjectKey, HealthSubject.Service, ns, name, environment, "", 1, 1) { Detail = new Dictionary<string, string> { ["state"] = "retired" } };
    }
}
