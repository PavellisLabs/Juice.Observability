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
    /// The switches <c>Modules:{escalation|agents}:Internal</c> (core 2.0 M5, W-29; correlation and capacity left the core in D1 and have none): with one off, the core
    /// composes none of that feature, and its name is free for the module that took it over. No database.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class SwitchTests
    {
        private const string Tenant = "/api/v1/tenants/{tenantId:guid}/";

        // What each feature adds to the base host's routes and hosted services: the lines a switch off must take out, and no others.
        private static readonly Dictionary<string, Func<string, bool>> RouteLines = new()
        {
            [CoreMovedFeatures.Escalation] = r => r.Contains(" " + Tenant + "escalation-policies"),
            [CoreMovedFeatures.Agents] = r => r.Contains(" /agent/v1/") || r.Contains(Tenant + "agents") || r.Contains(Tenant + "action-requests"),
        };

        private static readonly Dictionary<string, Func<string, bool>> ServiceLines = new()
        {
            [CoreMovedFeatures.Escalation] = _ => false,
            [CoreMovedFeatures.Agents] = s => s.EndsWith(".ActionRequestSweeper", StringComparison.Ordinal),
        };

        private static string Snapshot(string file, [System.Runtime.CompilerServices.CallerFilePath] string here = "")
            => File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "..", "Modules", file)).ReplaceLineEndings("\n");

        private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        public static TheoryData<string> Features => new(CoreMovedFeatures.Switched);

        [Theory]
        [MemberData(nameof(Features))]
        public void Switch_off_feature_snapshots_equal_base_minus_feature(string feature)
        {
            var builder = CoreHost.CreateBuilder(M5.Off(feature));
            builder.Services.AddJuiceObservability(builder.Configuration);
            var services = builder.Services;
            using var app = builder.Build();
            app.MapJuiceObservability();

            // The routes: the base snapshot (switches on), less exactly this feature's lines.
            var expected = Lines(Snapshot("core-routes.snapshot.txt")).Where(l => !RouteLines[feature](l)).ToList();
            Assert.NotEmpty(expected);
            Assert.Equal(expected, CoreHost.Routes(app).Where(r => !r.Contains(" /api/v1/modules |")));
            // The base has the feature's lines at all: the snapshot is the proof the filter takes something out (escalation and agents have routes).
            Assert.Contains(Lines(Snapshot("core-routes.snapshot.txt")), l => RouteLines[feature](l));

            // The hosted services, in order.
            Assert.Equal(Lines(Snapshot("hosted-services.snapshot.txt")).Where(l => !ServiceLines[feature](l)), CoreHost.HostedServices(services, app.Services));

            // The Console's manifests: the feature's pages and entries are the module's, so they are gone from the core's.
            var registry = app.Services.GetRequiredService<ModuleRegistry>();
            Assert.DoesNotContain(feature, registry.InternalFeatures);
            var core = registry.Entries.Single(e => e.Info.Name == "core").Manifest!;
            var all = InternalConsoleManifests.CoreFor(CoreMovedFeatures.Switched);
            var gone = feature switch
            {
                CoreMovedFeatures.Escalation => new[] { "escalation" },
                _ => [],
            };
            Assert.Equal(all.Routes.Select(r => r.Path).Where(p => !gone.Contains(p)), core.Routes.Select(r => r.Path));
            Assert.Equal(all.Menu.Select(m => m.Key).Where(k => !gone.Contains(k)), core.Menu.Select(m => m.Key));
            Assert.Equal(feature != CoreMovedFeatures.Agents, registry.Has("agents"));
            Assert.Equal(feature != CoreMovedFeatures.Agents ? 3 : 2, registry.Entries.Count);
            // Its reserved segments are free, and the others still the core's.
            foreach (var other in CoreMovedFeatures.Switched.Where(f => f != feature))
            {
                Assert.Contains(other, registry.InternalFeatures);
            }
        }

        [Fact]
        public void Switches_on_leave_the_base_host_as_it_was()
        {
            using var app = CoreHost.Build();
            var registry = app.Services.GetRequiredService<ModuleRegistry>();
            Assert.Equal(CoreMovedFeatures.Switched.Order(), registry.InternalFeatures.Order());
            Assert.Equal(CoreRouteSegments.All.Order(), registry.CoreSegments.Order());
            Assert.Equal(CoreHost.TenantRootSegments(app).Order(), registry.CoreSegments.Order());
            // Carried by the core, so they count as claimed: nothing is reported unclaimed for a feature the core still reads.
            Assert.All(CoreMovedFeatures.Switched, f => Assert.True(registry.Claims(f)));
        }

        [Fact]
        public void Switched_off_segments_are_free_and_the_tenant_roots_still_match()
        {
            using var app = CoreHost.Build(settings: M5.Off(CoreMovedFeatures.Agents, CoreMovedFeatures.Escalation));
            var registry = app.Services.GetRequiredService<ModuleRegistry>();
            Assert.Equal(CoreHost.TenantRootSegments(app).Order(), registry.CoreSegments.Order());
            Assert.DoesNotContain("agents", registry.CoreSegments);
            Assert.DoesNotContain("action-requests", registry.CoreSegments);
            Assert.DoesNotContain("escalation-policies", registry.CoreSegments);
            Assert.All(CoreMovedFeatures.Switched, f => Assert.False(registry.Claims(f)));
        }

        // ─── The names are free only when the core has let go ──────────────────

        [Fact]
        public void A_moved_feature_name_is_refused_while_the_core_carries_it()
        {
            foreach (var compose in new Action<WebApplicationBuilder>[]
            {
                b => b.AddObservabilityModule<EscalationStub>(),
            })
            {
                var builder = CoreHost.CreateBuilder();
                builder.Services.AddJuiceObservability(builder.Configuration);
                Assert.Contains("reserved", Assert.Throws<ModuleCompositionException>(() => compose(builder)).Message);
            }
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
        public void Core_console_route_is_free_for_a_module_only_when_its_page_is_gone()
        {
            var on = CoreHost.CreateBuilder();
            on.Services.AddJuiceObservability(on.Configuration);
            Assert.Contains("which a core page uses", Assert.Throws<ModuleCompositionException>(() => on.AddObservabilityModule<EscalationPage>()).Message);
            var off = CoreHost.CreateBuilder(M5.Off(CoreMovedFeatures.Escalation));
            off.Services.AddJuiceObservability(off.Configuration);
            off.AddObservabilityModule<EscalationPage>();
            using var app = off.Build();
            Assert.Contains(app.Services.GetRequiredService<ModuleRegistry>().Entries, e => e.Info.Name == "escpage" && e.Manifest!.Routes.Any(r => r.Path == "escalation"));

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
            var settings = new Dictionary<string, string?>(M5.Off(CoreMovedFeatures.Agents)) { ["Agents:Enabled"] = "true" };
            var builder = CoreHost.CreateBuilder(settings);
            builder.Services.AddJuiceObservability(builder.Configuration);
            using var app = builder.Build();
            var refused = Assert.Throws<ModuleCompositionException>(() => app.MapJuiceObservability());
            Assert.Contains("Agents:Enabled", refused.Message);
            Assert.Contains("agents module", refused.Message);
            Assert.Contains("set Agents:Enabled to false", refused.Message);

            // Off, or with the module, it starts.
            var quiet = CoreHost.CreateBuilder(M5.Off(CoreMovedFeatures.Agents));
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
