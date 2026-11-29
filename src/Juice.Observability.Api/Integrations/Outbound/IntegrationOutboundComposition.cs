namespace Juice.Observability.Api.Integrations.Outbound
{
    /// <summary>
    /// What the <c>integrations</c> module registers for outbound calls (I3, slice B): the destination list, <see cref="IIntegrationHttpFactory"/> and the metrics.
    /// A stub until slice B fills it. Register the factory with <c>AddSingleton</c>: the defaults only fill what is left unset.
    /// </summary>
    internal static class IntegrationOutboundComposition
    {
        public static void Add(IModuleServicesBuilder module)
        {
        }
    }
}
