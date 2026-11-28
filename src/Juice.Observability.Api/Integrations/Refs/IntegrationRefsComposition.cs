using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>What the <c>integrations</c> module registers for external references, mappings and relationship evidence (the sinks are made per run).</summary>
    internal static class IntegrationRefsComposition
    {
        public static void Add(IModuleServicesBuilder module)
        {
            module.Services.TryAddScoped<IntegrationRefSweeper>();
        }
    }
}
