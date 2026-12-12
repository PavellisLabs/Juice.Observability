using System.Text.Json;
using Juice.Notifications;
using Juice.Notifications.Types;
using Juice.Observability.Data;

namespace Juice.Observability.Notifications
{
    /// <summary>
    /// The platform's notification types (phase-5-plan I63), declared at start under the application <c>observability</c>. Their data is today's
    /// webhook payload less its id; the alert types' templates are the platform's own, ported (<see cref="DefaultTemplates"/>, M46c). Each takes email recipients
    /// (<c>externalRecipients</c>). The action request types are the agents module's (core 2.0 M5, W-29): the core keeps only their key constants
    /// (<see cref="ActionApproval"/>, <see cref="ApproveAction"/>, <see cref="RejectAction"/>, <see cref="ForPlatformEvent"/>) and the set of moved keys
    /// (<see cref="CoreMovedNotificationTypes"/>), as public contract.
    /// </summary>
    public static class ObservabilityTypes
    {
        public const string AlertFiring = "observability.alert.firing";
        public const string AlertResolved = "observability.alert.resolved";

        /// <summary>
        /// A request waiting for an admin's decision, as an inbox item (M56): sent only to the people who may decide it, never to a route, and
        /// decided from the item with its two actions.
        /// </summary>
        public const string ActionApproval = "observability.action.approval";

        /// <summary>The approval's inbox actions: the ids the inbox handler dispatches on.</summary>
        public const string ApproveAction = "approve";
        public const string RejectAction = "reject";

        /// <summary>The label naming the escalation policy of a firing (<c>escalationPolicy</c>), which its workflow escalates by.</summary>
        public const string EscalationPolicyLabel = "escalationPolicy";

        /// <summary><c>observability.action.request.created</c> for the platform's <c>action.request.created</c>.</summary>
        public static string ForPlatformEvent(string type) => $"{NotificationsRegistration.ApplicationKey}.{type}";

        /// <summary>The core's own types: the alerts'. Declared by <c>AddPlatformNotifications</c>. They hold no Slack or Teams template: the module that took chat over adds them.</summary>
        public static IEnumerable<TypeDeclaration> Core()
        {
            yield return new TypeDeclaration(AlertFiring, "Alert firing", "alerts", null, null, null, ExternalRecipients: true,
                Json(AlertSchema), CorrelationRules.Required, null,
                Json($$"""[{"step":"send"},{"step":"escalate","policyFrom":"labels.{{EscalationPolicyLabel}}"}]"""), DefaultTemplates.Declaration());
            // Not in the inbox (#439): the firing's item already shows the recovery ("Recovered", its correlation resolved); email, chat and
            // webhooks still get it.
            yield return new TypeDeclaration(AlertResolved, "Alert resolved", "alerts", null, null, null, ExternalRecipients: true,
                Json(AlertSchema), CorrelationRules.Optional, null, Json(TypeRules.SendOnlyWorkflow), DefaultTemplates.Declaration()) { Inbox = false };
        }

        private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

        /// <summary>The webhook payload's shape (<c>NotificationPlan.Payload</c>), less its id: what a template reads is required, the rest is open.</summary>
        private const string AlertSchema = """
            {
              "type": "object",
              "required": ["type", "occurredAt", "tenant", "alert", "links"],
              "properties": {
                "type": { "type": "string" },
                "occurredAt": { "type": "string" },
                "tenant": { "type": "string" },
                "alert": {
                  "type": "object",
                  "required": ["id", "rule", "severity", "state", "subject"],
                  "properties": {
                    "id": { "type": "string" }, "rule": { "type": "string" }, "ruleName": { "type": "string" }, "severity": { "type": "string" },
                    "state": { "type": "string" }, "subject": { "type": "string" }
                  }
                },
                "links": { "type": "object" }
              }
            }
            """;
    }
}
