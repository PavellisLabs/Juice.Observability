using Juice.Observability.Agents;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Api.Integrations.Health;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Extensibility;
using Juice.Observability.Notifications;

namespace Juice.Observability.Api.Modules
{
    /// <summary>
    /// A module compiled into the platform. Unlike an external module it may map at the tenant root, and at the application root (the agent
    /// listener's API), through an internal-only builder. It registers exactly what it registered before the contract existed, in the same slot.
    /// </summary>
    internal interface IInternalModule : IObservabilityModule
    {
        /// <summary>Routes outside <c>/api/v1</c>, mapped where the platform always mapped them.</summary>
        void MapRoot(IEndpointRouteBuilder app)
        {
        }
    }

    internal static class InternalModuleInfo
    {
        /// <summary>Version and range of the platform itself: an internal module is always the core's own version.</summary>
        public static ModuleInfo Of(string name, string displayName)
            => new(name, displayName, CoreVersion.Current.ToString(), $"[{CoreVersion.Current}]");
    }

    /// <summary>The core as a descriptor: <c>AddJuiceObservability</c> registers its services and routes as it always did.</summary>
    internal sealed class CoreModule : IInternalModule
    {
        public ModuleInfo Info { get; } = InternalModuleInfo.Of("core", "Juice Observability");

        public void ConfigureServices(IModuleServicesBuilder module)
        {
        }
    }

    /// <summary>Agents: <c>AddPlatformAgents</c>, the agent, action-request and bundle endpoints, and the agent listener's API.</summary>
    internal sealed class AgentsModule : IInternalModule
    {
        public ModuleInfo Info { get; } = InternalModuleInfo.Of("agents", "Agents");

        public void ConfigureServices(IModuleServicesBuilder module)
        {
            module.Services.AddPlatformAgents(module.Configuration);
            // The approval and the action request events: the core's until M3, declared by their module now (the same declarations, so no new type version).
            module.AddNotificationTypes(ObservabilityTypes.ActionRequests().ToArray());
        }

        public void MapEndpoints(IModuleEndpointsBuilder endpoints)
        {
            endpoints.Tenant.MapAgentEndpoints();
            endpoints.Tenant.MapActionRequestEndpoints();
            endpoints.Tenant.MapBundleEndpoints();
        }

        // Answers only on the agent listener, and only when agents are enabled (Agents:Enabled).
        void IInternalModule.MapRoot(IEndpointRouteBuilder app) => app.MapAgentApi();
    }

    /// <summary>
    /// Integration instances (integration core I1): the plugin registry, the module's own schema <c>integrations</c>, and the admin API under
    /// <c>/integrations</c>. With no plugin installed it does nothing but hold an empty table.
    /// </summary>
    internal sealed class IntegrationsModule : IInternalModule
    {
        public ModuleInfo Info { get; } = InternalModuleInfo.Of("integrations", "Integrations");

        public void ConfigureServices(IModuleServicesBuilder module)
        {
            module.Services.AddSingleton<IIntegrationPluginComposer>(new IntegrationPluginComposerService());
            module.Services.Configure<IntegrationsOptions>(module.Configuration.GetSection(IntegrationsOptions.Section));
            module.Services.AddSingleton<IIntegrationPluginRegistry, IntegrationPluginRegistry>();
            // The module's migrations run at start, with the modules' (the runner is otherwise registered by the first external module).
            var registry = (ModuleRegistry)module.Services.Last(d => d.ServiceType == typeof(ModuleRegistry)).ImplementationInstance!;
            if (!registry.RunnerRegistered)
            {
                module.Services.AddHostedService<ModuleMigrationRunner>();
                registry.RunnerRegistered = true;
            }
            module.AddModuleData<IntegrationsDbContext>();
            IntegrationHealthComposition.Add(module);
            IntegrationRefsComposition.Add(module);
            Juice.Observability.Api.Integrations.Views.IntegrationViewsComposition.Add(module);
            // I3: the outbound and ingest compositions come first, so their factories win; the defaults fill what they leave unset.
            Juice.Observability.Api.Integrations.Outbound.IntegrationOutboundComposition.Add(module);
            Juice.Observability.Api.Integrations.Ingest.IntegrationIngestComposition.Add(module);
            IntegrationRunServices.AddDefaults(module);
        }

        public void MapEndpoints(IModuleEndpointsBuilder endpoints)
        {
            endpoints.Tenant.MapIntegrationEndpoints();
        }
    }
}
