using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Observability.Data;

namespace Juice.Observability.Notifications.Incidents
{
    /// <summary>
    /// <c>Incidents:Notifications</c> (hardening H1, W-30): the incident notice worker. On by default; off, the worker marks events noticed and sends nothing.
    /// </summary>
    public sealed class IncidentNoticeOptions
    {
        public const string Section = "Incidents:Notifications";

        public bool Enabled { get; set; } = true;

        /// <summary>How often the worker looks for events with no notice (1 s to 1 h).</summary>
        public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>An event older than this when the worker reaches it is given up, not sent (1 minute to 30 days).</summary>
        public TimeSpan MaxAge { get; set; } = TimeSpan.FromHours(24);

        /// <summary>Events claimed in one transaction (1 to 1000).</summary>
        public int Batch { get; set; } = 100;

        /// <summary>The refusals of the options, naming the key; empty when they are valid.</summary>
        public IEnumerable<string> Problems()
        {
            if (PollInterval < TimeSpan.FromSeconds(1) || PollInterval > TimeSpan.FromHours(1))
                yield return $"{Section}:{nameof(PollInterval)} must be between 00:00:01 and 01:00:00.";
            if (MaxAge < TimeSpan.FromMinutes(1) || MaxAge > TimeSpan.FromDays(30))
                yield return $"{Section}:{nameof(MaxAge)} must be between 00:01:00 and 30.00:00:00.";
            if (Batch is < 1 or > 1000)
                yield return $"{Section}:{nameof(Batch)} must be between 1 and 1000.";
        }
    }

    /// <summary>What an incident's event says to the people, decided from the incident's own record (pure, so every path is unit-tested).</summary>
    public static class IncidentNotices
    {
        /// <summary>The event types that can have a notice (the ones <c>ix_incident_events_unnoticed</c> holds).</summary>
        public static readonly string[] NoticeableEvents = [IncidentEventTypes.Created, IncidentEventTypes.State, IncidentEventTypes.Assigned];

        /// <summary>
        /// The notice type for an event: <c>created</c> and a reopening (from Resolved) are <c>opened</c>; moving to Resolved is <c>resolved</c>; assigning to
        /// someone is <c>assigned</c> (unassigning is not). Any other event has none.
        /// </summary>
        public static string? TypeFor(string eventType, IncidentState? from, IncidentState? to, string? assigneeSubject) => eventType switch
        {
            IncidentEventTypes.Created => IncidentTypes.Opened,
            IncidentEventTypes.State when to == IncidentState.Resolved => IncidentTypes.Resolved,
            IncidentEventTypes.State when from == IncidentState.Resolved => IncidentTypes.Opened,
            IncidentEventTypes.Assigned when assigneeSubject is { Length: > 0 } => IncidentTypes.Assigned,
            _ => null,
        };

        public static string? TypeFor(IncidentEvent e) => TypeFor(e.Type, e.FromState, e.ToState, e.AssigneeSubject);

        /// <summary>
        /// Whether the incident has moved on since the event, so its notice would tell something that is no longer so: a created incident that is resolved
        /// now (its resolve has its own notice), a reopening or resolving that the state no longer matches, an assignment that isn't the assignee now.
        /// </summary>
        public static bool IsStale(IncidentEvent e, Incident incident) => e.Type switch
        {
            IncidentEventTypes.Created => incident.State == IncidentState.Resolved,
            IncidentEventTypes.State => e.ToState is { } to && incident.State != to,
            IncidentEventTypes.Assigned => !string.Equals(incident.AssigneeSubject, e.AssigneeSubject, StringComparison.Ordinal),
            _ => false,
        };

        /// <summary>The pipeline's idempotency key: a retry (or a replica that sends it again) is the same notice.</summary>
        public static string Key(Guid eventId) => $"incident-event:{eventId:N}";

        /// <summary>The correlation: the incident's notices group together.</summary>
        public static string Correlation(Guid incidentId) => $"incident:{incidentId:D}";

        /// <summary>
        /// The notice's data. It holds the incident's title, severity and state, the assignee's name, the actor and a link, and never a note's text or an
        /// assignee's subject. <paramref name="assignee"/> is the name at the event (an assignment) or now.
        /// </summary>
        public static JsonElement Payload(string type, string tenant, Incident incident, IncidentEvent e, string? assignee, string? link)
        {
            var links = new JsonObject();
            if (link is not null) links["incident"] = link;
            var json = new JsonObject
            {
                ["type"] = type,
                ["occurredAt"] = e.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["tenant"] = tenant,
                ["incident"] = new JsonObject
                {
                    ["id"] = incident.Id.ToString(),
                    ["title"] = incident.Title,
                    ["severity"] = incident.Severity.ToString().ToLowerInvariant(),
                    ["state"] = incident.State.ToString(),
                    ["assignee"] = assignee,
                },
                ["actor"] = e.Actor,
                ["links"] = links,
            };
            return JsonSerializer.SerializeToElement(json);
        }
    }
}
