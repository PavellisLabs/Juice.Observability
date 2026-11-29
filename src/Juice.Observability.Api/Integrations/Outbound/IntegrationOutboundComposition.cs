using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Juice.Observability.Api.Integrations.Outbound
{
    /// <summary>
    /// What the <c>integrations</c> module registers for a plugin's outbound calls (W-27): the options, the metric and the factory that takes the place of the
    /// default one (which refuses every call). The factory is registered with <c>AddSingleton</c>: the last registration wins, and the defaults only fill what is left unset.
    /// </summary>
    internal static class IntegrationOutboundComposition
    {
        public static void Add(IModuleServicesBuilder module)
        {
            module.Services.Configure<IntegrationsHttpOptions>(module.Configuration.GetSection(IntegrationsHttpOptions.Section));
            module.Services.TryAddSingleton(_ => new IntegrationHttpMetrics());
            module.Services.AddSingleton<IIntegrationHttpFactory, IntegrationHttpFactory>();
        }
    }
}
