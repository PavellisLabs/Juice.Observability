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
}
