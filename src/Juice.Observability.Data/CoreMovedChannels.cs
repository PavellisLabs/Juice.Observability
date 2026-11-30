namespace Juice.Observability.Data
{
    /// <summary>
    /// The notification channels that moved out of the core (core 2.0 M5, W-29): <c>slack</c> and <c>teams</c>, the chat providers. Exactly one module may
    /// claim them, both or one, with <c>AddMovedChannels</c>. The core has no chat provider since D3. Their integrations stay in the pipeline's schema, listed as
    /// optional channels (<c>Provisioning:OptionalChannels</c>): with no provider they read unavailable ("provider not installed") and the pipeline still starts.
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
