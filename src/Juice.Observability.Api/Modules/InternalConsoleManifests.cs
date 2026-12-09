using Juice.Observability.Data;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Modules
{
    /// <summary>
    /// The Console manifests of the platform's own modules (core 2.0 M3, E7): the menu and the routes of the pages the <c>@juice-js/observability</c>
    /// library holds. They go through the same validator as an external module's, with the internal-only exemptions (the library's own package and the
    /// empty route of the Overview). The menu is what the Console showed before manifests existed, entry for entry: keys are the old menu ids, and
    /// <see cref="ConsoleMenuEntry.Order"/> follows the old sequence (top level first, then Explore, Automation, Configure and Admin).
    /// <c>builtin-manifests.json</c> in the Console library is these manifests as JSON, pinned to the served answer by a test.
    /// </summary>
    internal static class InternalConsoleManifests
    {
        public const string Package = ModuleValidation.CorePackage;

        private static ConsoleMenuEntry Entry(string key, string label, string route, string icon, int order, string? group = null, string? policy = null)
            => new(key, label, route, icon, policy, order) { Group = group };

        private static ConsoleRoute Route(string path) => new(path, null);

        /// <summary>Overview, the investigation pages, alerts and rules: the pages that need no other module.</summary>
        /// <remarks>
        /// The moved features' pages (correlation, capacity, escalation, agents; core 2.0 M5) are not here: the module that took a feature over declares them.
        /// </remarks>
        public static ConsoleManifest Core { get; } = BuildCore();

        private static ConsoleManifest BuildCore()
        {
            IEnumerable<ConsoleRoute> routes =
            [
                Route(""), Route("services"), Route("services/:id"), Route("traces"), Route("traces/:id"), Route("topology"), Route("logs"), Route("metrics"),
                Route("resources"), Route("resources/:id"), Route("alerts"), Route("alerts/:id"), Route("rules"),
                Route("silences"), Route("incidents"), Route("incidents/:id"), Route("timeline"), Route("platform"),
            ];
            IEnumerable<ConsoleMenuEntry> menu =
            [
                Entry("overview", "Overview", "", "dashboard", 10),
                Entry("services", "Services", "services", "hub", 20),
                Entry("traces", "Traces", "traces", "timeline", 30),
                Entry("logs", "Logs", "logs", "notes", 40),
                Entry("metrics", "Metrics", "metrics", "show_chart", 50),
                Entry("alerts", "Alerts", "alerts", "notifications", 60),
                Entry("incidents", "Incidents", "incidents", "emergency", 70),
                Entry("topology", "Dependencies", "topology", "account_tree", 100, ConsoleMenuGroups.Explore),
                Entry("resources", "Resources", "resources", "dns", 110, ConsoleMenuGroups.Explore),
                Entry("timeline", "Timeline", "timeline", "history", 130, ConsoleMenuGroups.Explore),
                Entry("rules", "Rules", "rules", "rule", 300, ConsoleMenuGroups.Configure),
                Entry("silences", "Silences", "silences", "notifications_paused", 310, ConsoleMenuGroups.Configure),
                // Hidden from viewers in the menu only: /platform/overview enforces platform.operate itself.
                Entry("platform", "Platform", "platform", "monitor_heart", 400, ConsoleMenuGroups.Admin, CorePolicies.Operate),
            ];
            return new ConsoleManifest(Package, [.. routes], [.. menu]);
        }

        /// <summary>Integration instances (integration core I1): the list and an instance's page, under Configure.</summary>
        public static ConsoleManifest Integrations { get; } = new(Package,
            [Route("integrations"), Route("integrations/:id"), Route("integrations/:id/refs/:ref")],
            [Entry("integrations", "Integrations", "integrations", "extension", 330, ConsoleMenuGroups.Configure)]);

        /// <summary>Browser RUM (composed only with <c>Rum:Enabled</c>): one area, at the top level after Incidents.</summary>
        public static ConsoleManifest Rum { get; } = new(Package,
            [Route("browser"), Route("browser/:view"), Route("browser/:view/:id")],
            [Entry("browser", "Browser", "browser", "web", 80)]);

        /// <summary>
        /// First segments of Console routes that belong to the platform: every segment the two manifests use, the sign-in callback (<c>auth</c>) and the
        /// old notification pages' redirect (<c>notifications</c>). An external module's route can't start with one: the Console would otherwise hand the
        /// page to the module.
        /// </summary>
        public static IReadOnlySet<string> ReservedFirstSegments { get; } = new HashSet<string>(
            new[] { Core, Integrations, Rum }.SelectMany(m => m.Routes).Select(r => FirstSegment(r.Path)).Where(s => s.Length > 0).Concat(["auth", "notifications"]),
            StringComparer.Ordinal);

        /// <summary>
        /// Menu keys an external module can't use: the platform's own menu ids (the keys of the two manifests) and, by prefix, the Console's group ids
        /// (<c>observability-explore</c>, ...) and the notification pages' entries (<c>notifications-admin-*</c>), which the Console builds outside the manifests.
        /// </summary>
        public static bool IsReservedMenuKey(string key)
            => ReservedMenuKeys.Contains(key) || key.StartsWith("observability-", StringComparison.Ordinal) || key.StartsWith("notifications-admin-", StringComparison.Ordinal);

        private static readonly IReadOnlySet<string> ReservedMenuKeys = new HashSet<string>(
            new[] { Core, Integrations, Rum }.SelectMany(m => m.Menu).Select(e => e.Key), StringComparer.Ordinal);

        /// <summary>The text before the first <c>/</c>: <c>alerts</c> for <c>alerts/:id</c>, empty for the Overview.</summary>
        public static string FirstSegment(string path)
        {
            var slash = path.IndexOf('/', StringComparison.Ordinal);
            return slash < 0 ? path : path[..slash];
        }
    }
}
