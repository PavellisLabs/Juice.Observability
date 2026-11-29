using Juice.Observability.Extensibility;
using Juice.Observability.Tests.ModuleData;
using Juice.Observability.Tests.Workers;
using Microsoft.AspNetCore.Builder;

namespace Juice.Observability.Tests.CoreServices
{
    // The modules of the core-seam tests (core 2.0 M4): each claims, or tries to claim, what a module that took a feature over would.

    /// <summary>The Console package an external module named <c>slos</c> has: built from parts, so no file of this repository carries the private package's name.</summary>
    internal static class External
    {
        public const string Name = "slos";
        public const string Package = "@juice-js/observability-" + Name;
        public const string Template = "SloBurn";

        public static ConsoleManifest Manifest { get; } = new(Package, [new("slos", null), new("slos/:key", null)],
            [new ConsoleMenuEntry("slos", "SLOs", "slos", "track_changes", null, 120) { Group = ConsoleMenuGroups.Explore }]);
    }

    public sealed class ClaimA : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("claim-a", "Claim A", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAlertSource(External.Template);
    }

    public sealed class ClaimB : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("claim-b", "Claim B", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAlertSource(External.Template);
    }

    /// <summary>A template with no module prefix that is not a moved key of the core.</summary>
    public sealed class UnmovedClaim : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("claim-c", "Claim C", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAlertSource("Burn");
    }

    /// <summary>What <c>Modules:slos:Internal=false</c> makes room for: a module named <c>slos</c> with the counter's worker, the Console routes and the burn claim.</summary>
    public sealed class ExternalSlos : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new(External.Name, "Service level objectives", "2.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module)
        {
            module.SetConsoleManifest(External.Manifest);
            module.AddLeasedWorker<ProbeWorker>(External.Name);
            module.AddAlertSource(External.Template);
        }
    }

    /// <summary>A reserved name that the switch doesn't free (the core's own agents module).</summary>
    public sealed class ReservedAgents : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("agents", "Agents", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module)
        {
        }
    }

    public sealed class ReservedPlatform : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("platform", "Platform", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module)
        {
        }
    }

    /// <summary>The burn claim of <see cref="ExternalSlos"/> on a module with module data, to write the module's rows and the core's managed rules together.</summary>
    public sealed class DataSampleClaim : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("data-sample", "Data sample", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module)
        {
            module.AddModuleData<DataSampleContext>();
            module.AddAlertSource(External.Template);
        }
    }
}
