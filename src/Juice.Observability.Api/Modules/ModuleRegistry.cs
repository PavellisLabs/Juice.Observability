using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Modules
{
    /// <summary>One composed module: what it declared, in the order it was composed.</summary>
    internal sealed class ModuleEntry(IObservabilityModule module, bool isInternal, ConsoleManifest? manifest, IReadOnlySet<string> policies, IReadOnlyList<Type> migrations)
    {
        public IObservabilityModule Module { get; } = module;

        public ModuleInfo Info => Module.Info;

        /// <summary>Compiled into the platform (core, slos, agents): may map at the tenant root.</summary>
        public bool IsInternal { get; } = isInternal;

        public ConsoleManifest? Manifest { get; } = manifest;

        public IReadOnlySet<string> Policies { get; } = policies;

        /// <summary>The DbContext types to migrate, in declaration order.</summary>
        public IReadOnlyList<Type> Migrations { get; } = migrations;
    }

    /// <summary>
    /// The modules a host runs, in composition order (core, slos, agents, then external). Created by <c>AddJuiceObservability</c>, so its absence
    /// means a module was added too early. Read after the host is built; never changed once it runs.
    /// </summary>
    internal sealed class ModuleRegistry
    {
        private readonly List<ModuleEntry> _entries = [];

        public IReadOnlyList<ModuleEntry> Entries => _entries;

        /// <summary>Set once the migration runner is registered (with the first external module).</summary>
        public bool RunnerRegistered { get; set; }

        /// <summary>
        /// <c>Modules:slos:Internal</c> (default true; temporary, core 2.0 M4): whether the core composes its own <c>slos</c> module. Off, the name, the routes
        /// and the menu key <c>slos</c> are free for the external module that takes the feature over.
        /// </summary>
        public bool InternalSlos { get; init; } = true;

        /// <summary>The tenant-root segments of the core's routes an external module can't take: <c>slos</c> only while the core composes it.</summary>
        public IReadOnlySet<string> CoreSegments => InternalSlos ? CoreRouteSegments.All : CoreRouteSegments.Without("slos");

        /// <summary>The first segment of a Console route the platform keeps (<see cref="InternalConsoleManifests.ReservedFirstSegments"/>), less <c>slos</c> when it isn't the core's.</summary>
        public bool IsReservedSegment(string segment)
            => InternalConsoleManifests.ReservedFirstSegments.Contains(segment) && (InternalSlos || segment != "slos");

        /// <summary>A menu key the platform keeps, less <c>slos</c> when it isn't the core's.</summary>
        public bool IsReservedMenuKey(string key)
            => InternalConsoleManifests.IsReservedMenuKey(key) && (InternalSlos || key != "slos");

        /// <summary>
        /// The moved features (<c>CoreMovedFeatures</c>) that have rows and no module, as the start-time probe found them; null until it has answered, and when it
        /// couldn't read the database. Read by <c>/api/v1/modules</c>, which makes no database access of its own.
        /// </summary>
        public volatile IReadOnlyList<string>? Unclaimed;

        /// <summary>The probe in progress or done, for tests; null before the host has started.</summary>
        public Task? Probed { get; set; }

        public bool Has(string name) => _entries.Any(e => e.Info.Name == name);

        public IEnumerable<string> PolicyNames => _entries.SelectMany(e => e.Policies);

        public void Add(ModuleEntry entry) => _entries.Add(entry);
    }

    /// <summary>The tenant-root segments of the core's own routes under <c>/api/v1/tenants/{tenantId}</c>: an external module can't take one.</summary>
    internal static class CoreRouteSegments
    {
        // Pinned to the real routes by CoreRouteSegments_matches_real_tenant_root_segments.
        public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
        {
            "action-requests", "agents", "alerts", "applications", "changes", "environments", "escalation-policies", "health", "incidents", "integrations",
            "load-runs", "resources", "rules", "search", "silences", "slos", "telemetry", "timeline", "topology",
        };

        /// <summary>The segments without <paramref name="segment"/>: what an external module can't take while the core's own module of that name is off.</summary>
        public static IReadOnlySet<string> Without(string segment) => new HashSet<string>(All.Where(s => s != segment), StringComparer.Ordinal);
    }
}
