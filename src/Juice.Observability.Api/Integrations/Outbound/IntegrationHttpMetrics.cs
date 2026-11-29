using System.Diagnostics.Metrics;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Integrations.Outbound
{
    /// <summary>
    /// <c>juice.integration.http.requests{plugin,instance,destination,result}</c> (W-27). <c>destination</c> is the list entry's <c>host:port</c>, or
    /// <c>unlisted</c>: never the host the plugin asked for, so a plugin can't grow the label set. <c>instance</c> is the id (N format).
    /// </summary>
    internal sealed class IntegrationHttpMetrics : IDisposable
    {
        public const string Unlisted = "unlisted";

        private readonly Meter _meter;
        private readonly Counter<long> _requests;

        public IntegrationHttpMetrics() : this(WorkerPulse.MeterName)
        {
        }

        /// <param name="meterName">The platform's meter; a test names its own, so what it creates is never among the platform's instruments.</param>
        internal IntegrationHttpMetrics(string meterName)
        {
            _meter = new Meter(meterName);
            _requests = _meter.CreateCounter<long>("juice.integration.http.requests", "{request}", "Outbound calls of integration plugins by plugin, instance, destination and result");
        }

        public void Count(string plugin, Guid instance, string destination, string result)
            => _requests.Add(1, new KeyValuePair<string, object?>("plugin", plugin), new KeyValuePair<string, object?>("instance", instance.ToString("N")),
                new KeyValuePair<string, object?>("destination", destination), new KeyValuePair<string, object?>("result", result));

        /// <summary><c>ok</c>, <c>http_error</c>, <c>timeout</c>, <c>failed</c> or <c>refused_&lt;reason&gt;</c> (the reason name in lowercase, as the other metrics' reasons are).</summary>
        public static string Refused(IntegrationEgressRefusal reason) => "refused_" + reason.ToString().ToLowerInvariant();

        public void Dispose() => _meter.Dispose();
    }
}
