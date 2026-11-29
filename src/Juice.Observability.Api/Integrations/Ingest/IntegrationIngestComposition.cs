namespace Juice.Observability.Api.Integrations.Ingest
{
    /// <summary>
    /// What the <c>integrations</c> module registers for a plugin's own telemetry (I3, slice C): <see cref="IIntegrationTelemetryFactory"/> and its options.
    /// Registered with <c>AddSingleton</c>: the defaults only fill what is left unset.
    /// </summary>
    internal static class IntegrationIngestComposition
    {
        public static void Add(IModuleServicesBuilder module)
        {
            module.Services.Configure<IntegrationsOtlpOptions>(module.Configuration.GetSection(IntegrationsOtlpOptions.Section));
            module.Services.AddSingleton<IIntegrationTelemetryFactory, IntegrationTelemetryFactory>();
        }
    }
}
