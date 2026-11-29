namespace Juice.Observability.Api.Integrations
{
    /// <summary>Configuration <c>Modules:integrations:*</c> (the <c>Integrations:Grafana</c> section is unrelated).</summary>
    internal sealed class IntegrationsOptions
    {
        public const string Section = "Modules:integrations";

        /// <summary><c>env:</c> secret references must start with this.</summary>
        public string SecretEnvPrefix { get; set; } = "JUICE_INTEGRATION_";

        /// <summary><c>file:</c> secret references must be inside this folder; unset means file references are refused.</summary>
        public string? SecretDirectory { get; set; }

        public TimeSpan ValidateTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>Failed collections in a row before an instance is Failed (it is Degraded before).</summary>
        public int FailedAfter { get; set; } = 3;

        public TimeSpan RunTimeout { get; set; } = TimeSpan.FromMinutes(5);

        public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

        public int MaxConcurrentRuns { get; set; } = 4;

        public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromHours(1);

        /// <summary>Instances per tenant.</summary>
        public int MaxInstances { get; set; } = 100;

        /// <summary>External references, mappings and relationship evidence a run can write (writes past it are <c>OverLimit</c>).</summary>
        public int MaxRefsPerRun { get; set; } = 5000;

        public int MaxMappingsPerRun { get; set; } = 5000;

        public int MaxRelationshipsPerRun { get; set; } = 2000;

        /// <summary>Changes a run can report (I3); more are <c>OverLimit</c>.</summary>
        public int MaxChangesPerRun { get; set; } = 500;

        /// <summary>References of one instance. A new one past it is dropped (counted <c>over_limit</c>); the ones it has still update.</summary>
        public int MaxRefsPerInstance { get; set; } = 50000;

        /// <summary>A reference or relationship not seen for this long is stale (never under three intervals of its instance).</summary>
        public TimeSpan RefStaleAfter { get; set; } = TimeSpan.FromDays(7);

        /// <summary>A stale reference or relationship, and a superseded mapping, is purged after this.</summary>
        public TimeSpan RefRetention { get; set; } = TimeSpan.FromDays(30);

        /// <summary>The purge runs at most this often.</summary>
        public TimeSpan RefSweepInterval { get; set; } = TimeSpan.FromHours(1);

        /// <summary>Integration edges the topology returns (the response says when it cut them).</summary>
        public int MaxIntegrationEdges { get; set; } = 2000;
    }
}
