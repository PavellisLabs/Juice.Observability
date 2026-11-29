namespace Juice.Observability.Data
{
    /// <summary>A feature that moved out of the core into a module: the module that owns it now, its tables (all in <see cref="CoreMovedTables.Schema"/>) and its templates.</summary>
    public sealed record MovedFeature(string Name, IReadOnlyList<string> Tables, IReadOnlyList<string> Templates);

    /// <summary>
    /// The features that moved out of the core (core 2.0 M4, W-28; only <c>slos</c> so far). A feature is named for the module that owns it. Their tables
    /// stay in the core's migrations, so a migrated database always has them; with no module for a feature the core leaves them as they are and only
    /// says so (<c>/api/v1/modules</c> <c>unclaimed</c>).
    /// </summary>
    public static class CoreMovedFeatures
    {
        public static IReadOnlyList<MovedFeature> All { get; } =
        [
            new("slos", ["slos", "slo_versions", "slo_buckets", "slo_days", "slo_hours"], [CoreMovedTemplates.SloBurn]),
        ];
    }
}
