using Juice.Observability.Api;
using Juice.Observability.Api.Modules;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Notifications;
using Juice.Observability.Tests.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>
    /// The moved features' names and routes (core 2.0 M5, W-29): the temporary switches <c>Modules:{feature}:Internal</c> are gone with D3, which took the last feature
    /// (escalation and chat) out of the core, so every moved feature's name, tenant-root segment and Console route is the module's from the start. No database.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class SwitchTests
    {
        [Fact]
        public void The_core_carries_no_moved_feature_and_its_tenant_roots_match_the_routes()
        {
            using var app = CoreHost.Build();
            var registry = app.Services.GetRequiredService<ModuleRegistry>();
            Assert.Equal(CoreRouteSegments.All.Order(), registry.CoreSegments.Order());
            // Phase 3a assessments and Phase 2a baselines are reserved ahead of their routes.
            Assert.Equal(CoreHost.TenantRootSegments(app).Union(["assessments", "baselines"]).Order(), registry.CoreSegments.Order());
            Assert.DoesNotContain("agents", registry.CoreSegments);
            Assert.DoesNotContain("action-requests", registry.CoreSegments);
            Assert.DoesNotContain("escalation-policies", registry.CoreSegments);
            // Nothing is carried by the core: a moved feature counts as claimed only by a module, so its rows are reported unclaimed until one adopts them.
            Assert.All(CoreMovedFeatures.All.Where(f => f.Name != "slos"), f => Assert.False(registry.Claims(f.Name)));
            // The core and integrations: the only modules the core composes itself.
            Assert.Equal(2, registry.Entries.Count);
        }

        [Fact]
        public void Escalation_names_and_the_escalation_console_route_are_free_for_the_module()
        {
            // D3: the core has no escalation page and no selection endpoints, so the module's name, its tenant-root routes and its Console route and menu key are free.
            var builder = CoreHost.CreateBuilder();
            builder.Services.AddJuiceObservability(builder.Configuration);
            builder.AddObservabilityModule<EscalationStub>();
            using var app = builder.Build();
            app.MapJuiceObservability();
            var registry = app.Services.GetRequiredService<ModuleRegistry>();
            Assert.False(registry.Entries.Single(e => e.Info.Name == "escalation").IsInternal);
            Assert.True(registry.Claims("escalation"));

            // And the Console route and menu key of the page, in a module of another name (the module's own manifest can't be named for it: a route can't start with another module's name).
            var page = CoreHost.CreateBuilder();
            page.Services.AddJuiceObservability(page.Configuration);
            page.AddObservabilityModule<EscalationPage>();
            using var withPage = page.Build();
            Assert.Contains(withPage.Services.GetRequiredService<ModuleRegistry>().Entries, e => e.Info.Name == "escpage" && e.Manifest!.Routes.Any(r => r.Path == "escalation"));
        }

        [Fact]
        public void Correlation_and_capacity_names_are_free_with_no_switch()
        {
            // D1: the core carries neither, so there is nothing to switch off: the names, the route segments and the Console route are the modules' from the start.
            var builder = CoreHost.CreateBuilder();
            builder.Services.AddJuiceObservability(builder.Configuration);
            builder.AddObservabilityModule<CapacityStub>();
            builder.AddObservabilityModule<CorrelationStub>();
            using var app = builder.Build();
            app.MapJuiceObservability();
            var registry = app.Services.GetRequiredService<ModuleRegistry>();
            Assert.False(registry.Entries.Single(e => e.Info.Name == "capacity").IsInternal);
            Assert.True(registry.Claims("capacity") && registry.Claims("correlation"));
            // The module's own services are keyed by its name and nothing else.
            using var scope = app.Services.CreateScope();
            Assert.NotNull(scope.ServiceProvider.GetKeyedService<ITelemetryScopes>("capacity"));
            Assert.NotNull(scope.ServiceProvider.GetKeyedService<ICoreIncidents>("correlation"));
            Assert.NotNull(scope.ServiceProvider.GetKeyedService<IModuleNotifications>("correlation"));
            Assert.Null(scope.ServiceProvider.GetService<ITelemetryScopes>());
            Assert.Null(scope.ServiceProvider.GetService<ICoreIncidents>());
            Assert.Null(scope.ServiceProvider.GetService<IModuleNotifications>());
            // A module can't take another's key: capacity's scopes exist only for capacity.
            Assert.Null(scope.ServiceProvider.GetKeyedService<ITelemetryScopes>("correlation-not-there"));
            // Read-only platform state has no key: it carries no module's identity and no tenant.
            Assert.NotNull(app.Services.GetService<IPlatformSnapshot>());
        }

        [Fact]
        public void Core_console_routes_of_the_moved_pages_are_free_for_modules()
        {
            // The load runs page left the core in D1: its route and menu key are free with no switch.
            var free = CoreHost.CreateBuilder();
            free.Services.AddJuiceObservability(free.Configuration);
            free.AddObservabilityModule<LoadRunsPage>();
            using var freed = free.Build();
            Assert.Contains(freed.Services.GetRequiredService<ModuleRegistry>().Entries, e => e.Info.Name == "load-runs-page" && e.Manifest!.Routes.Any(r => r.Path == "load-runs"));
        }

        public sealed class EscalationPage : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new("escpage", "Escalation selection", "1.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module)
                => module.SetConsoleManifest(new("@juice-js/observability-escpage", [new("escalation", null)], [new ConsoleMenuEntry("escalation", "Escalation selection", "escalation", "campaign", null, 320)]));
        }

        public sealed class LoadRunsPage : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new("load-runs-page", "Load runs", "1.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module)
                => module.SetConsoleManifest(new("@juice-js/observability-load-runs-page", [new("load-runs", null)], [new ConsoleMenuEntry("load-runs", "Load runs", "load-runs", "speed", null, 140)]));
        }

        // ─── Agents ────────────────────────────────────────────────────────────

        [Fact]
        public void Agents_enabled_without_module_refuses_start_names_fix()
        {
            var settings = new Dictionary<string, string?> { ["Agents:Enabled"] = "true" };
            var builder = CoreHost.CreateBuilder(settings);
            builder.Services.AddJuiceObservability(builder.Configuration);
            using var app = builder.Build();
            var refused = Assert.Throws<ModuleCompositionException>(() => app.MapJuiceObservability());
            Assert.Contains("Agents:Enabled", refused.Message);
            Assert.Contains("agents module", refused.Message);
            Assert.Contains("set Agents:Enabled to false", refused.Message);

            // Off, or with the module, it starts.
            var quiet = CoreHost.CreateBuilder();
            quiet.Services.AddJuiceObservability(quiet.Configuration);
            using var started = quiet.Build();
            started.MapJuiceObservability();
            var with = CoreHost.CreateBuilder(settings);
            with.Services.AddJuiceObservability(with.Configuration);
            with.AddObservabilityModule<AgentsStub>();
            using var module = with.Build();
            module.MapJuiceObservability();
        }

        public sealed class AgentsStub : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new("agents", "Agents", "2.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module)
            {
            }
        }
    }
}
