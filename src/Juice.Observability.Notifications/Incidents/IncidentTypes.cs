using Juice.Notifications.Types;

namespace Juice.Observability.Notifications.Incidents
{
    /// <summary>
    /// The core's incident notice types (hardening H1, W-30): <c>observability.incident.opened|assigned|resolved</c>, send-only, no actions.
    /// Slice B declares them; until then none are declared.
    /// </summary>
    public static class IncidentTypes
    {
        public const string Opened = "observability.incident.opened";
        public const string Assigned = "observability.incident.assigned";
        public const string Resolved = "observability.incident.resolved";

        /// <summary>The types declared with the platform's. Empty until slice B.</summary>
        public static IEnumerable<TypeDeclaration> All() => [];
    }
}
