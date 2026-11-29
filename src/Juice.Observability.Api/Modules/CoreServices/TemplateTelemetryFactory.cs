using System.Data.Common;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Modules.CoreServices
{
    /// <summary>
    /// <see cref="ITemplateTelemetryFactory"/>: the telemetry a module reads through is the one templates get (<see cref="TemplateTelemetry"/>, W-23): the platform
    /// tenant's window, the workers' profile and only SQL that carries the tenant, window and limit placeholders. The module chooses the window and
    /// nothing else of it; its queries carry <c>log_comment = juice:&lt;module&gt;</c> (<c>module</c> null keeps the caller the platform named for the flow).
    /// </summary>
    internal sealed class TemplateTelemetryFactory(ClickHouseTelemetrySource clickHouse, IOptions<PlatformOptions> platform, string? module) : ITemplateTelemetryFactory
    {
        internal const int MaxRows = 100_000;
        internal static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);

        public ITemplateTelemetry Create(TemplateWindow window)
        {
            ArgumentNullException.ThrowIfNull(window);
            if (window.To <= window.From || window.To - window.From > MaxWindow)
            {
                throw new ArgumentException($"The window is a non-empty span of at most {MaxWindow.TotalDays:0} days.", nameof(window));
            }
            if (window.RowLimit is < 1 or > MaxRows)
            {
                throw new ArgumentException($"The row limit is 1 to {MaxRows:N0}.", nameof(window));
            }
            return new Tagged(new TemplateTelemetry(clickHouse, new TelemetryWindow(platform.Value.TenantKey, window.From, window.To, window.RowLimit)), module);
        }

        /// <summary>Names the caller (the query log's and the platform metrics' tag) for the call, in its own flow: the caller's isn't changed.</summary>
        private sealed class Tagged(TemplateTelemetry inner, string? module) : ITemplateTelemetry
        {
            public async Task<IReadOnlyList<T>> QueryAsync<T>(string sql, IReadOnlyDictionary<string, object> parameters, Func<DbDataReader, T> map, CancellationToken ct)
            {
                var ambient = PlatformCaller.Current;
                PlatformCaller.Set(module ?? (ambient == "other" ? "module" : ambient), PlatformCaller.Stopping ?? default);
                return await inner.QueryAsync(sql, parameters, map, ct);
            }
        }
    }
}
