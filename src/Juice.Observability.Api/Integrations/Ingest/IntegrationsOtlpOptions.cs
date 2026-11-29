namespace Juice.Observability.Api.Integrations.Ingest
{
    /// <summary>Configuration <c>Modules:integrations:Otlp:*</c>: where a plugin's own spans go (I3, decision 3).</summary>
    internal sealed class IntegrationsOtlpOptions
    {
        public const string Section = IntegrationsOptions.Section + ":Otlp";

        /// <summary>The Collector's integration receiver (OTLP/HTTP, port 4320), such as <c>https://otel-collector:4320</c>. Unset: runs have no telemetry.</summary>
        public string? Endpoint { get; set; }

        /// <summary>Spans one run exports. Spans started after it are not recorded and are counted (<c>spans_dropped</c>).</summary>
        public int MaxSpansPerRun { get; set; } = 10000;

        /// <summary>How long the end of a run waits to flush and shut the exporter down. A Collector that is down never fails the run.</summary>
        public TimeSpan FlushTimeout { get; set; } = TimeSpan.FromSeconds(5);
    }
}
