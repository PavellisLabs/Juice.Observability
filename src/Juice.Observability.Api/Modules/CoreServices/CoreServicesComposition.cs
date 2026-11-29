using Juice.Observability.Api.Modules.ModuleData;
using Juice.Observability.Api.Modules.MovedFeatures;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Juice.Observability.Notifications;
using Juice.Observability.Rules;
using Juice.Observability.Signals;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Modules.CoreServices
{
    /// <summary>
    /// Registers the core services a module reaches the core through (core 2.0 M4, W-28): once for the host, then once per external module the same ones
    /// keyed by its name, so the service knows whose module is asking (the workers it may ask about, the operations it may write, the caller its queries
    /// carry). A refused module's registrations are put back with the rest of its own.
    /// </summary>
    internal static class CoreServicesComposition
    {
        /// <summary>The host's services, registered with the platform: nothing a module needs but the services themselves.</summary>
        public static void Add(IServiceCollection services)
        {
            services.TryAddSingleton<PlatformTenantCache>();
            services.TryAddScoped<SystemWriteScope>(sp =>
            {
                var scope = new SystemWriteScope();
                // The module contexts of the scope join a transaction a managed-rules call begins, and leave it when it ends.
                scope.Enlist = (transaction, ct) => sp.GetService<ModuleDataSession>() is { } modules ? modules.EnlistAsync(transaction, ct) : Task.CompletedTask;
                scope.Release = ct => sp.GetService<ModuleDataSession>() is { } modules ? modules.ReleaseAsync(ct) : Task.CompletedTask;
                return scope;
            });
            services.TryAddScoped<VerifiedRequests>();
            services.TryAddScoped<ICoreDirectory, CoreDirectory>();
            services.TryAddScoped<ICoreCorrelationReads, CoreCorrelationReads>();
            // Read-only, no tenant data: nothing here is a module's to ask about, so no key.
            services.TryAddSingleton<IPlatformSnapshot>(sp => new PlatformSnapshot(sp.GetRequiredService<PlatformSampler>(), sp.GetRequiredService<PlatformStatusService>()));
            // The three that act in a module's name are keyed by it and by nothing else: there is no unkeyed form to resolve by mistake.
            services.TryAddSingleton<MovedFeatureProbe>();
            services.AddSingleton<IStartupFilter, MovedFeatureProbeStartup>();
        }

        /// <summary>The same services for one external module, keyed by its name.</summary>
        public static void AddFor(IServiceCollection services, string module)
        {
            services.AddKeyedSingleton<ITemplateTelemetryFactory>(module, (sp, _) => Telemetry(sp, module));
            services.AddKeyedScoped<ILeasedWorkerStatus>(module, (sp, _) => Status(sp, module));
            services.AddKeyedScoped<IModuleSystemWrites>(module, (sp, _) => Writes(sp, module));
            // Core 2.0 M5: the same rule, for what acts in a module's name or is tagged with it: keyed by the module, no unkeyed form.
            services.AddKeyedScoped<ITelemetryScopes>(module, (sp, _) => new TelemetryScopes(sp.GetRequiredService<PlatformDbContext>(), sp.GetRequiredService<PlatformTenantCache>(),
                sp.GetRequiredService<ClickHouseTelemetrySource>(), sp.GetRequiredService<SignalPacks>(), sp.GetRequiredService<IOptions<PlatformOptions>>(), module));
            services.AddKeyedScoped<ICoreIncidents>(module, (sp, _) => new Incidents.CoreIncidents(sp.GetRequiredService<PlatformDbContext>(), sp.GetRequiredService<PlatformTenantCache>(),
                sp.GetRequiredService<ModuleMutations>(), sp.GetRequiredService<TimeProvider>(), module));
            services.AddKeyedScoped<IModuleNotifications>(module, (sp, _) => ModuleNotificationSender.For(sp, module));
        }

        private static TemplateTelemetryFactory Telemetry(IServiceProvider sp, string module)
            => new(sp.GetRequiredService<ClickHouseTelemetrySource>(), sp.GetRequiredService<IOptions<PlatformOptions>>(), module);

        private static LeasedWorkerStatus Status(IServiceProvider sp, string module)
            => new(sp.GetRequiredService<PlatformDbContext>(), sp.GetServices<LeasedWorkerRegistration>().ToList(), module);

        private static ModuleSystemWrites Writes(IServiceProvider sp, string module)
            => new(sp.GetRequiredService<PlatformDbContext>(), sp.GetRequiredService<PlatformTenantCache>(), sp.GetRequiredService<SystemWriteScope>(),
                sp.GetRequiredService<TimeProvider>(), sp, module);
    }
}
