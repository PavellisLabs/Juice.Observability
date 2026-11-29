using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Integrations.Ingest
{
    /// <summary>
    /// What the <c>integrations</c> module registers for a plugin's own telemetry (I3, slice C): <see cref="IIntegrationTelemetryFactory"/> and its options.
    /// Registered with <c>AddSingleton</c>: the defaults only fill what is left unset.
    /// </summary>
    internal static class IntegrationIngestComposition
    {
        public static void Add(IModuleServicesBuilder module) => AddOptions(module.Services, module.Configuration);

        internal static void AddOptions(IServiceCollection services, IConfiguration configuration)
        {
            services.AddOptions<IntegrationsOtlpOptions>().Bind(configuration.GetSection(IntegrationsOtlpOptions.Section)).ValidateOnStart();
            services.AddSingleton<IValidateOptions<IntegrationsOtlpOptions>, IntegrationsOtlpOptionsValidator>();
            services.AddSingleton<IIntegrationTelemetryFactory, IntegrationTelemetryFactory>();
        }
    }
}
