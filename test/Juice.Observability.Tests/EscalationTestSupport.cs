using Juice.Observability.Extensibility;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// The escalation module's seam, as a test stands in for it (core 2.0 M5 D3): the core selects no escalation policy itself, so a test that needs an alert to escalate
    /// registers the one selector the host takes, which returns the policy key it was given. The pipeline's policy of that key is still the test's to create.
    /// </summary>
    internal static class EscalationTestSupport
    {
        public static IServiceCollection UseEscalationSelector(this IServiceCollection services, string key)
        {
            services.RemoveAll<IAlertEscalationSelector>();
            services.AddScoped<IAlertEscalationSelector>(_ => new FixedSelector(key));
            return services;
        }

        private sealed class FixedSelector(string key) : IAlertEscalationSelector
        {
            public Task<string?> SelectAsync(AlertEscalationContext alert, CancellationToken ct) => Task.FromResult<string?>(key);
        }
    }
}
