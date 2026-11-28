using Juice.Observability.Api.Endpoints;

namespace Juice.Observability.Api.Integrations.Views
{
    /// <summary>What the <c>integrations</c> module registers to show its references and mappings in the core's views (evidence sections, topology edges).</summary>
    internal static class IntegrationViewsComposition
    {
        public static void Add(IModuleServicesBuilder module)
        {
            module.AddEvidenceContributor<ServiceRefsContributor>().AddEvidenceContributor<ResourceRefsContributor>();
            module.Services.AddScoped<ITopologyEdgeSource, IntegrationTopologyEdges>();
        }
    }
}
