using System.Diagnostics.Metrics;
using Juice.Observability.Api;
using Juice.Observability.Data;

namespace Juice.Observability.Tests.Incidents
{
    /// <summary>The <c>type</c> attribute is exported for the incident notice counter only, not for every exported meter's instruments.</summary>
    public class IncidentMetricKeyTests
    {
        [Fact]
        public void Type_is_kept_for_the_incident_notice_counter_only()
        {
            using var own = new Meter(WorkerPulse.MeterName);
            using var framework = new Meter("Npgsql");
            var notices = PlatformTelemetry.View(own.CreateCounter<long>("juice.incident.notices"))!;
            var other = PlatformTelemetry.View(own.CreateCounter<long>("juice.observability.other"))!;
            var npgsql = PlatformTelemetry.View(framework.CreateCounter<long>("juice.incident.notices"))!;

            Assert.Contains("type", notices.TagKeys!);
            Assert.Contains("outcome", notices.TagKeys!);
            Assert.DoesNotContain("type", other.TagKeys!);
            Assert.DoesNotContain("type", npgsql.TagKeys!);
            Assert.DoesNotContain("type", PlatformTelemetry.AllowedKeys);
        }
    }
}
