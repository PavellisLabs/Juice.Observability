namespace Juice.Observability.Data
{
    /// <summary>A feature that moved out of the core into a module: the module that owns it now, its tables (all in <see cref="CoreMovedTables.Schema"/>) and its templates.</summary>
    public sealed record MovedFeature(string Name, IReadOnlyList<string> Tables, IReadOnlyList<string> Templates);

    /// <summary>
    /// The features that moved out of the core (core 2.0 M4 and M5, W-28, W-29): <c>slos</c>, <c>correlation</c>, <c>capacity</c>, <c>escalation</c> and
    /// <c>agents</c>. A feature is named for the module that owns it. Their tables stay in the core's migrations, so a migrated database always has them; with no
    /// module for a feature the core leaves them as they are and only says so (<c>/api/v1/modules</c> <c>unclaimed</c>). While the core still carries a
    /// feature itself (<c>Modules:&lt;feature&gt;:Internal</c>, default true; temporary until the core removes it) it counts as claimed.
    /// </summary>
    public static class CoreMovedFeatures
    {
        public const string Correlation = "correlation", Capacity = "capacity", Escalation = "escalation", Agents = "agents";

        /// <summary>
        /// The features whose code is still in the core behind a switch (M5). Each is a module name, reserved for the core while its switch is on. Correlation and
        /// capacity left it in D1, agents in D2 (no code, no switch, no reserved name): their rows are kept and reported as unclaimed until a module adopts them.
        /// </summary>
        public static IReadOnlyList<string> Switched { get; } = [Escalation];

        /// <summary>The configuration key of a feature's switch: <c>Modules:&lt;feature&gt;:Internal</c>, true by default. Off, the core composes none of the feature.</summary>
        public static string SwitchKey(string feature) => $"Modules:{feature}:Internal";

        public static IReadOnlyList<MovedFeature> All { get; } =
        [
            new("slos", ["slos", "slo_versions", "slo_buckets", "slo_days", "slo_hours"], [CoreMovedTemplates.SloBurn]),
            new(Correlation, ["correlation_decisions"], []),
            new(Capacity, ["load_runs"], []),
            new(Escalation, ["escalation_policies"], []),
            new(Agents, ["agents", "agent_enrollment_tokens", "agent_enrollment_failures", "agent_commands", "agent_bundles", "action_requests"], []),
        ];
    }
}
