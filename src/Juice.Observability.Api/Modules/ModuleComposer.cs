using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Modules
{
    /// <summary>
    /// Composes modules at registration, before <c>Build()</c>: a module outside the core's range, with a bad name or policy, or taking a name that is
    /// not its own is refused here, and a refused module leaves nothing behind in the services (a host never comes up half-composed).
    /// </summary>
    internal static class ModuleComposer
    {
        /// <summary>Creates the registry with <c>core</c>, then composes <c>agents</c> and <c>integrations</c> in the slot the platform always gave them.</summary>
        public static IServiceCollection AddInternalModules(this IServiceCollection services, IConfiguration configuration)
        {
            // Modules:<feature>:Internal (default true; temporary, core 2.0 M5): off, the core composes none of that feature and its name is free for the module that takes it over.
            var on = CoreMovedFeatures.Switched.Where(f => configuration.GetValue(CoreMovedFeatures.SwitchKey(f), true)).ToHashSet(StringComparer.Ordinal);
            var registry = new ModuleRegistry { InternalFeatures = on };
            services.AddSingleton(registry);
            services.AddScoped<ModuleMutations>();
            services.AddScoped<IModuleMutations>(sp => sp.GetRequiredService<ModuleMutations>());
            CoreServices.CoreServicesComposition.Add(services);
            ComposeInternal(services, configuration, registry, new CoreModule(), InternalConsoleManifests.CoreFor(on));
            // The host's composers for module data and alert sources, before any module composes.
            services.AddSingleton<IModuleDataComposer>(new Modules.ModuleData.ModuleDataComposerService());
            services.AddSingleton<IAlertSourceComposer>(new Modules.AlertSources.AlertSourceComposerService());
            services.AddSingleton<IListenerComposer>(new Modules.Listeners.ListenerComposerService());
            if (on.Contains(CoreMovedFeatures.Agents))
            {
                ComposeInternal(services, configuration, registry, new AgentsModule(), InternalConsoleManifests.Agents);
            }
            ComposeInternal(services, configuration, registry, new IntegrationsModule(), InternalConsoleManifests.Integrations);
            return services;
        }

        // The platform's own modules declare their Console manifests here (data in InternalConsoleManifests), through the validator an external module goes through.
        private static void ComposeInternal(IServiceCollection services, IConfiguration configuration, ModuleRegistry registry, IObservabilityModule module, ConsoleManifest manifest)
        {
            var builder = new ModuleServicesBuilder(module.Info, services, configuration, registry);
            module.ConfigureServices(builder);
            builder.SetConsoleManifest(manifest);
            registry.Add(builder.Entry(module, isInternal: true));
        }

        public static IHostApplicationBuilder Compose<T>(IHostApplicationBuilder host) where T : IObservabilityModule, new()
        {
            var registry = host.Services.Where(d => d.ServiceType == typeof(ModuleRegistry)).Select(d => d.ImplementationInstance).OfType<ModuleRegistry>().LastOrDefault()
                ?? throw new ModuleCompositionException("AddObservabilityModule must come after AddJuiceObservability: modules are composed in order, and their migrations run after the core's.");
            var module = new T();
            var info = module.Info ?? throw new ModuleCompositionException($"Module {typeof(T).FullName} has no Info.");
            var name = info.Name ?? "";

            // Reserved names stay refused but those of a moved feature the core has switched off (Modules:<feature>:Internal=false): that module is the one that took it over.
            if (ModuleValidation.Info(info, allowReserved: CoreMovedFeatures.Switched.Contains(name) && !registry.On(name)) is { } invalid)
            {
                throw new ModuleCompositionException($"Module '{name}' is refused: {invalid}");
            }
            if (!CoreVersionRange.TryParse(info.SupportedCore, out var range))
            {
                throw new ModuleCompositionException($"Module '{name}' is refused: SupportedCore '{info.SupportedCore}' is not a version range such as [2.0.0,3.0.0).");
            }
            if (!range.Includes(CoreVersion.Current))
            {
                throw new ModuleCompositionException($"Module '{name}' {info.Version} supports core {info.SupportedCore}, and this is core {CoreVersion.Current}.");
            }
            if (registry.Has(name))
            {
                throw new ModuleCompositionException($"Module '{name}' is refused: a module of that name is already composed.");
            }
            if (registry.CoreSegments.Contains(name))
            {
                throw new ModuleCompositionException($"Module '{name}' is refused: '{name}' is a route of the core under /api/v1/tenants/{{tenantId}}.");
            }

            var services = host.Services;
            // What the module may change is the whole list (Replace, RemoveAll, Insert): a refusal puts back these very descriptors, in this order.
            var before = services.ToList();
            var runner = !registry.RunnerRegistered;
            try
            {
                if (runner)
                {
                    // Before any worker of a module: hosted services start in registration order, and a worker may read its module's tables.
                    services.AddHostedService<ModuleMigrationRunner>();
                }
                var builder = new ModuleServicesBuilder(info, services, host.Configuration, registry);
                module.ConfigureServices(builder);
                registry.Add(builder.Entry(module, isInternal: false));
                // The core services keyed by the module's name, so each knows whose module asks.
                CoreServices.CoreServicesComposition.AddFor(services, name);
            }
            catch (Exception e)
            {
                services.Clear();
                foreach (var descriptor in before)
                {
                    services.Add(descriptor);
                }
                // The types the module appended to the pipeline's options went in as it ran: they leave with its records.
                Juice.Observability.Notifications.NotificationModuleExtensions.TakeBackRefused(services);
                throw e is ModuleCompositionException ? e : new ModuleCompositionException($"Module '{name}' failed to compose: {e.Message}");
            }
            registry.RunnerRegistered = true;
            return host;
        }
    }

    internal sealed class ModuleServicesBuilder(ModuleInfo module, IServiceCollection services, IConfiguration configuration, ModuleRegistry registry) : IModuleServicesBuilder, ICoreModuleBuilder
    {
        private readonly HashSet<string> _policies = new(StringComparer.Ordinal);
        private readonly List<Type> _migrations = [];
        private ConsoleManifest? _manifest;

        public ModuleInfo Module { get; } = module;

        public IServiceCollection Services { get; } = services;

        public IConfiguration Configuration { get; } = configuration;

        public IModuleServicesBuilder AddWorker<TWorker>() where TWorker : class, IHostedService
        {
            Services.AddHostedService<TWorker>();
            return this;
        }

        public IModuleServicesBuilder AddMigrations<TContext>() where TContext : DbContext
        {
            if (_migrations.Contains(typeof(TContext)))
            {
                throw new ModuleCompositionException($"Module '{Module.Name}' declares migrations for {typeof(TContext).Name} twice.");
            }
            _migrations.Add(typeof(TContext));
            return this;
        }

        public IModuleServicesBuilder AddPolicy(string name, params string[] roles)
        {
            if (ModuleValidation.Policy(Module, name, roles) is { } invalid)
            {
                throw new ModuleCompositionException($"Module '{Module.Name}' policy '{name}' is refused: {invalid}");
            }
            // The prefix rule alone lets a module named "platform" reach platform.read: no module redefines a policy that exists.
            if (name is CorePolicies.Read or CorePolicies.Operate || registry.PolicyNames.Contains(name) || !_policies.Add(name))
            {
                throw new ModuleCompositionException($"Module '{Module.Name}' policy '{name}' is refused: the name is already a policy.");
            }
            var distinct = roles.Distinct(StringComparer.Ordinal).ToArray();
            Services.Configure<AuthorizationOptions>(options => options.AddPolicy(name, p => p.RequireRole(distinct)));
            return this;
        }

        public IModuleServicesBuilder SetConsoleManifest(ConsoleManifest manifest)
        {
            if (_manifest is not null)
            {
                throw new ModuleCompositionException($"Module '{Module.Name}' sets its Console manifest twice.");
            }
            _manifest = manifest;
            return this;
        }

        private List<(string Segment, string Owner)> TakenSegments()
            => registry.Entries.SelectMany(e => (e.Manifest?.Routes.Select(r => r.Path).Concat(e.Manifest.Menu.Select(m => m.Route)) ?? [])
                .Select(path => (Segment: InternalConsoleManifests.FirstSegment(path), Owner: e.Info.Name))).Distinct().ToList();

        /// <summary>
        /// The other direction of <see cref="RouteCollision"/>, for a module composed after the one whose route starts with its name: the order modules
        /// are added in doesn't decide. Checked for every external module, with a manifest or without.
        /// </summary>
        private string? NameCollision()
            => TakenSegments().FirstOrDefault(t => t.Segment == Module.Name && t.Owner != Module.Name) is { Owner: not null } own
                ? $"the module name '{Module.Name}' is the first segment of a route of module '{own.Owner}'"
                : null;

        /// <summary>An external module's menu key can't be a core menu id or key (alerts, approvals, the observability-* groups, notifications-admin-*) or another module's.</summary>
        private string? MenuKeyClash(ConsoleManifest manifest)
        {
            foreach (var key in manifest.Menu.Select(m => m.Key))
            {
                if (registry.IsReservedMenuKey(key))
                {
                    return $"the menu key '{key}' is one of the core's";
                }
                if (registry.Entries.FirstOrDefault(e => e.Manifest?.Menu.Any(m => m.Key == key) == true) is { } other)
                {
                    return $"the menu key '{key}' is used by module '{other.Info.Name}'";
                }
            }
            return null;
        }

        /// <summary>
        /// The first segment of an external module's route or menu route can't be one the Console's core uses, another module's name, or the first
        /// segment of a route another module declared: the Console would route a page to the wrong module. The Console refuses the same.
        /// </summary>
        private string? RouteCollision(ConsoleManifest manifest)
        {
            var taken = TakenSegments();
            foreach (var path in manifest.Routes.Select(r => r.Path).Concat(manifest.Menu.Select(m => m.Route)))
            {
                var segment = InternalConsoleManifests.FirstSegment(path);
                if (registry.IsReservedSegment(segment))
                {
                    return $"the route '{path}' starts with '{segment}', which a core page uses";
                }
                if (segment != Module.Name && registry.Has(segment))
                {
                    return $"the route '{path}' starts with '{segment}', the name of another module";
                }
                var owner = taken.FirstOrDefault(t => t.Segment == segment && t.Owner != Module.Name).Owner;
                if (owner is not null)
                {
                    return $"the route '{path}' starts with '{segment}', which module '{owner}' uses";
                }
            }
            return null;
        }

        /// <summary>What the module declared, validated: the manifest may name only core policies and the module's own.</summary>
        public ModuleEntry Entry(IObservabilityModule module, bool isInternal)
        {
            if (_manifest is not null && ModuleValidation.Manifest(_manifest, Module, _policies, isInternal) is { } invalid)
            {
                throw new ModuleCompositionException($"Module '{Module.Name}' Console manifest is refused: {invalid}");
            }
            // The internal modules share the core's library; an external module's package is its own, and no two modules use the same one.
            if (!isInternal && _manifest is not null && registry.Entries.Any(e => e.Manifest?.Package == _manifest.Package))
            {
                throw new ModuleCompositionException($"Module '{Module.Name}' Console manifest is refused: package '{_manifest.Package}' belongs to another module.");
            }
            if (!isInternal && _manifest is not null && RouteCollision(_manifest) is { } collision)
            {
                throw new ModuleCompositionException($"Module '{Module.Name}' Console manifest is refused: {collision}");
            }
            if (!isInternal && (NameCollision() ?? (_manifest is null ? null : MenuKeyClash(_manifest))) is { } clash)
            {
                throw new ModuleCompositionException($"Module '{Module.Name}' Console manifest is refused: {clash}");
            }
            return new ModuleEntry(module, isInternal, _manifest, _policies, _migrations);
        }
    }
}
