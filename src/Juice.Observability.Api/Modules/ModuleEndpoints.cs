using Juice.Observability.Extensibility;
using Microsoft.AspNetCore.Authorization;

namespace Juice.Observability.Api.Modules
{
    /// <summary>Maps what modules add to the API, from the two places the platform maps its routes.</summary>
    internal static class ModuleEndpoints
    {
        /// <summary>
        /// Inside the tenant mapping of <c>MapInventoryEndpoints</c>: <c>/modules</c> on <paramref name="api"/> (the group with the read policy),
        /// the internal modules at <paramref name="tenant"/>'s root, and every external module under <c>{tenant}/{name}</c>. Each of those groups
        /// is the tenant group or a child of it, so the core's tenant filter and the read policy apply to every module route.
        /// </summary>
        public static void Map(RouteGroupBuilder api, RouteGroupBuilder tenant)
        {
            var registry = ((IEndpointRouteBuilder)api).ServiceProvider.GetRequiredService<ModuleRegistry>();
            api.MapGet("/modules", async (ModuleRegistry modules, Capabilities.CapabilityProbes probes, CancellationToken ct) => Results.Ok(await DescribeAsync(modules, probes, ct)));
            foreach (var entry in registry.Entries)
            {
                if (entry.IsInternal)
                {
                    entry.Module.MapEndpoints(new InternalEndpoints(entry.Info, tenant));
                    continue;
                }
                var group = tenant.MapGroup("/" + entry.Info.Name).WithMetadata(new ModuleEndpointMetadata(entry.Info.Name));
                entry.Module.MapEndpoints(new ExternalEndpoints(entry.Info, group));
            }
        }

        /// <summary>
        /// The floor can't be lowered: a module endpoint may add requirements, never allow anonymous callers past the core's read policy. Run once
        /// every route is mapped (<c>MapJuiceObservability</c>), so the refusal comes before the host starts, when endpoints are built.
        /// </summary>
        public static void VerifyFloor(IEndpointRouteBuilder app)
        {
            if (!app.ServiceProvider.GetRequiredService<ModuleRegistry>().Entries.Any(e => !e.IsInternal))
            {
                return;
            }
            foreach (var endpoint in app.DataSources.SelectMany(d => d.Endpoints))
            {
                if (endpoint.Metadata.GetMetadata<ModuleEndpointMetadata>() is { } module && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
                {
                    throw new ModuleCompositionException($"Module '{module.Module}' maps an anonymous endpoint ({(endpoint as RouteEndpoint)?.RoutePattern.RawText}); module routes need the platform.read policy.");
                }
            }
        }

        /// <summary>
        /// Routes outside <c>/api/v1</c> that internal modules own, in the slot the platform always mapped them, and the endpoints
        /// of every module listener (core 2.0 M5): under its prefix, for its port, with no core authorization (the module authenticates, W-29).
        /// </summary>
        public static void MapRoot(IEndpointRouteBuilder app)
        {
            var registry = app.ServiceProvider.GetRequiredService<ModuleRegistry>();
            foreach (var entry in registry.Entries)
            {
                (entry.Module as IInternalModule)?.MapRoot(app);
            }
            foreach (var listener in app.ServiceProvider.GetServices<Listeners.ModuleListenerRegistration>())
            {
                var port = listener.Port;
                // The connection's own port decides, as the agent API's does: the Host header is the caller's to write, and a host that never calls
                // UseObservabilityModuleListeners must not serve the module's endpoints on its main port either.
                var group = app.MapGroup(listener.Spec.PathPrefix.TrimEnd('/')).RequireHost($"*:{port}").AllowAnonymous()
                    .WithMetadata(new Listeners.ModuleListenerMetadata(listener.Module))
                    .AddEndpointFilter(async (context, next) => context.HttpContext.Connection.LocalPort == port ? await next(context) : Results.NotFound());
                listener.Map(group);
            }
        }

        /// <summary>
        /// A host that enables agents (<c>Agents:Enabled</c>) with no agents module refuses to start, and says what to do: an enrolled agent would otherwise find
        /// nothing there, or the half of a feature (W-29). Only a module named <c>agents</c> counts: the core carries no agents of its own any more (core 2.0 M5 D2).
        /// </summary>
        public static void RequireAgentsModule(IEndpointRouteBuilder app)
        {
            var services = app.ServiceProvider;
            if (services.GetRequiredService<IConfiguration>().GetValue("Agents:Enabled", false) && !services.GetRequiredService<ModuleRegistry>().Has(Data.CoreMovedFeatures.Agents))
            {
                throw new ModuleCompositionException("Agents:Enabled is true and this host has no 'agents' module. Install and add the agents module, or set Agents:Enabled to false.");
            }
        }

        private static async Task<ModulesDto> DescribeAsync(ModuleRegistry registry, Capabilities.CapabilityProbes probes, CancellationToken ct)
        {
            var items = await Task.WhenAll(registry.Entries.Select(async e =>
                new ModuleDto(e.Info.Name, e.Info.DisplayName, e.Info.Version, e.Info.Name == "core" ? "core" : "module", e.Info.SupportedCore, e.Manifest,
                    await probes.OfAsync(e.Info.Name, ct))));
            return new ModulesDto(CoreVersion.Current.ToString(), items, registry.Unclaimed);
        }

        private sealed class ExternalEndpoints(ModuleInfo module, RouteGroupBuilder tenant) : IModuleEndpointsBuilder
        {
            public ModuleInfo Module { get; } = module;

            public RouteGroupBuilder Tenant { get; } = tenant;
        }

        /// <summary>For the platform's own modules: <c>Tenant</c> is the tenant root, with no module metadata (they never use <see cref="IModuleMutations"/>).</summary>
        private sealed class InternalEndpoints(ModuleInfo module, RouteGroupBuilder tenant) : IModuleEndpointsBuilder
        {
            public ModuleInfo Module { get; } = module;

            public RouteGroupBuilder Tenant { get; } = tenant;
        }
    }
}
