using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Modules
{
    /// <summary>One composed module: what it declared, in the order it was composed.</summary>
    internal sealed class ModuleEntry(IObservabilityModule module, bool isInternal, ConsoleManifest? manifest, IReadOnlySet<string> policies, IReadOnlyList<Type> migrations)
    {
        public IObservabilityModule Module { get; } = module;

        public ModuleInfo Info => Module.Info;

        /// <summary>Compiled into the platform (core, integrations): may map at the tenant root.</summary>
        public bool IsInternal { get; } = isInternal;

        public ConsoleManifest? Manifest { get; } = manifest;

        public IReadOnlySet<string> Policies { get; } = policies;

        /// <summary>The DbContext types to migrate, in declaration order.</summary>
        public IReadOnlyList<Type> Migrations { get; } = migrations;
    }

    /// <summary>
    /// The modules a host runs, in composition order (core, integrations, then external). Created by <c>AddJuiceObservability</c>, so its absence
    /// means a module was added too early. Read after the host is built; never changed once it runs.
    /// </summary>
    internal sealed class ModuleRegistry
    {
        private readonly List<ModuleEntry> _entries = [];

        public IReadOnlyList<ModuleEntry> Entries => _entries;

        /// <summary>Set once the migration runner is registered (with the first external module).</summary>
        public bool RunnerRegistered { get; set; }

        /// <summary>
        /// The moved features (<c>CoreMovedFeatures</c>) that have rows and no module, as the start-time probe found them; null until it has answered, and when it
        /// couldn't read the database. Read by <c>/api/v1/modules</c>, which makes no database access of its own.
        /// </summary>
        public volatile IReadOnlyList<string>? Unclaimed;

        /// <summary>The probe in progress or done, for tests; null before the host has started.</summary>
        public Task? Probed { get; set; }

        /// <summary>The feature has a module: the core carries none of the moved features since core 2.0 M5, so only a module reads their rows.</summary>
        public bool Claims(string feature) => Has(feature);

        public bool Has(string name) => _entries.Any(e => e.Info.Name == name);

        /// <summary>The tenant-root segments of the core's own routes.</summary>
        public IReadOnlySet<string> CoreSegments => CoreRouteSegments.All;

        /// <summary>First segments of Console routes the core's composed internal manifests use, the sign-in callback and the old notification pages' redirect.</summary>
        public bool IsReservedSegment(string segment)
            => segment is "auth" or "notifications"
               || _entries.Where(e => e.IsInternal).Any(e => e.Manifest?.Routes.Any(r => InternalConsoleManifests.FirstSegment(r.Path) is { Length: > 0 } s && s == segment) == true);

        /// <summary>Menu keys of the composed internal manifests, the Console's group ids and the notification pages' entries.</summary>
        public bool IsReservedMenuKey(string key)
            => key.StartsWith("observability-", StringComparison.Ordinal) || key.StartsWith("notifications-admin-", StringComparison.Ordinal)
               || _entries.Where(e => e.IsInternal).Any(e => e.Manifest?.Menu.Any(m => m.Key == key) == true);

        public IEnumerable<string> PolicyNames => _entries.SelectMany(e => e.Policies);

        public void Add(ModuleEntry entry) => _entries.Add(entry);
    }

    /// <summary>The tenant-root segments of the core's own routes under <c>/api/v1/tenants/{tenantId}</c>: an external module can't take one.</summary>
    internal static class CoreRouteSegments
    {
        // Pinned to the real routes by CoreRouteSegments_matches_real_tenant_root_segments.
        public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
        {
            "alerts", "applications", "assessments", "baselines", "changes", "environments", "evidence", "health", "incidents", "integrations",
            "overview", "releases", "resources", "rules", "search", "silences", "telemetry", "timeline", "topology",
        };
    }
}
