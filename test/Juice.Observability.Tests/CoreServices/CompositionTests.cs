using System.Text.Json;
using Juice.Observability.Api;
using Juice.Observability.Api.Modules;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;
using Juice.Observability.Tests.Workers;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.CoreServices
{
    /// <summary>Composition of the seams for an external module that takes a core feature over (core 2.0 M4, W-28). No database.</summary>
    [Trait("Milestone", "C2-M4")]
    public sealed class CompositionTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static WebApplicationBuilder Core()
        {
            var builder = CoreHost.CreateBuilder();
            builder.Services.AddJuiceObservability(builder.Configuration);
            return builder;
        }

        [Fact]
        public void Moved_key_claimed_once_second_refused()
        {
            var builder = Core();
            builder.AddObservabilityModule<ClaimA>();
            var second = Assert.Throws<ModuleCompositionException>(() => builder.AddObservabilityModule<ClaimB>());
            Assert.Contains("already declared", second.Message);
            Assert.Contains("claim-a", second.Message);
            // A refused module leaves nothing of its claim behind.
            Assert.DoesNotContain(builder.Services, d => d.IsKeyedService && Equals(d.ServiceKey, AlertSourceKeys.Key("claim-b", External.Template)));
            Assert.DoesNotContain(builder.Services, d => d.ServiceType == typeof(ModuleAlertSourceDeclaration) && ((ModuleAlertSourceDeclaration)d.ImplementationInstance!).Module == "claim-b");
        }

        [Fact]
        public void Unmoved_unprefixed_template_refused()
        {
            var e = Assert.Throws<ModuleCompositionException>(() => Core().AddObservabilityModule<UnmovedClaim>());
            Assert.Contains("'claim-c.<name>'", e.Message);
        }

        [Fact]
        public void Core_only_no_slo_routes_workers_manifest_or_claim()
        {
            var builder = Core();
            using var app = builder.Build();
            app.MapJuiceObservability();

            // The base's routes and hosted services are the snapshots, which hold no SLO line.
            Assert.DoesNotContain(CoreHost.Routes(app), r => r.Contains("}/slos"));
            Assert.DoesNotContain(CoreHost.HostedServices(builder.Services, app.Services), l => l.Contains(".Slos."));

            var registry = app.Services.GetRequiredService<ModuleRegistry>();
            Assert.False(registry.Has("slos"));
            Assert.DoesNotContain(registry.Entries, e => e.Manifest?.Routes.Any(r => r.Path.StartsWith("slos", StringComparison.Ordinal)) == true
                || e.Manifest?.Menu.Any(m => m.Key == "slos") == true);
            Assert.DoesNotContain("slos", CoreRouteSegments.All);
            using var scope = app.Services.CreateScope();
            Assert.Null(scope.ServiceProvider.GetKeyedService<IAlertSource>(AlertSourceKeys.Key("slos", External.Template)));
            Assert.DoesNotContain(app.Services.GetServices<ModuleAlertSourceDeclaration>(), d => d.Template == External.Template);
        }

        [Fact]
        public void External_slos_name_is_free_and_the_other_reserved_names_stay_the_cores()
        {
            var off = Core();
            off.AddObservabilityModule<ExternalSlos>();
            using var app = off.Build();
            app.MapJuiceObservability();
            var registry = app.Services.GetRequiredService<ModuleRegistry>();
            var entry = Assert.Single(registry.Entries, e => e.Info.Name == External.Name);
            Assert.False(entry.IsInternal);
            Assert.Equal(External.Package, entry.Manifest!.Package);
            // Its worker, its claim and the managed rules of the claim are the module's.
            Assert.Contains(app.Services.GetServices<LeasedWorkerRegistration>(), w => w.Module == External.Name && w.Name == External.Name);
            Assert.Contains(app.Services.GetServices<ModuleAlertSourceDeclaration>(), d => d is { Module: External.Name, Template: External.Template });
            using var scope = app.Services.CreateScope();
            Assert.NotNull(scope.ServiceProvider.GetKeyedService<IAlertSource>(AlertSourceKeys.Key(External.Name, External.Template)));
            Assert.NotNull(scope.ServiceProvider.GetKeyedService<IManagedAlertRules>(AlertSourceKeys.Key(External.Name, External.Template)));
            Assert.NotNull(scope.ServiceProvider.GetKeyedService<IModuleSystemWrites>(External.Name));

            Assert.Contains("reserved", Assert.Throws<ModuleCompositionException>(() => Core().AddObservabilityModule<ReservedAgents>()).Message);
            Assert.Contains("reserved", Assert.Throws<ModuleCompositionException>(() => Core().AddObservabilityModule<ReservedPlatform>()).Message);
        }

        [Fact]
        public async Task LeasedWorkerStatus_other_module_name_refused()
        {
            await using var host = await ModuleTestHost.StartAsync(b =>
            {
                b.AddObservabilityModule<WorkerModule>();
                b.AddObservabilityModule<OtherWorkerModule>();
            });
            await using var scope = host.App.Services.CreateAsyncScope();
            var mine = scope.ServiceProvider.GetRequiredKeyedService<ILeasedWorkerStatus>("wrk");

            // Another module's worker, a worker of the core, one nobody registered: refused before anything is asked of the database.
            foreach (var name in new[] { "other", "rules", "discovery", "nobody" })
            {
                await Assert.ThrowsAsync<ArgumentException>(() => mine.IsHeldAsync(name, Ct));
            }
            // The three that act in a module's name have no unkeyed form: only the keyed ones resolve.
            Assert.Null(scope.ServiceProvider.GetService<ILeasedWorkerStatus>());
            Assert.Null(scope.ServiceProvider.GetService<IModuleSystemWrites>());
            Assert.Null(scope.ServiceProvider.GetService<ITemplateTelemetryFactory>());
            Assert.Null(host.App.Services.GetService<ITemplateTelemetryFactory>());
            Assert.NotNull(scope.ServiceProvider.GetKeyedService<IModuleSystemWrites>("wrk"));
            Assert.NotNull(host.App.Services.GetKeyedService<ITemplateTelemetryFactory>("other"));
        }

        [Fact]
        public void SourceAlert_keeps_its_seven_argument_form()
        {
            var id = Guid.NewGuid();
            var at = DateTimeOffset.UtcNow;
            var alert = new SourceAlert(id, "rule", "dedup", "subject", "Firing", at, 2.5);
            var (a, b, c, d, e, f, g) = alert;
            Assert.Equal((id, "rule", "dedup", "subject", "Firing", at, 2.5), (a, b, c, d, e, f, g));
            Assert.Equal((null, null), (alert.ResolvedAt, alert.Severity));
        }

        [Fact]
        public async Task Modules_answers_db_down_unclaimed_null()
        {
            // No database behind the host: the probe can't say, so /modules says nothing about unclaimed (null), and still answers.
            await using var host = await ModuleTestHost.StartAsync();
            await host.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
            Assert.Null(await UnclaimedAsync(host));
        }

        internal static async Task<string[]?> UnclaimedAsync(ModuleTestHost host)
        {
            using var client = host.As("viewer");
            var response = await client.GetAsync("/api/v1/modules", Ct);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            return json.RootElement.TryGetProperty("unclaimed", out var unclaimed) && unclaimed.ValueKind == JsonValueKind.Array
                ? [.. unclaimed.EnumerateArray().Select(e => e.GetString()!)] : null;
        }
    }
}
