using System.Text.Json;
using Juice.Notifications;
using Juice.Notifications.Types;

namespace Juice.Observability.Notifications.Incidents
{
    /// <summary>
    /// The core's incident notice types (hardening H1, W-30): <c>observability.incident.opened|assigned|resolved</c>. Send-only (no <c>escalate</c> step: incident
    /// escalation is not a core feature), no actions (W-21: the bell can't change an incident), email-capable (<c>externalRecipients</c>), and the pipeline's
    /// default templates. Correlated <c>incident:{id:D}</c> when sent, which is optional for the type.
    /// </summary>
    public static class IncidentTypes
    {
        public const string Opened = "observability.incident.opened";
        public const string Assigned = "observability.incident.assigned";
        public const string Resolved = "observability.incident.resolved";

        /// <summary>The category the types are listed under in the pipeline's setup.</summary>
        public const string Category = "incidents";

        /// <summary>The short name of a type, as the metric's <c>type</c> tag has it: <c>opened</c>, <c>assigned</c>, <c>resolved</c>.</summary>
        public static string Short(string type) => type[(type.LastIndexOf('.') + 1)..];

        /// <summary>The types declared with the platform's.</summary>
        public static IEnumerable<TypeDeclaration> All()
        {
            yield return Declare(Opened, "Incident opened");
            yield return Declare(Assigned, "Incident assigned");
            yield return Declare(Resolved, "Incident resolved");
        }

        private static TypeDeclaration Declare(string key, string name)
            => new(key, name, Category, null, null, null, ExternalRecipients: true, Json(Schema), CorrelationRules.Optional, null, Json(TypeRules.SendOnlyWorkflow), null);

        private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

        /// <summary>The notice's data (<see cref="IncidentNotices.Payload"/>): what a template reads is required, the rest is open. No note text, no subject.</summary>
        private const string Schema = """
            {
              "type": "object",
              "required": ["type", "occurredAt", "tenant", "incident", "links"],
              "properties": {
                "type": { "type": "string" },
                "occurredAt": { "type": "string" },
                "tenant": { "type": "string" },
                "incident": {
                  "type": "object",
                  "required": ["id", "title", "severity", "state"],
                  "properties": {
                    "id": { "type": "string" }, "title": { "type": "string" }, "severity": { "type": "string" }, "state": { "type": "string" },
                    "assignee": { "type": ["string", "null"] }
                  }
                },
                "actor": { "type": "string" },
                "links": { "type": "object" }
              }
            }
            """;
    }
}
