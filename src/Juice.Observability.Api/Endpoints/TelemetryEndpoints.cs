using System.Buffers.Text;
using System.Text;
using System.Text.RegularExpressions;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.EntityFrameworkCore;
using Scope = Juice.Observability.Api.Modules.CoreServices.QueryScope;
using static Juice.Observability.Discovery.ClickHouseTelemetrySource;

namespace Juice.Observability.Api.Endpoints
{
    /// <summary>
    /// Telemetry exploration for the Console (UI architecture §3.3, Console requirements §5–§13): traces, logs, metrics,
    /// operations and dependency evidence through the Juice API, never ClickHouse directly. Platform-owned query templates
    /// only: every query filters on the Collector-stamped tenant, is bounded in time and rows, takes values only as
    /// parameters, and runs as <c>platform_reader</c> with its caps. Services, instances, resources and dependencies are
    /// named by their platform ids; the API maps them to telemetry attributes.
    /// </summary>
    public static partial class TelemetryEndpoints
    {
        public const string TenantKeyItem = "juice.tenant_key";
        public static readonly TimeSpan DefaultRange = TimeSpan.FromHours(1);
        public static readonly TimeSpan MaxSearchRange = TimeSpan.FromHours(24);
        public static readonly TimeSpan MaxSeriesRange = TimeSpan.FromDays(7);
        public const int MaxSpans = 1000;
        public const int MaxPoints = 500;
        public const int MaxBody = 4096;
        public const int MaxAttributes = 64;
        public const int MaxText = 256;
        /// <summary>Background operations are named by their SQL text.</summary>
        public const int MaxOperation = 1024;
        public const int MaxAttributeFilters = 5;

        private static readonly Regex TraceIdPattern = new("^[0-9a-f]{32}$", RegexOptions.Compiled);
        private static readonly Regex SpanIdPattern = new("^[0-9a-f]{16}$", RegexOptions.Compiled);
        // A W3C traceparent, "00-<trace id>-<span id>-<flags>": what Juice.Audit before 10.4 stored as a record's trace id.
        private static readonly Regex TraceParentPattern = new("^[0-9a-f]{2}-([0-9a-f]{32})-[0-9a-f]{16}-[0-9a-f]{2}$", RegexOptions.Compiled);
        private static readonly Regex AttributeKeyPattern = new(@"^[A-Za-z0-9_.\-]{1,128}$", RegexOptions.Compiled);
        private static readonly Regex MetricNamePattern = new(Juice.Observability.Rules.MetricSpec.NamePattern, RegexOptions.Compiled);

        private const string Environment = "JuiceEnvironment";
        /// <summary>A newest-first search's lower bound for the slice being read (ClickHouseTelemetrySource.QueryNewestFirstAsync).</summary>
        private const string SliceFrom = "{slice_from:DateTime64(9)}";
        private const string Instance = "JuiceServiceInstance";
        private const string Host = "JuiceHostName";
        private const string DbSystem = "lowerUTF8(if(SpanAttributes['db.system.name'] != '', SpanAttributes['db.system.name'], SpanAttributes['db.system']))";

        public static RouteGroupBuilder MapTelemetryEndpoints(this RouteGroupBuilder tenant)
        {
            var telemetry = tenant.MapGroup("/telemetry");
            telemetry.MapGet("/traces", SearchTracesAsync);
            telemetry.MapGet("/traces/{traceId}", GetTraceAsync);
            telemetry.MapGet("/traces/{traceId}/findings", GetTraceFindingsAsync);
            telemetry.MapGet("/logs", SearchLogsAsync);
            telemetry.MapGet("/operations", ListOperationsAsync);
            telemetry.MapGet("/metrics", ListMetricsAsync);
            telemetry.MapGet("/metrics/series", GetSeriesAsync);
            telemetry.MapGet("/service-stats", GetServiceStatsAsync);
            telemetry.MapGet("/dependencies", ListDependencyStatsAsync);
            telemetry.MapGet("/dependencies/{dependencyId:guid}", GetDependencyEvidenceAsync);
            tenant.MapGet("/search", SearchAsync);
            return tenant;
        }

        // ─── filters ───

        /// <summary>Filters shared by the telemetry queries. Platform ids are resolved here; telemetry names never come from input.</summary>
        public sealed record Filter
        {
            public Guid? ServiceId { get; init; }
            public string? Environment { get; init; }
            public Guid? InstanceId { get; init; }
            public Guid? ResourceId { get; init; }
            public Guid? DependencyId { get; init; }
            public string? Operation { get; init; }
            public string? TraceId { get; init; }
            public string? SpanId { get; init; }
            public string[]? Attribute { get; init; }
            public DateTimeOffset? From { get; init; }
            public DateTimeOffset? To { get; init; }
        }

        /// <summary>
        /// Where a newest-first page of traces or logs ended: a time in Unix nanoseconds and a tie-breaker, so the next page
        /// starts strictly after it and rows that share a timestamp are neither skipped nor repeated. Clients pass it back
        /// as <c>cursor</c> with the same window and filters.
        /// </summary>
        private readonly record struct Position(long Nanos, string Key)
        {
            public string Encode() => Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"{Nanos}:{Key}"));

            /// <summary>The position's time, rounded up to a tick; a time out of range is the latest one, so a search reads from the window's end.</summary>
            public DateTimeOffset Time => Nanos >= 0 && Nanos / 100 < DateTimeOffset.MaxValue.Ticks - DateTimeOffset.UnixEpoch.Ticks - 1
                ? DateTimeOffset.UnixEpoch.AddTicks(Nanos / 100 + 1)
                : DateTimeOffset.MaxValue;

            public static bool TryParse(string? text, out Position? position)
            {
                position = null;
                if (text is not { Length: > 0 }) return true;
                try
                {
                    var parts = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(text)).Split(':', 2);
                    if (parts.Length != 2 || !long.TryParse(parts[0], out var nanos) || parts[1] is not { Length: > 0 and <= 64 }) return false;
                    position = new Position(nanos, parts[1]);
                    return true;
                }
                catch (FormatException)
                {
                    return false;
                }
            }
        }

        private static IResult BadCursor() => Bad("Invalid cursor", "cursor is the nextCursor of a previous page.");

        private sealed class FilterException(IResult problem) : Exception
        {
            public IResult Problem { get; } = problem;
        }

        private static IResult Bad(string title, string detail)
            => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: title, detail: detail);

        private static FilterException Invalid(string title, string detail) => new(Bad(title, detail));

        private static FilterException Missing(string what) => new(Results.Problem(statusCode: StatusCodes.Status404NotFound, title: $"{what} not found"));

        private static async Task<Scope> ScopeAsync(HttpContext http, PlatformDbContext db, TimeProvider clock, Filter filter, int limit,
            TimeSpan maxRange, CancellationToken ct)
        {
            var end = filter.To ?? clock.GetUtcNow();
            var start = filter.From ?? end - DefaultRange;
            if (start >= end || end - start > maxRange)
            {
                throw Invalid("Invalid time range", $"from must be before to, at most {maxRange.TotalHours:0} hours apart.");
            }
            var tenantKey = (string)http.Items[TenantKeyItem]!;
            var tenantId = await db.Tenants.AsNoTracking().Where(t => t.Key == tenantKey).Select(t => t.Id).SingleAsync(ct);
            var scope = new Scope(new TelemetryWindow(tenantKey, start, end, limit));

            if (filter.ServiceId is { } serviceId)
            {
                var service = await db.Services.AsNoTracking().SingleOrDefaultAsync(s => s.TenantId == tenantId && s.Id == serviceId, ct)
                    ?? throw Missing("Service");
                scope.Conditions.Add(ServiceCondition(scope, service));
            }
            if (filter.Environment is { Length: > 0 } environment)
            {
                var key = environment.Trim().ToLowerInvariant();
                if (key.Length > 128) throw Invalid("Invalid environment", "environment is at most 128 characters.");
                scope.Conditions.Add(scope.EnvironmentCondition(key));
            }
            if (filter.InstanceId is { } instanceId)
            {
                var instance = await db.Instances.AsNoTracking().SingleOrDefaultAsync(i => i.TenantId == tenantId && i.Id == instanceId, ct)
                    ?? throw Missing("Instance");
                // A process's metrics include the scrape linked to it (W-66).
                var scrapes = await db.Instances.AsNoTracking().Where(i => i.TenantId == tenantId && i.ProcessInstanceId == instanceId).ToListAsync(ct);
                scope.Conditions.Add($"({string.Join(" OR ", scrapes.Prepend(instance).Select(i => InstanceCondition(scope, i)))})");
            }
            if (filter.ResourceId is { } resourceId)
            {
                var resource = await db.Resources.AsNoTracking().SingleOrDefaultAsync(r => r.TenantId == tenantId && r.Id == resourceId, ct)
                    ?? throw Missing("Resource");
                var (condition, spanOnly) = ResourceCondition(scope, resource);
                (spanOnly ? scope.SpanConditions : scope.Conditions).Add(condition);
            }
            if (filter.DependencyId is { } dependencyId)
            {
                var dependency = await db.Dependencies.AsNoTracking().SingleOrDefaultAsync(d => d.TenantId == tenantId && d.Id == dependencyId, ct)
                    ?? throw Missing("Dependency");
                scope.SpanConditions.Add(await DependencyConditionAsync(scope, db, dependency, ct));
            }
            if (filter.Operation is { Length: > 0 } operation)
            {
                if (operation.Length > MaxOperation) throw Invalid("Invalid operation", $"operation is at most {MaxOperation} characters.");
                scope.SpanConditions.Add($"SpanName = {scope.Add("String", operation)}");
            }
            if (filter.TraceId is { Length: > 0 } traceId)
            {
                scope.Conditions.Add($"TraceId = {scope.Add("String", TraceIdOf(traceId))}");
            }
            if (filter.SpanId is { Length: > 0 } spanId)
            {
                if (!SpanIdPattern.IsMatch(spanId.ToLowerInvariant())) throw Invalid("Invalid span id", "A span id is 16 hexadecimal characters.");
                scope.SpanConditions.Add($"SpanId = {scope.Add("String", spanId.ToLowerInvariant())}");
            }
            foreach (var attribute in (filter.Attribute ?? []).Select((a, i) => (Text: a, Index: i)))
            {
                var separator = attribute.Text.IndexOf('=');
                if (attribute.Index >= MaxAttributeFilters || separator < 1
                    || !AttributeKeyPattern.IsMatch(attribute.Text[..separator]) || attribute.Text.Length - separator - 1 > MaxText)
                {
                    throw Invalid("Invalid attribute", $"attribute is key=value, at most {MaxAttributeFilters} of them.");
                }
                scope.SpanConditions.Add($"SpanAttributes[{scope.Add("String", attribute.Text[..separator])}] = {scope.Add("String", attribute.Text[(separator + 1)..])}");
            }
            return scope;
        }

        private static string TraceIdOf(string traceId)
            => PlainTraceId(traceId) ?? throw Invalid("Invalid trace id", "A trace id is 32 hexadecimal characters, or a W3C traceparent.");

        /// <summary>The 32-hex trace id of a trace id or a W3C traceparent; <c>null</c> for anything else.</summary>
        private static string? PlainTraceId(string text)
        {
            var lower = text.Trim().ToLowerInvariant();
            if (TraceIdPattern.IsMatch(lower)) return lower;
            var parent = TraceParentPattern.Match(lower);
            return parent.Success ? parent.Groups[1].Value : null;
        }

        private static string ServiceCondition(Scope scope, Service service)
            => scope.ServiceCondition(service);

        /// <summary>The attributes discovery derived the instance key from (D1): the instance id, or host and process id.</summary>
        private static string InstanceCondition(Scope scope, ServiceInstance instance)
        {
            if (instance.KeySource == InstanceKeySource.Observed)
            {
                return $"{Instance} = {scope.Add("String", instance.InstanceKey)}";
            }
            var separator = instance.InstanceKey.LastIndexOf(':');
            return separator > 0
                ? $"{Instance} = '' AND lowerUTF8({Host}) = {scope.Add("String", instance.InstanceKey[..separator])} AND JuiceProcessPid = {scope.Add("String", instance.InstanceKey[(separator + 1)..])}"
                : $"{Instance} = '' AND lowerUTF8({Host}) = {scope.Add("String", instance.InstanceKey)}";
        }

        /// <summary>Hosts, containers and pods match resource attributes; databases and destinations match span attributes.</summary>
        private static (string Condition, bool SpanOnly) ResourceCondition(Scope scope, Resource resource)
        {
            string Attr(string key) => resource.Attributes.GetValueOrDefault(key, "");
            return resource.Type switch
            {
                ResourceType.Database => ($"{DbSystem} = {scope.Add("String", Attr("db.system.name"))} AND lowerUTF8(SpanAttributes['server.address']) = {scope.Add("String", Attr("server.address"))} AND SpanAttributes['db.namespace'] = {scope.Add("String", Attr("db.namespace"))}", true),
                ResourceType.MessagingDestination => ($"lowerUTF8(SpanAttributes['messaging.system']) = {scope.Add("String", Attr("messaging.system"))} AND SpanAttributes['messaging.destination.name'] = {scope.Add("String", Attr("messaging.destination.name"))}", true),
                ResourceType.Host => ($"(lowerUTF8(JuiceHostId) = {scope.Add("String", resource.Key)} OR (JuiceHostId = '' AND lowerUTF8({Host}) = {scope.Add("String", resource.Key)}))", false),
                ResourceType.Container => ($"lowerUTF8(JuiceContainerId) = {scope.Add("String", resource.Key)}", false),
                _ => (string.Join(" AND ", resource.Attributes.Where(kv => kv.Key.StartsWith("k8s.", StringComparison.Ordinal))
                    .Select(kv => $"{ResourceColumns.ColumnOf(kv.Key) ?? $"ResourceAttributes[{scope.Add("String", kv.Key)}]"} = {scope.Add("String", kv.Value)}").DefaultIfEmpty("false")), false),
            };
        }

        /// <summary>
        /// The calling side of a dependency: the source service's client or producer spans toward the target. For a service
        /// target, spans whose child runs in the target service (how discovery observed it).
        /// </summary>
        private static async Task<string> DependencyConditionAsync(Scope scope, PlatformDbContext db, Dependency dependency, CancellationToken ct)
        {
            var source = await db.Services.AsNoTracking().SingleAsync(s => s.Id == dependency.SourceServiceId, ct);
            var target = dependency.TargetServiceId is { } targetId ? await db.Services.AsNoTracking().SingleAsync(s => s.Id == targetId, ct) : null;
            var resource = target is null ? await db.Resources.AsNoTracking().SingleAsync(r => r.Id == dependency.TargetResourceId, ct) : null;
            return DependencyCondition(scope, source, target, resource);
        }

        /// <summary><see cref="DependencyConditionAsync"/> with the edge's ends already loaded: its target service, or else its target resource.</summary>
        internal static string DependencyCondition(Scope scope, Service source, Service? target, Resource? resource)
        {
            var condition = ServiceCondition(scope, source);
            if (target is not null)
            {
                return $"""
                    {condition} AND SpanKind IN ('Client', 'Producer') AND (TraceId, SpanId) IN (
                        SELECT TraceId, ParentSpanId FROM otel.otel_traces
                        WHERE {Tenant} AND Timestamp >= {From} AND Timestamp < {To} + INTERVAL 5 MINUTE
                          AND {ServiceCondition(scope, target)} AND SpanKind IN ('Server', 'Consumer'))
                    """;
            }
            return $"{condition} AND SpanKind IN ('Client', 'Producer', 'Consumer') AND {ResourceCondition(scope, resource!).Condition}";
        }

        private static IResult? Limit(int? limit, out int take)
        {
            take = limit ?? Cursor.DefaultLimit;
            return take is < 1 or > Cursor.MaxLimit ? Bad("Invalid limit", $"limit must be between 1 and {Cursor.MaxLimit}.") : null;
        }

        private static async Task<IResult> Run(Func<Task<IResult>> query)
        {
            try
            {
                return await query();
            }
            catch (FilterException e)
            {
                return e.Problem;
            }
        }

        internal static Dictionary<string, string> Bounded(object value)
            => ((IDictionary<string, string>)value).OrderBy(kv => kv.Key, StringComparer.Ordinal).Take(MaxAttributes)
                .ToDictionary(kv => kv.Key, kv => kv.Value[..Math.Min(kv.Value.Length, kv.Key == "exception.stacktrace" ? MaxBody : 1024)]);

        private static string? NonEmpty(string value) => value.Length == 0 ? null : value;

        /// <summary>Flags 0 are also what a source without flags writes, so only set flags without the sampled bit (W3C 0x01) say "not sampled".</summary>
        private static bool? Sampled(string traceId, int flags) => traceId.Length == 0 || flags == 0 ? null : (flags & 1) == 1;

        private static double Ms(object nanos) => Convert.ToDouble(nanos) / 1_000_000d;
    }
}
