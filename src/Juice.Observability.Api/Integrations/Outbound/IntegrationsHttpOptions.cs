namespace Juice.Observability.Api.Integrations.Outbound
{
    /// <summary>Configuration <c>Modules:integrations:Http:*</c>: the bounds of a plugin's outbound calls (W-27).</summary>
    internal sealed class IntegrationsHttpOptions
    {
        public const string Section = IntegrationsOptions.Section + ":Http";

        /// <summary>The time a call gets when the plugin names none.</summary>
        public TimeSpan DefaultTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>The longest a call may take, whatever the plugin asks (and never beyond the run).</summary>
        public TimeSpan MaxTimeout { get; set; } = TimeSpan.FromSeconds(120);

        /// <summary>A response body past this is refused (it is buffered).</summary>
        public int MaxResponseBytes { get; set; } = 10 * 1024 * 1024;

        public int MaxRequestBytes { get; set; } = 1024 * 1024;

        /// <summary>Redirect hops followed, each checked against the list again.</summary>
        public int MaxRedirects { get; set; } = 3;
    }
}
