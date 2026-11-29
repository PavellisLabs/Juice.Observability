namespace Juice.Observability.Data
{
    /// <summary>
    /// The core's rule templates whose alerts a module raises now that the feature has moved out of the core (core 2.0 M4, W-28). A moved key keeps
    /// its name, so rules and alerts made before the move still name it. Exactly one module may claim one with <c>AddAlertSource</c>, and a second
    /// claim is refused at composition (a guard against mistakes, not a security boundary: W-15). The core never evaluates one.
    /// </summary>
    public static class CoreMovedTemplates
    {
        public const string SloBurn = "SloBurn";

        public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal) { SloBurn };
    }

    /// <summary>
    /// The keys of the three burn-rate rules the <c>SloBurn</c> template's module raises. The core keeps the keys: they are reserved (the rules file and
    /// the API refuse them), and the core's managed-rules seam restores the rollback shape of rules written under them.
    /// </summary>
    public static class SloBurnRules
    {
        public const string FastBurn = "slo-fast-burn";
        public const string SlowBurn = "slo-slow-burn";
        public const string SlowBurn3d = "slo-slow-burn-3d";
        public static readonly IReadOnlyList<string> Keys = [FastBurn, SlowBurn, SlowBurn3d];
    }
}
