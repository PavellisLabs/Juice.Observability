using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Modules
{
    /// <summary>One composed module: what it declared, in the order it was composed.</summary>
    internal sealed class ModuleEntry(IObservabilityModule module, bool isInternal, ConsoleManifest? manifest, IReadOnlySet<string> policies, IReadOnlyList<Type> migrations)
    {
        public IObservabilityModule Module { get; } = module;

        public ModuleInfo Info => Module.Info;

        /// <summary>Compiled into the platform (core, agents): may map at the tenant root.</summary>
        public bool IsInternal { get; } = isInternal;

        public ConsoleManifest? Manifest { get; } = manifest;

        public IReadOnlySet<string> Policies { get; } = policies;

        /// <summary>The DbContext types to migrate, in declaration order.</summary>
        public IReadOnlyList<Type> Migrations { get; } = migrations;
    }

    /// <summary>
    /// The modules a host runs, in composition order (core, agents, then external). Created by <c>AddJuiceObservability</c>, so its absence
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

        /// <summary>
        /// The moved features the core still carries itself (<c>Modules:&lt;feature&gt;:Internal</c>, default true; temporary, core 2.0 M5): <c>correlation</c>,
        /// <c>capacity</c>, <c>escalation</c>, <c>agents</c>. Off, the core composes none of that feature's routes, workers, manifest entries, types, templates,
        /// listener or reserved names, and the name is free for the module that takes it over.
        /// </summary>
        public IReadOnlySet<string> InternalFeatures { get; init; } = new HashSet<string>(Juice.Observability.Data.CoreMovedFeatures.Switched, StringComparer.Ordinal);

        /// <summary>Whether the core carries the feature itself.</summary>
        public bool On(string feature) => InternalFeatures.Contains(feature);

        /// <summary>The feature has a module, or the core carries it: either way its rows are read by something.</summary>
        public bool Claims(string feature) => Has(feature) || InternalFeatures.Contains(feature);

        public bool Has(string name) => _entries.Any(e => e.Info.Name == name);

        /// <summary>The tenant-root segments of the core's own routes now: <see cref="CoreRouteSegments.All"/> without those of the features switched off.</summary>
        public IReadOnlySet<string> CoreSegments => CoreRouteSegments.For(InternalFeatures);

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
            "action-requests", "agents", "alerts", "applications", "changes", "environments", "escalation-policies", "health", "incidents", "integrations",
            "load-runs", "resources", "rules", "search", "silences", "telemetry", "timeline", "topology",
        };

        // The segments each moved feature owns while the core carries it (core 2.0 M5): with its switch off they are free.
        private static readonly IReadOnlyDictionary<string, string[]> OfFeature = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            [Juice.Observability.Data.CoreMovedFeatures.Capacity] = ["load-runs"],
            [Juice.Observability.Data.CoreMovedFeatures.Escalation] = ["escalation-policies"],
            [Juice.Observability.Data.CoreMovedFeatures.Agents] = ["agents", "action-requests"],
        };

        /// <summary>The core's segments with the features not in <paramref name="on"/> left out.</summary>
        public static IReadOnlySet<string> For(IReadOnlySet<string> on)
            => new HashSet<string>(All.Except(OfFeature.Where(f => !on.Contains(f.Key)).SelectMany(f => f.Value)), StringComparer.Ordinal);
    }
}
