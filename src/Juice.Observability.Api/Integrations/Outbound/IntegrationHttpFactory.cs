using Microsoft.Extensions.Options;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Integrations.Outbound
{
    /// <summary>
    /// Builds the outbound client of one run or validation from a snapshot of the instance's destinations. Changing the list bumps the instance's version,
    /// so a run holding the old snapshot has its outcome dropped, and its exposure is bounded by the run timeout.
    /// </summary>
    internal sealed class IntegrationHttpFactory(IOptions<IntegrationsHttpOptions> options, IntegrationHttpMetrics metrics, ILoggerFactory loggers) : IIntegrationHttpFactory
    {
        public IIntegrationHttpClient Create(IntegrationInstance instance, IntegrationDescriptor descriptor, IIntegrationSecrets secrets)
            => new IntegrationHttpClient(instance.Id, instance.PluginKey, IntegrationDestinations.Parse(instance.Destinations),
                descriptor.Secrets.Select(s => s.Name).ToHashSet(StringComparer.Ordinal), secrets, options.Value, metrics, loggers.CreateLogger($"Juice.Integration.{instance.PluginKey}"));
    }
}
