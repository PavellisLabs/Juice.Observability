using System.Buffers;
using System.Net;
using Google.Protobuf;
using Juice.Observability.Rum.Contracts;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace Juice.Observability.RumGateway;

/// <summary>
/// <c>/v1/rum/{appKey}/{traces|logs}</c> (spec rum-1 §3.3, W-79, W-84), in this order: snapshot, key, origin (a preflight is answered here),
/// rate, encoding and size, parse, bot, normalize, forward. Every refusal is counted and carries no body, so no answer tells a wrong key from
/// a wrong origin.
/// </summary>
internal sealed class Ingest(SnapshotStore snapshot, RateLimiter limiter, Forwarder forwarder, TimeProvider clock, IOptions<GatewayOptions> options)
{
    private readonly IReadOnlyList<IPNetwork> _proxies = options.Value.Proxies();

    public async Task HandleAsync(HttpContext context, string appKey, string signal)
    {
        var request = context.Request;
        var post = HttpMethods.IsPost(request.Method);
        if (signal is not ("traces" or "logs") || !(post || HttpMethods.IsOptions(request.Method)))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        // Read once: a snapshot swapped mid-request doesn't change this one.
        if (snapshot.Current is not { } keys)
        {
            Refuse(context, StatusCodes.Status503ServiceUnavailable, RumRefusal.NoSnapshot, "");
            return;
        }
        if (!RumAppKey.Format().IsMatch(appKey) || !keys.TryGetValue(appKey, out var registration))
        {
            Refuse(context, StatusCodes.Status403Forbidden, RumRefusal.UnknownKey, "");
            return;
        }
        var source = registration.SourceId;
        if (request.Headers.Origin is not [var raw] || !RumOrigin.TryNormalize(raw, out var origin) || !registration.Origins.Contains(origin))
        {
            Refuse(context, StatusCodes.Status403Forbidden, RumRefusal.Origin, source);
            return;
        }
        var headers = context.Response.Headers;
        headers.AccessControlAllowOrigin = origin;
        headers.Vary = "Origin";
        if (!post)
        {
            headers.AccessControlAllowMethods = "POST";
            headers.AccessControlAllowHeaders = "Content-Type";
            headers.AccessControlMaxAge = "600";
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var r = registration.Source;
        // The client first: a client over its own limit must not spend the key's tokens, or one flood would starve every other client.
        if (!limiter.TryClient(RateLimiter.ClientOf(context, _proxies), appKey, r.RatePerClientPerMinute, out var retry)
            || !limiter.TryKey(appKey, r.RatePerKeyPerSecond, out retry))
        {
            headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Refuse(context, StatusCodes.Status429TooManyRequests, RumRefusal.Rate, source);
            return;
        }
        // Never decompressed: a small body can't become a large one here.
        if (request.Headers.ContentEncoding is { Count: > 0 } encoding && !string.Equals(encoding.ToString(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            Refuse(context, StatusCodes.Status400BadRequest, RumRefusal.Schema, source);
            return;
        }
        if (request.ContentLength > RumLimits.MaxBodyBytes)
        {
            Refuse(context, StatusCodes.Status413PayloadTooLarge, RumRefusal.Size, source);
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(RumLimits.MaxBodyBytes + 1);
        try
        {
            int length;
            try
            {
                length = await ReadAsync(request.Body, buffer, context.RequestAborted);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                length = int.MaxValue;   // Kestrel's own body limit (Program.cs): the same refusal as below
            }
            if (length > RumLimits.MaxBodyBytes)
            {
                Refuse(context, StatusCodes.Status413PayloadTooLarge, RumRefusal.Size, source);
                return;
            }
            IMessage? input = signal == "traces"
                ? Otlp.Parse<ExportTraceServiceRequest>(request.ContentType, buffer.AsSpan(0, length))
                : Otlp.Parse<ExportLogsServiceRequest>(request.ContentType, buffer.AsSpan(0, length));
            var userAgent = request.Headers.UserAgent.ToString();
            IMessage? output = null;
            var untimely = 0;
            var now = clock.GetUtcNow();
            try
            {
                output = input switch
                {
                    ExportTraceServiceRequest traces => Normalizer.Traces(traces, registration, Agent.Of(userAgent), now, out untimely),
                    ExportLogsServiceRequest logs => Normalizer.Logs(logs, registration, Agent.Of(userAgent), now, out untimely),
                    _ => null,
                };
            }
            catch (InvalidDataException)
            {
                // Over a limit, or malformed ids: refused below as a schema error.
            }
            if (output is null)
            {
                Refuse(context, StatusCodes.Status400BadRequest, RumRefusal.Schema, source);
                return;
            }
            var received = Count(input!);
            if (Agent.IsBot(userAgent))
            {
                GatewayMetrics.Drop("bot", received);
                context.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }
            var items = Count(output);
            if (untimely > 0) GatewayMetrics.Drop("time", untimely);
            if (received - untimely > items) GatewayMetrics.Drop("filtered", received - untimely - items);
            if (items > 0 && !await forwarder.SendAsync(signal, output, context.RequestAborted))
            {
                headers.RetryAfter = "5";
                Refuse(context, StatusCodes.Status503ServiceUnavailable, RumRefusal.Unavailable, source);
                return;
            }
            GatewayMetrics.Forwarded(signal, items);
            context.Response.StatusCode = StatusCodes.Status202Accepted;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int Count(IMessage message) => message switch
    {
        ExportTraceServiceRequest t => t.ResourceSpans.Sum(x => x.ScopeSpans.Sum(s => s.Spans.Count)),
        ExportLogsServiceRequest l => l.ResourceLogs.Sum(x => x.ScopeLogs.Sum(s => s.LogRecords.Count)),
        _ => 0,
    };

    // Up to one byte past the limit, chunked or not: what comes after it is never read.
    private static async Task<int> ReadAsync(Stream body, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        int read;
        while (total <= RumLimits.MaxBodyBytes && (read = await body.ReadAsync(buffer.AsMemory(total, RumLimits.MaxBodyBytes + 1 - total), ct)) > 0)
        {
            total += read;
        }
        return total;
    }

    private static void Refuse(HttpContext context, int status, string reason, string sourceId)
    {
        GatewayMetrics.Refused(reason, sourceId);
        context.Response.StatusCode = status;
    }
}
