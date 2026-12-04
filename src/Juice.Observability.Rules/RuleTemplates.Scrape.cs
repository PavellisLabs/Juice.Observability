using Juice.Observability.Data;
using Juice.Observability.Discovery;
using static Juice.Observability.Discovery.ClickHouseTelemetrySource;

namespace Juice.Observability.Rules
{
    public sealed partial class RuleTemplates
    {
        /// <summary>
        /// ScrapeTargetDown: one observation per scraped target (job and instance), the highest <c>up</c> in the window. The Prometheus receiver stores
        /// <c>up</c> as a gauge under the job's service (service.name) and the target (service.instance.id), 1 for a scrape that worked and 0 for one that
        /// failed, so the value is 0 only when every scrape in the window failed. A target that is no longer scraped has no points, so it is no data
        /// (not 0), and so is a stopped Collector. The scope filter keeps an application's own gauge named <c>up</c> out
        /// (the receiver's scope name has ended in <c>prometheusreceiver</c> in every Collector version). The instance is a label of the target, so it is cut to 256 and otherwise kept verbatim.
        /// </summary>
        private static readonly string ScrapeTargetUp = $"""
            SELECT {ServiceKeys}, substringUTF8(JuiceServiceInstance, 1, 256) AS inst, max(Value) AS up, count() AS n
            FROM otel.otel_metrics_gauge
            WHERE {Tenant} AND TimeUnix >= {From} AND TimeUnix < {To} AND MetricName = 'up' AND endsWith(ScopeName, 'prometheusreceiver')
              AND JuiceServiceInstance != '' AND {ServiceScope}
            GROUP BY ns, svc, env, inst
            ORDER BY ns, svc, env, inst
            LIMIT {Limit}
            """;

        internal Task<IReadOnlyList<RuleObservation>> ObserveScrapeTargetDownAsync(TelemetryWindow window, Dictionary<string, object> scope, CancellationToken cancellationToken)
            => QueryBoundedAsync(RuleTemplate.ScrapeTargetDown, ScrapeTargetUp, window, r =>
            {
                var (ns, svc, env, instance) = (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3));
                return Service(ns, svc, env, Convert.ToDouble(r.GetValue(4)), Convert.ToInt64(r.GetValue(5)))
                    with { SubjectKey = $"{ServiceSubjectKey(ns, svc, env)}#{instance}",
                           Detail = new Dictionary<string, string> { ["job"] = ns.Length == 0 ? svc : $"{ns}/{svc}", ["instance"] = instance } };
            }, cancellationToken, scope);
    }
}
