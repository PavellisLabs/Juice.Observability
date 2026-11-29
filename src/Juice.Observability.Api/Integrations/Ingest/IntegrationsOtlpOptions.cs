using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Integrations.Ingest
{
    /// <summary>Configuration <c>Modules:integrations:Otlp:*</c>: where a plugin's own spans go (I3, decision 3).</summary>
    internal sealed class IntegrationsOtlpOptions
    {
        public const string Section = IntegrationsOptions.Section + ":Otlp";

        /// <summary>The most <see cref="MaxSpansPerRun"/> may be: the exporter's batch queue is allocated up front at that size for every run (about 8 bytes a span).</summary>
        public const int MaxSpansPerRunLimit = 100_000;

        /// <summary>The Collector's integration receiver (OTLP/HTTP, port 4320), such as <c>https://otel-collector:4320</c>. Unset: runs have no telemetry.</summary>
        public string? Endpoint { get; set; }

        /// <summary>Spans one run exports (at most <see cref="MaxSpansPerRunLimit"/>). Spans started after it are not recorded and are counted (<c>spans_dropped</c>).</summary>
        public int MaxSpansPerRun { get; set; } = 10000;

        /// <summary>How long the end of a run waits to flush and shut the exporter down. A Collector that is down never fails the run.</summary>
        public TimeSpan FlushTimeout { get; set; } = TimeSpan.FromSeconds(5);
    }

    /// <summary>Refuses an over-cap <c>MaxSpansPerRun</c> at startup, with the key and the limit in the message.</summary>
    internal sealed class IntegrationsOtlpOptionsValidator : IValidateOptions<IntegrationsOtlpOptions>
    {
        public ValidateOptionsResult Validate(string? name, IntegrationsOtlpOptions options)
            => options.MaxSpansPerRun > IntegrationsOtlpOptions.MaxSpansPerRunLimit
                ? ValidateOptionsResult.Fail($"{IntegrationsOtlpOptions.Section}:MaxSpansPerRun is {options.MaxSpansPerRun}: at most {IntegrationsOtlpOptions.MaxSpansPerRunLimit} " +
                    "(the exporter's queue is allocated up front for every run).")
                : ValidateOptionsResult.Success;
    }
}
