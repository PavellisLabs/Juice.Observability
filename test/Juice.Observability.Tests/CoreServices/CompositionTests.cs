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

        internal static readonly Dictionary<string, string?> SwitchOff = new() { ["Modules:slos:Internal"] = "false" };

        private static WebApplicationBuilder Core(bool internalSlos = true)
        {
            var builder = CoreHost.CreateBuilder(internalSlos ? null : SwitchOff);
            builder.Services.AddJuiceObservability(builder.Configuration);
            return builder;
        }

        /// <summary>The lines of a snapshot of the Modules tests, which is the base's.</summary>
        private static string[] Snapshot(string file, [System.Runtime.CompilerServices.CallerFilePath] string here = "")
            => File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "..", "Modules", file)).ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

        [Fact]
        public void Moved_key_claimed_once_second_refused()
        {
            var builder = Core(internalSlos: false);
            builder.AddObservabilityModule<ClaimA>();
            var second = Assert.Throws<ModuleCompositionException>(() => builder.AddObservabilityModule<ClaimB>());
            Assert.Contains("already declared", second.Message);
            Assert.Contains("claim-a", second.Message);
            // A refused module leaves nothing of its claim behind.
            Assert.DoesNotContain(builder.Services, d => d.IsKeyedService && Equals(d.ServiceKey, AlertSourceKeys.Key("claim-b", External.Template)));
            Assert.DoesNotContain(builder.Services, d => d.ServiceType == typeof(ModuleAlertSourceDeclaration) && ((ModuleAlertSourceDeclaration)d.ImplementationInstance!).Module == "claim-b");

            // While the core composes its own slos module, that one holds the claim.
            var on = Assert.Throws<ModuleCompositionException>(() => Core().AddObservabilityModule<ClaimA>());
            Assert.Contains("already declared by module 'slos'", on.Message);
        }

        [Fact]
        public void Unmoved_unprefixed_template_refused()
        {
            var e = Assert.Throws<ModuleCompositionException>(() => Core(internalSlos: false).AddObservabilityModule<UnmovedClaim>());
            Assert.Contains("'claim-c.<name>'", e.Message);
        }

        [Fact]
        public void Internal_switch_off_no_slo_routes_workers_manifest_or_claim()
        {
            var builder = Core(internalSlos: false);
            var services = builder.Services;
            using var app = builder.Build();
            app.MapJuiceObservability();

            // The base's routes and hosted services, less the SLO lines.
            Assert.Equal(Snapshot("core-routes.snapshot.txt").Where(l => !l.Contains("}/slos")), CoreHost.Routes(app).Where(r => !r.Contains(" /api/v1/modules |")));
            Assert.Equal(Snapshot("hosted-services.snapshot.txt").Where(l => !l.Contains(".Slos.")), CoreHost.HostedServices(services, app.Services));

            var registry = app.Services.GetRequiredService<ModuleRegistry>();
            Assert.False(registry.Has("slos"));
            Assert.DoesNotContain(registry.Entries, e => e.Manifest?.Routes.Any(r => r.Path.StartsWith("slos", StringComparison.Ordinal)) == true
                || e.Manifest?.Menu.Any(m => m.Key == "slos") == true);
            Assert.DoesNotContain("slos", registry.CoreSegments);
            using var scope = app.Services.CreateScope();
            Assert.Null(scope.ServiceProvider.GetKeyedService<Juice.Observability.Extensibility.IAlertSource>(AlertSourceKeys.Key("slos", External.Template)));
            Assert.DoesNotContain(app.Services.GetServices<ModuleAlertSourceDeclaration>(), d => d.Template == External.Template);

            // And with the switch on the base is as it was: the slos routes, the counter and the claim.
            var on = Core();
            using var core = on.Build();
            core.MapJuiceObservability();
            Assert.Contains(CoreHost.Routes(core), r => r.Contains("}/slos |"));
            Assert.Contains("slos", core.Services.GetRequiredService<ModuleRegistry>().CoreSegments);
        }

        [Fact]
        public void Switch_off_external_slos_name_allowed_switch_on_refused()
        {
            var off = Core(internalSlos: false);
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

            // Switched on, the core's own module has the name, the routes and the worker.
            var e = Assert.Throws<ModuleCompositionException>(() => Core().AddObservabilityModule<ExternalSlos>());
            Assert.Contains("slos", e.Message);

            // Only that name is freed: the other reserved names stay the core's.
            Assert.Contains("reserved", Assert.Throws<ModuleCompositionException>(() => Core(internalSlos: false).AddObservabilityModule<ReservedAgents>()).Message);
            Assert.Contains("reserved", Assert.Throws<ModuleCompositionException>(() => Core(internalSlos: false).AddObservabilityModule<ReservedPlatform>()).Message);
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
            foreach (var name in new[] { "other", "rules", "slos", "discovery", "nobody" })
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
            await using var off = await ModuleTestHost.StartAsync(settings: SwitchOff);
            await off.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
            Assert.Null(await UnclaimedAsync(off));

            // With the core's own slos module there is nothing to probe: none, with no database access.
            await using var on = await ModuleTestHost.StartAsync();
            await on.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
            Assert.Empty((await UnclaimedAsync(on))!);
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
