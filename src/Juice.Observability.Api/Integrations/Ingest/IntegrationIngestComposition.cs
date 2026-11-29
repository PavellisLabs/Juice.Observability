namespace Juice.Observability.Api.Integrations.Ingest
{
    /// <summary>
    /// What the <c>integrations</c> module registers for a plugin's own telemetry (I3, slice C): <see cref="IIntegrationTelemetryFactory"/> and its options.
    /// A stub until slice C fills it. Register the factory with <c>AddSingleton</c>: the defaults only fill what is left unset.
    /// </summary>
    internal static class IntegrationIngestComposition
    {
        public static void Add(IModuleServicesBuilder module)
        {
        }
    }
}
