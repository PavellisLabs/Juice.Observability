namespace Juice.Observability.Data
{
    /// <summary>
    /// The notification channels that moved out of the core (core 2.0 M5, W-29): <c>slack</c> and <c>teams</c>, the chat providers. Exactly one module may
    /// claim them, both or one, with <c>AddMovedChannels</c>; a claim is refused while the core's own chat providers are on
    /// (<c>Modules:escalation:Internal</c>). Their integrations stay in the pipeline's schema: with no provider, their deliveries fail with a reason.
    /// </summary>
    public static class CoreMovedChannels
    {
        public const string Slack = "slack", Teams = "teams";

        public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal) { Slack, Teams };
    }

    /// <summary>
    /// The listener prefixes that moved out of the core (core 2.0 M5, W-29): <c>/agent/</c>, the agent wire protocol. A module may own a listener under
    /// <c>/&lt;module&gt;/</c> or, once, under a moved prefix. A prefix is claimed once and answered only on its module's own port.
    /// </summary>
    public static class CoreMovedListenerPrefixes
    {
        public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal) { "/agent/" };
    }
}
