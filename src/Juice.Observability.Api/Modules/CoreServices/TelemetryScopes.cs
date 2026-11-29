using System.Data.Common;
using System.Text.RegularExpressions;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules;
using Juice.Observability.Signals;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Modules.CoreServices
{
    /// <summary>
    /// A validated query scope: the window and the span-level and resource-level conditions, with the parameters they carry. The core's own telemetry endpoints build
    /// theirs from a request (<see cref="Endpoints.TelemetryEndpoints"/>), and <see cref="ITelemetryScopes"/> hands a module one built the same way for the platform
    /// tenant, so the predicates are the core's in both.
    /// </summary>
    internal sealed class QueryScope(TelemetryWindow window)
    {
        private const string Environment = "JuiceEnvironment";

        public TelemetryWindow Window { get; } = window;

        public Dictionary<string, object> Parameters { get; } = [];

        /// <summary>Conditions with <c>{time}</c> for the table's time column.</summary>
        public List<string> Conditions { get; } = [$"{ClickHouseTelemetrySource.Tenant}", $"{{time}} >= {ClickHouseTelemetrySource.From}", $"{{time}} < {ClickHouseTelemetrySource.To}"];

        /// <summary>Conditions only spans can meet (span attributes, names, ids); empty for logs and metrics.</summary>
        public List<string> SpanConditions { get; } = [];

        public string Where(string time, bool spans = false)
            => string.Join(" AND ", (spans ? Conditions.Concat(SpanConditions) : Conditions).Select(c => c.Replace("{time}", time)));

        public string Add(string name, object value)
        {
            var key = $"p{Parameters.Count}";
            Parameters[key] = value;
            return $"{{{key}:{name}}}";
        }

        /// <summary>The calling service's rows: its name and namespace.</summary>
        public string ServiceCondition(Service service)
            => $"ServiceName = {Add("String", service.Name)} AND JuiceServiceNamespace = {Add("String", service.Namespace)}";

        /// <summary>
        /// The environment's rows, by its key as the Console writes it (trimmed, lower case). <paramref name="key"/> is already trimmed and lower case; the
        /// unspecified environment is the rows with none.
        /// </summary>
        public string EnvironmentCondition(string key)
            => $"lowerUTF8(trimBoth({Environment})) = {Add("String", key == Normalizer.UnspecifiedEnvironment ? "" : key)}";
    }

    /// <summary>
    /// <see cref="ITelemetryScopes"/>: a scope of the platform tenant (the tenant is the host's, never a parameter), read through the workers' profile, tagged with the
    /// module's name (<c>log_comment = juice:&lt;module&gt;</c>). A module's SQL must carry a predicate this scope made and the limit placeholder
    /// (<see cref="TemplateTelemetry"/>, which also refuses comments and an OR outside parentheses).
    /// </summary>
    internal sealed partial class TelemetryScopes(PlatformDbContext db, PlatformTenantCache tenant, ClickHouseTelemetrySource clickHouse, SignalPacks packs,
        Microsoft.Extensions.Options.IOptions<PlatformOptions> platform, string module) : ITelemetryScopes
    {
        internal const int MaxRows = 100_000;
        internal static readonly TimeSpan MaxWindow = TimeSpan.FromDays(7);

        /// <summary>The caller a module's interactive read is tagged with: an API caller (<see cref="ClickHouseTelemetrySource.IsApi"/>) named by the module, a fixed set.</summary>
        internal static string InteractiveCaller(string module) => $"api:/modules/{module}";

        public async Task<TelemetryScope?> ServiceAsync(Guid serviceId, string? environment, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken ct)
        {
            var scope = Begin(environment, from, to, limit);
            var tenantId = await tenant.GetAsync(db, ct);
            var service = await db.Services.AsNoTracking().SingleOrDefaultAsync(s => s.TenantId == tenantId && s.Id == serviceId, ct);
            if (service is null)
            {
                return null;
            }
            scope.Conditions.Add(scope.ServiceCondition(service));
            return new Scoped(scope, clickHouse, packs.Juice, module);
        }

        public Task<TelemetryScope> EnvironmentAsync(string? environment, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken ct)
            => Task.FromResult<TelemetryScope>(new Scoped(Begin(environment, from, to, limit), clickHouse, packs.Juice, module));

        private QueryScope Begin(string? environment, DateTimeOffset from, DateTimeOffset to, int limit)
        {
            if (to <= from || to - from > MaxWindow)
            {
                throw new ArgumentException($"The window is a non-empty span of at most {MaxWindow.TotalDays:0} days.", nameof(to));
            }
            if (limit is < 1 or > MaxRows)
            {
                throw new ArgumentException($"The row limit is 1 to {MaxRows:N0}.", nameof(limit));
            }
            var scope = new QueryScope(new TelemetryWindow(platform.Value.TenantKey, from, to, limit));
            if (environment is { Length: > 0 })
            {
                var key = environment.Trim().ToLowerInvariant();
                if (key.Length > 128)
                {
                    throw new ArgumentException("environment is at most 128 characters.", nameof(environment));
                }
                scope.Conditions.Add(scope.EnvironmentCondition(key));
            }
            return scope;
        }

        [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]{0,30}(\([0-9, ]{1,12}\))?\z", RegexOptions.CultureInvariant)]
        private static partial Regex TypeRule();

        private sealed partial class Scoped(QueryScope scope, ClickHouseTelemetrySource clickHouse, bool juice, string module) : TelemetryScope
        {
            private readonly HashSet<string> _issued = new(StringComparer.Ordinal);

            public override bool JuiceSignalPack => juice;

            public override string Where(string timeColumn)
            {
                if (timeColumn is null || !ColumnRule().IsMatch(timeColumn))
                {
                    throw new ArgumentException("A time column is a column name such as Timestamp or TimeUnix.", nameof(timeColumn));
                }
                var text = scope.Where(timeColumn);
                _issued.Add(text);
                return text;
            }

            public override string Param(string type, object value)
            {
                if (type is null || !TypeRule().IsMatch(type))
                {
                    throw new ArgumentException("A parameter type is a ClickHouse type such as String, UInt32 or DateTime64(9).", nameof(type));
                }
                ArgumentNullException.ThrowIfNull(value);
                return scope.Add(type, value);
            }

            public override Task<IReadOnlyList<T>> QueryAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken ct)
            {
                Check(sql, map);
                PlatformCaller.Set(module, PlatformCaller.Stopping ?? default);
                // The same checks a template's query gets: the tenant, window and limit placeholders in the code, no comments, no OR outside parentheses.
                return new TemplateTelemetry(clickHouse, scope.Window).QueryAsync(sql, scope.Parameters, map, ct);
            }

            public override async Task<IReadOnlyList<T>> QueryInteractiveAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken ct)
            {
                Check(sql, map);
                // Named in this call's own flow (an async method's change doesn't reach its caller), as the core names an endpoint: an API caller takes a slot and the API's limits.
                PlatformCaller.Set(InteractiveCaller(module), ct);
                try
                {
                    return await new TemplateTelemetry(clickHouse, scope.Window).QueryAsync(sql, scope.Parameters, map, ct);
                }
                catch (TelemetryBusyException e)
                {
                    throw new ScopedQueryBusyException(e.Message, e, TelemetryStoreExceptionHandler.BusyRetrySeconds);
                }
            }

            private void Check<T>(string sql, Func<DbDataReader, T> map)
            {
                ArgumentNullException.ThrowIfNull(sql);
                ArgumentNullException.ThrowIfNull(map);
                // The text this scope made, whole: a hand-written tenant or window predicate is the module's to get wrong, so it isn't taken.
                if (!_issued.Any(w => sql.Contains(w, StringComparison.Ordinal)))
                {
                    throw new ArgumentException("A scope's query must contain the predicate its Where() made, as it was made.", nameof(sql));
                }
            }

            [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant)]
            private static partial Regex ColumnRule();
        }
    }
}
