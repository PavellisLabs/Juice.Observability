using System.Diagnostics.Metrics;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace Juice.Observability.RumGateway;

/// <summary>
/// The Gateway's counters (ZT §9.1 rule 8). Labels are fixed sets and the registration's source id: never an app key, an address or an origin.
/// </summary>
internal static class GatewayMetrics
{
    public const string MeterName = "Juice.Observability.RumGateway";

    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Refusals = Meter.CreateCounter<long>("juice.security.refusals", description: "Requests refused at an enforcement point");
    private static readonly Counter<long> Accepted = Meter.CreateCounter<long>("juice.rum.gateway.accepted", description: "Items forwarded to the RUM Collector");
    private static readonly Counter<long> Dropped = Meter.CreateCounter<long>("juice.rum.gateway.dropped", description: "Items accepted and not forwarded");

    public static void Refused(string reason, string sourceId)
        => Refusals.Add(1, new("kind", "rum.gateway.ingest"), new("reason", reason), new("juice.source.id", sourceId));

    public static void Forwarded(string signal, int items) => Accepted.Add(items, new KeyValuePair<string, object?>("signal", signal));

    public static void Drop(string reason, int items) => Dropped.Add(items, new KeyValuePair<string, object?>("reason", reason));
}

/// <summary>
/// Exports the counters to the RUM Collector's <c>/v1/metrics</c> under the Gateway's token, with the Gateway's source id as
/// <c>juice.source.id</c> (the receiver drops a resource without one). The id is in the token, so the export starts once the API has written it.
/// </summary>
internal sealed class MetricsExport(GatewayToken token, IOptions<GatewayOptions> options) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        using var timer = new PeriodicTimer(o.PollInterval);
        string? first;
        while ((first = token.Current()) is null && await timer.WaitForNextTickAsync(stoppingToken)) { }
        if (first is null) return;
        using var client = new HttpClient(new Bearer(token) { InnerHandler = Forwarder.Handler(o) });
        // Built and disposed on this one flow: the final flush runs once the host stops, never beside the build.
        using var provider = Sdk.CreateMeterProviderBuilder()
            .ConfigureResource(r => r.AddService("juice-rum-gateway", autoGenerateServiceInstanceId: false)
                .AddAttributes([new("juice.source.id", GatewayToken.SourceIdOf(first))]))
            .AddMeter(GatewayMetrics.MeterName)
            .AddOtlpExporter((exporter, reader) =>
            {
                exporter.Endpoint = new Uri($"{o.CollectorEndpoint.TrimEnd('/')}/v1/metrics");
                exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
                exporter.HttpClientFactory = () => client;
                reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 15_000;
            })
            .Build();
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // The token as it is now on every export: it rotates without a restart. Both paths: the OTLP exporter sends with the synchronous Send.
    internal sealed class Bearer(GatewayToken token) : DelegatingHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => base.Send(Authorize(request), cancellationToken);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => base.SendAsync(Authorize(request), cancellationToken);

        private HttpRequestMessage Authorize(HttpRequestMessage request)
        {
            request.Headers.Authorization = token.Current() is { } bearer ? new("Bearer", bearer) : null;
            return request;
        }
    }
}
