using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;

namespace Juice.Observability.RumGateway;

/// <summary>OTLP/HTTP request bodies: protobuf, or JSON (<c>application/json</c>, or <c>text/plain</c> from <c>sendBeacon</c>) with hex ids.</summary>
internal static class Otlp
{
    private static readonly JsonParser Json = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));
    private static readonly HashSet<string> IdFields = ["traceId", "spanId", "parentSpanId", "trace_id", "span_id", "parent_span_id"];

    /// <summary>The message, or null for any other media type or a body that doesn't parse.</summary>
    public static T? Parse<T>(string? contentType, ReadOnlySpan<byte> body) where T : class, IMessage<T>, new()
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var type)) return null;
        try
        {
            switch (type.MediaType?.ToLowerInvariant())
            {
                case "application/x-protobuf":
                    return new MessageParser<T>(() => new T()).ParseFrom(body);
                case "application/json" or "text/plain":
                    var node = JsonNode.Parse(body);
                    HexIdsToBase64(node);
                    return Json.Parse<T>(node?.ToJsonString() ?? "");
                default:
                    return null;
            }
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidJsonException or JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    // OTLP JSON writes trace and span ids as hex; the protobuf JSON mapping reads bytes as base64.
    private static void HexIdsToBase64(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, value) in obj.ToList())
                {
                    if (IdFields.Contains(name) && value is JsonValue v && v.TryGetValue<string>(out var hex))
                    {
                        obj[name] = Convert.ToBase64String(Convert.FromHexString(hex));
                    }
                    else
                    {
                        HexIdsToBase64(value);
                    }
                }
                break;
            case JsonArray array:
                foreach (var item in array) HexIdsToBase64(item);
                break;
        }
    }
}
