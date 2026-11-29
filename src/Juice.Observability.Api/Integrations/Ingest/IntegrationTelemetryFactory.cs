using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Juice.Observability.Data;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Juice.Observability.Api.Integrations.Ingest
{
    /// <summary>The name of the secret the core adds to every plugin (an instance's token for the integration receiver). A plugin can't declare it.</summary>
    internal static class IntegrationOtlpToken
    {
        public const string SecretName = "otlpToken";

        public static readonly IntegrationSecretSpec Spec = new(SecretName, "Integration OTLP token", Required: false);
    }

    /// <summary>
    /// Makes the telemetry of one run (decision 3). It is on only when the endpoint is set and the instance's <c>otlpToken</c> secret resolves to a token that names
    /// this instance and plugin. Whatever is wrong, the run goes on with <see cref="DisabledTelemetry"/> and the reason is counted; the token text is never logged.
    /// The Collector takes the instance and kind from the token and overwrites what is set here, so the attributes below are a convenience, not the identity.
    /// </summary>
    internal sealed partial class IntegrationTelemetryFactory : IIntegrationTelemetryFactory, IDisposable
    {
        internal static readonly Meter Meter = new(WorkerPulse.MeterName);
        private static readonly Counter<long> Runs = Meter.CreateCounter<long>("juice.integration.telemetry.runs", "{run}",
            "How each integration run's own telemetry went, by plugin, instance and state");

        [GeneratedRegex("^jit_(?<plugin>[a-z][a-z0-9.-]{0,62})_(?<instance>[0-9a-f]{32})_[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
        private static partial Regex TokenShape();

        private readonly IntegrationsOtlpOptions _options;
        private readonly IConfiguration _configuration;
        private readonly ILogger<IntegrationTelemetryFactory> _logger;
        // One long-lived handler (connections are pooled in it); every run gets an HttpClient of its own over it, because an exporter's shutdown calls
        // CancelPendingRequests on its client, which would cancel the in-flight exports of every other run sharing one.
        private readonly Lazy<(HttpClientHandler? Handler, string? Problem)> _client;

        public IntegrationTelemetryFactory(IOptions<IntegrationsOtlpOptions> options, IConfiguration configuration, ILogger<IntegrationTelemetryFactory> logger)
        {
            _options = options.Value;
            _configuration = configuration;
            _logger = logger;
            _client = new Lazy<(HttpClientHandler?, string?)>(() =>
            {
                var problem = PlatformTelemetry.LoadCa(_configuration["Telemetry:Otlp:CaFile"], out var ca);
                if (problem is not null)
                {
                    return (null, problem);
                }
                var handler = new HttpClientHandler();
                if (ca is not null)
                {
                    handler.ServerCertificateCustomValidationCallback = (_, certificate, presented, errors) => PlatformTelemetry.Trusted(ca, certificate, errors, presented);
                }
                return (handler, null);
            });
        }

        public IIntegrationTelemetry Create(IntegrationInstance instance, IIntegrationSecrets secrets)
        {
            var id = instance.Id.ToString("N");
            var (state, telemetry) = Build(instance, id, secrets);
            Runs.Add(1, Tags(instance.PluginKey, id, state));
            return telemetry;
        }

        private (string State, IIntegrationTelemetry Telemetry) Build(IntegrationInstance instance, string id, IIntegrationSecrets secrets)
        {
            if (string.IsNullOrWhiteSpace(_options.Endpoint) || TracesEndpoint(_options.Endpoint) is not { } endpoint || _options.MaxSpansPerRun < 1)
            {
                return ("no_endpoint", new DisabledTelemetry());
            }
            string token;
            try
            {
                // A file or an environment variable, read now: the factory is synchronous and the read is local.
                token = secrets.GetAsync(IntegrationOtlpToken.SecretName, CancellationToken.None).AsTask().GetAwaiter().GetResult().Trim();
            }
            catch (IntegrationSecretException)
            {
                return ("no_token", new DisabledTelemetry());
            }
            var match = TokenShape().Match(token);
            if (!match.Success)
            {
                return ("no_token", new DisabledTelemetry());
            }
            if (match.Groups["instance"].Value != id || match.Groups["plugin"].Value != instance.PluginKey)
            {
                return ("token_mismatch", new DisabledTelemetry());
            }
            var (handler, problem) = _client.Value;
            if (handler is null)
            {
                _logger.LogWarning("Integration telemetry is off: {Problem}", problem);
                return ("no_endpoint", new DisabledTelemetry());
            }
            return ("enabled", new RunTelemetry(instance.PluginKey, id, endpoint, token, handler, _options.MaxSpansPerRun, _options.FlushTimeout, instance.PluginKey));
        }

        /// <summary>The OTLP/HTTP traces path on an absolute http or https base URL (a URL that already names it is kept); null for anything else.</summary>
        internal static Uri? TracesEndpoint(string endpoint)
        {
            var trimmed = endpoint.Trim().TrimEnd('/');
            var full = trimmed.EndsWith("/v1/traces", StringComparison.Ordinal) ? trimmed : trimmed + "/v1/traces";
            return Uri.TryCreate(full, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri : null;
        }

        /// <summary>The exporter queue: room for every span the cap lets in (at least the default 2048).</summary>
        internal static int QueueSize(int maxSpansPerRun) => Math.Max(2048, maxSpansPerRun);

        internal static TagList Tags(string plugin, string instance, string state) => new() { { "plugin", plugin }, { "instance", instance }, { "state", state } };

        public void Dispose()
        {
            if (_client.IsValueCreated)
            {
                _client.Value.Handler?.Dispose();
            }
        }

        /// <summary>Lets the first <c>max</c> spans of a run be recorded and drops the rest, counting them.</summary>
        internal sealed class CappedSampler(int max) : Sampler
        {
            private long _seen;

            public long Dropped => Math.Max(0, Interlocked.Read(ref _seen) - max);

            public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
                => Interlocked.Increment(ref _seen) <= max ? new SamplingResult(SamplingDecision.RecordAndSample) : new SamplingResult(SamplingDecision.Drop);
        }

        /// <summary>One run's exporter. Disposing flushes (bounded), shuts it down and counts the spans the cap dropped.</summary>
        private sealed class RunTelemetry : IIntegrationTelemetry, IAsyncDisposable
        {
            private readonly HttpClient _client;
            private readonly TracerProvider _provider;
            private readonly CappedSampler _sampler;
            private readonly TimeSpan _flush;
            private readonly string _plugin;
            private readonly string _instance;
            private int _disposed;

            public RunTelemetry(string plugin, string instance, Uri endpoint, string token, HttpMessageHandler handler, int max, TimeSpan flush, string kind)
            {
                // The run's own client over the shared handler (which it never disposes): the exporter's shutdown cancels only this run's requests.
                _client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };
                var client = _client;
                _plugin = plugin;
                _instance = instance;
                _flush = flush > TimeSpan.Zero ? flush : TimeSpan.FromSeconds(5);
                _sampler = new CappedSampler(max);
                Executions = new ActivitySource($"Juice.Integration.{instance}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}");
                _provider = Sdk.CreateTracerProviderBuilder()
                    .ConfigureResource(r => r.AddService(plugin, serviceNamespace: "juice-integrations", autoGenerateServiceInstanceId: false)
                        .AddAttributes([new("juice.integration.instance", instance), new("juice.integration.kind", kind)]))
                    .AddSource(Executions.Name)
                    .SetSampler(_sampler)
                    .AddOtlpExporter(exporter =>
                    {
                        exporter.Endpoint = endpoint;
                        exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
                        exporter.Headers = $"Authorization=Bearer {token}";
                        exporter.HttpClientFactory = () => client;
                        exporter.TimeoutMilliseconds = (int)_flush.TotalMilliseconds;
                        exporter.BatchExportProcessorOptions.ScheduledDelayMilliseconds = 1000;
                        // Room for every span the cap lets in, so the queue never drops one the cap counted as recorded (spans_dropped stays honest).
                        exporter.BatchExportProcessorOptions.MaxQueueSize = QueueSize(max);
                    })
                    .Build()!;
            }

            public bool Enabled => true;

            public ActivitySource Executions { get; }

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }
                var milliseconds = (int)_flush.TotalMilliseconds;
                try
                {
                    // Both calls are bounded by the same timeout, and the wait itself too: a Collector that is down costs the run at most this long.
                    await Task.Run(() =>
                    {
                        _provider.ForceFlush(milliseconds);
                        _provider.Shutdown(milliseconds);
                    }).WaitAsync(_flush + TimeSpan.FromSeconds(1));
                }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException or ObjectDisposedException)
                {
                }
                finally
                {
                    Executions.Dispose();
                    if (_sampler.Dropped > 0)
                    {
                        Runs.Add(1, Tags(_plugin, _instance, "spans_dropped"));
                    }
                    // Disposed off the run's path: a provider stuck in a dead connection must not hold it.
                    _ = Task.Run(() =>
                    {
                        _provider.Dispose();
                        _client.Dispose();
                    });
                }
            }
        }
    }
}
