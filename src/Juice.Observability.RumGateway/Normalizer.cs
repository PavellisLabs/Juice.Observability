using System.Text.RegularExpressions;
using Google.Protobuf;
using Google.Protobuf.Collections;
using Juice.Observability.Rum.Contracts;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;
using A = Juice.Observability.Rum.Contracts.RumAttributes;

namespace Juice.Observability.RumGateway;

/// <summary>
/// Step 6 of the Gateway (AC-51, AC-53, W-80): a new message built from the caller's, never the caller's edited. Each resource is new and
/// holds only the registration's stamps, the reduced user agent and the connection type; a scope keeps its name only; an item keeps its
/// ids, times, kind, status code and the allowlisted attributes, each value checked or normalized. Over a <see cref="RumLimits"/> bound, or
/// with malformed ids, the request is refused (<see cref="InvalidDataException"/>).
/// </summary>
internal static partial class Normalizer
{
    private static readonly HashSet<string> Methods = ["GET", "HEAD", "POST", "PUT", "DELETE", "CONNECT", "OPTIONS", "TRACE", "PATCH"];
    private static readonly HashSet<string> Vitals = ["LCP", "INP", "CLS", "FCP", "TTFB"];
    private static readonly HashSet<string> Ratings = ["good", "needs-improvement", "poor"];
    private static readonly HashSet<string> ErrorKinds = ["error", "unhandledrejection", "resource"];
    private static readonly HashSet<string> Connections = ["4g", "3g", "2g", "slow-2g"];

    public static ExportTraceServiceRequest Traces(ExportTraceServiceRequest input, Registration registration, Agent agent, DateTimeOffset now, out int untimely)
    {
        CheckCount(input.ResourceSpans.Sum(r => r.ScopeSpans.Sum(s => s.Spans.Count)));
        var window = Window.Around(now);
        untimely = 0;
        var output = new ExportTraceServiceRequest();
        foreach (var resourceSpans in input.ResourceSpans)
        {
            var resource = new ResourceSpans { Resource = Stamp(registration, agent, resourceSpans.Resource) };
            foreach (var scopeSpans in resourceSpans.ScopeSpans)
            {
                var scope = new ScopeSpans { Scope = Scope(scopeSpans.Scope) };
                foreach (var span in scopeSpans.Spans)
                {
                    Id(span.TraceId, 16, false);
                    Id(span.SpanId, 8, false);
                    Id(span.ParentSpanId, 8, true);
                    if (!window.Holds(span.StartTimeUnixNano) || !window.Holds(span.EndTimeUnixNano))
                    {
                        untimely++;
                        continue;
                    }
                    if (!Sampled(span.Attributes, registration)) continue;
                    var copy = new Span
                    {
                        TraceId = span.TraceId, SpanId = span.SpanId, ParentSpanId = span.ParentSpanId, Flags = span.Flags,
                        Name = SpanName().IsMatch(span.Name) ? span.Name : "span",
                        Kind = Enum.IsDefined(span.Kind) ? span.Kind : Span.Types.SpanKind.Unspecified,
                        StartTimeUnixNano = span.StartTimeUnixNano, EndTimeUnixNano = span.EndTimeUnixNano,
                        Status = new Status { Code = span.Status is { } s && Enum.IsDefined(s.Code) ? s.Code : Status.Types.StatusCode.Unset },
                    };
                    Attributes(span.Attributes, copy.Attributes, registration);
                    scope.Spans.Add(copy);
                }
                if (scope.Spans.Count > 0) resource.ScopeSpans.Add(scope);
            }
            if (resource.ScopeSpans.Count > 0) output.ResourceSpans.Add(resource);
        }
        return output;
    }

    /// <summary>Only the two RUM events are kept; any other record is dropped.</summary>
    public static ExportLogsServiceRequest Logs(ExportLogsServiceRequest input, Registration registration, Agent agent, DateTimeOffset now, out int untimely)
    {
        CheckCount(input.ResourceLogs.Sum(r => r.ScopeLogs.Sum(s => s.LogRecords.Count)));
        var window = Window.Around(now);
        untimely = 0;
        var output = new ExportLogsServiceRequest();
        foreach (var resourceLogs in input.ResourceLogs)
        {
            var resource = new ResourceLogs { Resource = Stamp(registration, agent, resourceLogs.Resource) };
            foreach (var scopeLogs in resourceLogs.ScopeLogs)
            {
                var scope = new ScopeLogs { Scope = Scope(scopeLogs.Scope) };
                foreach (var record in scopeLogs.LogRecords)
                {
                    Id(record.TraceId, 16, true);
                    Id(record.SpanId, 8, true);
                    // Older SDKs name the event in an attribute.
                    var name = record.EventName.Length > 0 ? record.EventName : record.Attributes.FirstOrDefault(a => a.Key == "event.name")?.Value?.StringValue;
                    if (name is not (A.WebVitalEvent or A.ErrorEvent)) continue;
                    if (!window.Holds(record.TimeUnixNano))
                    {
                        untimely++;
                        continue;
                    }
                    if (name != A.ErrorEvent && !Sampled(record.Attributes, registration)) continue;
                    var copy = new LogRecord
                    {
                        TimeUnixNano = record.TimeUnixNano, ObservedTimeUnixNano = record.ObservedTimeUnixNano, EventName = name,
                        SeverityNumber = Enum.IsDefined(record.SeverityNumber) ? record.SeverityNumber : SeverityNumber.Unspecified,
                        TraceId = record.TraceId, SpanId = record.SpanId, Flags = record.Flags,
                    };
                    if (record.Body?.ValueCase == AnyValue.ValueOneofCase.StringValue)
                    {
                        copy.Body = Text(RumMasks.Apply(record.Body.StringValue, RumLimits.MaxMessageChars));
                    }
                    Attributes(record.Attributes, copy.Attributes, registration);
                    scope.LogRecords.Add(copy);
                }
                if (scope.LogRecords.Count > 0) resource.ScopeLogs.Add(scope);
            }
            if (resource.ScopeLogs.Count > 0) output.ResourceLogs.Add(resource);
        }
        return output;
    }

    /// <summary>
    /// The registration's sample rate, enforced whatever the page says (O-1): per session, so a session is kept or dropped whole. The session
    /// id is random, so its first 8 hex digits over 2^32 are its draw; the SDK draws the same way. No valid session id: kept only at rate 1.
    /// </summary>
    internal static bool Sampled(RepeatedField<KeyValue> attributes, Registration registration)
    {
        var rate = registration.Source.SampleRate;
        if (rate >= 1) return true;
        var session = attributes.FirstOrDefault(a => a.Key == A.Session)?.Value?.StringValue;
        return session is not null && RumSession.Id().IsMatch(session)
            && Convert.ToUInt32(session[..8], 16) / 4294967296.0 < rate;
    }

    /// <summary>The item times kept, in Unix nanoseconds: a day back to ten minutes ahead. Rows spread over many days break ClickHouse inserts and TTL.</summary>
    private readonly record struct Window(ulong From, ulong To)
    {
        public static Window Around(DateTimeOffset now) => new(Nanos(now.AddHours(-24)), Nanos(now.AddMinutes(10)));

        public bool Holds(ulong time) => time >= From && time <= To;

        private static ulong Nanos(DateTimeOffset time) => (ulong)(time - DateTimeOffset.UnixEpoch).Ticks * 100;
    }

    private static void CheckCount(int items)
    {
        if (items > RumLimits.MaxItemsPerRequest) throw new InvalidDataException();
    }

    // A trace id of 16 bytes or a span id of 8 (empty where optional): anything else is malformed.
    private static void Id(ByteString id, int length, bool optional)
    {
        if (id.Length != length && !(optional && id.Length == 0)) throw new InvalidDataException();
    }

    private static Resource Stamp(Registration registration, Agent agent, Resource? caller)
    {
        var r = registration.Source;
        var connection = caller?.Attributes.FirstOrDefault(a => a.Key == A.Connection)?.Value?.StringValue;
        var resource = new Resource();
        resource.Attributes.Add([
            Pair(A.ServiceName, r.ServiceName), Pair(A.ServiceNamespace, r.ServiceNamespace), Pair(A.Environment, r.Environment),
            Pair(A.SourceId, registration.SourceId), Pair(A.RetentionDays, r.RetentionDays.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            Pair(A.BrowserFamily, agent.Family), Pair(A.BrowserMajor, agent.Major), Pair(A.OsFamily, agent.Os), Pair(A.DeviceType, agent.Device),
            Pair(A.Connection, connection is not null && Connections.Contains(connection) ? connection : "unknown"),
        ]);
        return resource;
    }

    private static InstrumentationScope Scope(InstrumentationScope? caller)
        => new() { Name = caller is not null && ScopeName().IsMatch(caller.Name) ? caller.Name : "" };

    private static void Attributes(RepeatedField<KeyValue> from, RepeatedField<KeyValue> to, Registration registration)
    {
        if (from.Count > RumLimits.MaxAttributesPerItem) throw new InvalidDataException();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attribute in from)
        {
            if (seen.Add(attribute.Key) && Value(attribute.Key, attribute.Value, registration) is { } value)
            {
                to.Add(new KeyValue { Key = attribute.Key, Value = value });
            }
        }
    }

    /// <summary>The value kept for an allowlisted key, or null: the attribute is dropped (any other key, a wrong type or a value out of its set).</summary>
    private static AnyValue? Value(string key, AnyValue? value, Registration registration)
    {
        var text = value?.ValueCase == AnyValue.ValueOneofCase.StringValue ? value.StringValue : null;
        return key switch
        {
            A.Route or A.UrlTemplate when text is not null => Text(RumRoute.Normalize(text)),
            A.Session or A.PageView when text is not null && RumSession.Id().IsMatch(text) => value,
            A.Propagated when value?.ValueCase == AnyValue.ValueOneofCase.BoolValue => value,
            A.HttpMethod when text is not null => Text(Methods.Contains(text) ? text : "_OTHER"),
            A.ServerAddress when text is not null && Host().IsMatch(text) => value,
            A.Query when text is not null && QueryOf(text, registration) is { Length: > 0 } query => Text(query),
            A.Status when value?.ValueCase == AnyValue.ValueOneofCase.IntValue && value.IntValue is >= 100 and <= 599 => value,
            A.VitalName when text is not null && Vitals.Contains(text) => value,
            A.VitalRating when text is not null && Ratings.Contains(text) => value,
            A.ErrorKind when text is not null && ErrorKinds.Contains(text) => value,
            A.VitalValue when Number(value) is { } number && double.IsFinite(number) && number is >= 0 and <= 1e7 => new AnyValue { DoubleValue = number },
            A.ExceptionType when text is not null => Text(TypeName().IsMatch(text) ? text : "Error"),
            A.ExceptionMessage when text is not null => Text(RumMasks.Apply(text, RumLimits.MaxMessageChars)),
            A.ExceptionStacktrace when text is not null => Text(RumMasks.Apply(text, RumLimits.MaxStackChars)),
            _ => null,
        };
    }

    private static double? Number(AnyValue? value) => value?.ValueCase switch
    {
        AnyValue.ValueOneofCase.DoubleValue => value.DoubleValue,
        AnyValue.ValueOneofCase.IntValue => value.IntValue,
        _ => null,
    };

    /// <summary>The allowlisted parameters only, each value normalized as a route segment (a number becomes <c>:id</c>, an e-mail <c>:email</c>).</summary>
    private static string QueryOf(string raw, Registration registration)
    {
        var pairs = raw.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).Where(p => registration.Query.Contains(p[0]))
            .Select(p => p.Length == 1 || p[1].Length == 0 ? p[0] + "=" : $"{p[0]}={QueryValue(p[1])}");
        return RumMasks.Cap(string.Join('&', pairs), RumLimits.MaxValueChars);
    }

    private static string QueryValue(string value) => value.IndexOfAny(['/', '?', '#']) >= 0 ? ":x" : RumRoute.Normalize("/" + value)[1..];

    private static KeyValue Pair(string key, string value) => new() { Key = key, Value = Text(value) };

    private static AnyValue Text(string value) => new() { StringValue = value };

    [GeneratedRegex(@"^[A-Za-z0-9 _./:-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SpanName();

    [GeneratedRegex(@"^[A-Za-z0-9@_./:-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ScopeName();

    [GeneratedRegex(@"^[A-Za-z0-9_.$]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TypeName();

    [GeneratedRegex(@"^[A-Za-z0-9.:\[\]-]{1,253}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Host();
}
