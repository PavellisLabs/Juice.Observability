using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>The kinds of core entity a mapping can point at; stored as the name (20 characters).</summary>
    internal enum MappingSubject { Service, ServiceInstance, Resource, Environment, Application }

    /// <summary>
    /// A thing in the target system that a plugin reported (a job, a pipeline, a queue), by the plugin's own id. Unique per instance and kind. Plugin text: bounded
    /// and free of control characters before it is stored, and shown as text only.
    /// </summary>
    internal sealed class ExternalRef
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();
        public Guid TenantId { get; set; }
        public Guid InstanceId { get; set; }
        public string Kind { get; set; } = "";
        public string ExternalId { get; set; } = "";
        public string DisplayName { get; set; } = "";

        /// <summary>JSON object (jsonb) of at most 32 text values.</summary>
        public string Attributes { get; set; } = "{}";
        public DateTimeOffset FirstSeen { get; set; }
        public DateTimeOffset LastSeen { get; set; }

        /// <summary>When the reference counts as stale: its last sighting plus <c>RefStaleAfter</c> (never under three intervals of the instance).</summary>
        public DateTimeOffset StaleAt { get; set; }

        /// <summary>The concurrency token and the ETag: moved when the reference's text or its set of mappings changes (not by a sighting alone).</summary>
        public int RowVersion { get; set; } = 1;

        public List<EntityMapping> Mappings { get; set; } = [];
    }

    /// <summary>How a mapping was made; stored as the name. Declared is the admin's, the rest a plugin's.</summary>
    internal enum StoredBasis { Identifier, Declared, Rule, Inferred }

    /// <summary>
    /// A reference tied to a core entity (the subject has no foreign key: it is a core table; the sweep removes a mapping whose subject is gone). Superseded rows
    /// are kept as history.
    /// </summary>
    internal sealed class EntityMapping
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();
        public Guid TenantId { get; set; }
        public Guid ExternalRefId { get; set; }
        public MappingSubject SubjectType { get; set; }
        public Guid SubjectId { get; set; }
        public StoredBasis Basis { get; set; }

        /// <summary>1 for every basis but Inferred (above 0, below 1).</summary>
        public float Confidence { get; set; } = 1f;
        public string Evidence { get; set; } = "";

        /// <summary>The plugin's key, or the admin who declared it.</summary>
        public string CreatedBy { get; set; } = "";
        public DateTimeOffset FirstSeen { get; set; }
        public DateTimeOffset LastSeen { get; set; }

        /// <summary>Set when a Declared mapping replaced it (or, for a Declared one, was changed or removed). A superseded plugin mapping comes back when the Declared one goes.</summary>
        public DateTimeOffset? SupersededAt { get; set; }
    }

    /// <summary>
    /// A relationship between two core entities that a plugin reported. It lives here only: it is never a <c>dependencies</c> row, never Observed, and in I2 feeds
    /// neither correlation nor blast radius. Exactly one of the two target ids is set; the ids have no foreign key (core tables).
    /// </summary>
    internal sealed class RelationshipEvidence
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();
        public Guid TenantId { get; set; }
        public Guid InstanceId { get; set; }
        public Guid SourceServiceId { get; set; }
        public IntegrationRelation Relation { get; set; }
        public Guid? TargetServiceId { get; set; }
        public Guid? TargetResourceId { get; set; }
        public Guid? EnvironmentId { get; set; }
        public string Evidence { get; set; } = "";
        public DateTimeOffset FirstSeen { get; set; }
        public DateTimeOffset LastSeen { get; set; }
        public DateTimeOffset StaleAt { get; set; }
    }
}
