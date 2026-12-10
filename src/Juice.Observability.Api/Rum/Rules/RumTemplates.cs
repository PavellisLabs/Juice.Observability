using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Rum.Rules
{
    /// <summary>
    /// Rule templates over the rollup <c>rum.rum_rollup_1m</c> only (RUM-4). Their subject is the browser service, the only kind of service the rollup holds,
    /// keyed as the core keys services. They don't page unless the rule says so: a rule's severity defaults to Warning, and browser data can be spoofed (O-7).
    /// </summary>
    internal abstract class RumTemplate(string name, string displayName, string unit, string value) : IRuleTemplate
    {
        private const string Env = "if(trim(BOTH ' ' FROM Environment) = '', 'unspecified', lower(trim(BOTH ' ' FROM Environment)))";

        public RuleTemplateInfo Info { get; } = new($"{RumModule.Name}.{name}", displayName, TemplateSubjectKind.Service, UsesSamples: true, ThresholdUnit: unit);

        /// <summary>The Metric rows the value reads, as a rollup condition.</summary>
        protected abstract string Rows { get; }

        public IEnumerable<string> Validate(RuleSpec rule)
        {
            if (rule.Threshold < 0 || rule.RecoveryThreshold < 0) yield return $"thresholds are {unit}, not negative";
            if (rule.Host.Length > 0) yield return "browser rules have no host";
        }

        public async Task<IReadOnlyList<TemplateObservation>> ObserveAsync(RuleSpec rule, ITemplateTelemetry telemetry, TemplateWindow window, CancellationToken ct)
        {
            var (ns, svc) = ClickHouseTelemetrySource.SplitService(rule.Service);
            var rows = await telemetry.QueryAsync($$"""
                SELECT ServiceNamespace, ServiceName, {{Env}} AS env, {{value}}, sumIf(Count, {{Rows}})
                FROM rum.rum_rollup_1m
                WHERE {{TemplateSql.Tenant}} AND Minute >= {{TemplateSql.From}} AND Minute < {{TemplateSql.To}}
                  AND ({svc:String} = '' OR (ServiceName = {svc:String} AND ServiceNamespace = {ns:String}))
                  AND ({env:String} = '' OR env = {env:String})
                GROUP BY ServiceNamespace, ServiceName, env
                LIMIT {{TemplateSql.Limit}}
                """, new Dictionary<string, object> { ["svc"] = svc, ["ns"] = ns, ["env"] = rule.Environment }, r =>
                {
                    var (rowNs, rowSvc, env) = (r.GetString(0), r.GetString(1), r.GetString(2));
                    var v = r.IsDBNull(3) ? double.NaN : Convert.ToDouble(r.GetValue(3));
                    return new TemplateObservation($"service:{(rowNs.Length == 0 ? rowSvc : $"{rowNs}/{rowSvc}")}@{env}", AlertSubjectKind.Service, rowNs, rowSvc, env, "",
                        double.IsFinite(v) ? v : null, Convert.ToInt64(r.GetValue(4)));
                }, ct);
            return rows;
        }
    }

    /// <summary>The p75 of one Core Web Vital, as the Browser views show it (ms; CLS unitless).</summary>
    internal abstract class VitalP75(string vital, string unit) : RumTemplate($"{vital}-p75", $"Browser {vital.ToUpperInvariant()} p75", unit,
        $"quantileTDigestMergeIf(0.75)(Value, Metric = '{vital}')")
    {
        protected override string Rows => $"Metric = '{vital}'";
    }

    internal sealed class LcpP75() : VitalP75("lcp", "ms");

    internal sealed class InpP75() : VitalP75("inp", "ms");

    internal sealed class ClsP75() : VitalP75("cls", "score");

    /// <summary>JavaScript errors per page view.</summary>
    internal sealed class JsErrorRate() : RumTemplate("js-error-rate", "Browser JS errors per page view", "errors per view",
        "sumIf(Count, Metric = 'js_error') / nullIf(sumIf(Count, Metric = 'page_view'), 0)")
    {
        protected override string Rows => "Metric = 'page_view'";
    }

    /// <summary>The p95 of the browser's API requests, all hosts together.</summary>
    internal sealed class ApiP95() : RumTemplate("api-p95", "Browser API p95", "ms", "quantileTDigestMergeIf(0.95)(Value, Metric = 'api_duration')")
    {
        protected override string Rows => "Metric = 'api_duration'";
    }
}
