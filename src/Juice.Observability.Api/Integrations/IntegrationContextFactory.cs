using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>Builds what a validation or run hands the plugin. The tenant is the instance's, and the secrets resolve only when the plugin asks.</summary>
    internal static class IntegrationContextFactory
    {
        public static IntegrationRunContext Create(IntegrationInstance instance, IServiceProvider services, RunCheckpoints checkpoints)
        {
            var registry = services.GetRequiredService<IIntegrationPluginRegistry>();
            var options = services.GetRequiredService<IOptions<IntegrationsOptions>>().Value;
            var known = registry.TryGet(instance.PluginKey, out var descriptor);
            var declared = known
                ? descriptor!.Secrets.Select(s => s.Name).ToHashSet(StringComparer.Ordinal)
                : [];
            var references = JsonSerializer.Deserialize<Dictionary<string, string>>(instance.SecretRefs) ?? [];
            var secrets = new InstanceSecrets(references, declared, options);
            var logger = new ScrubbingLogger(services.GetRequiredService<ILoggerFactory>().CreateLogger($"Juice.Integration.{instance.PluginKey}"), () => secrets.Values);
            // The client and the telemetry are the run's own: tracked in the scope, so they are closed when the runner disposes them, or at the scope's end.
            // RunResources disposes in reverse: the telemetry is tracked first so the outbound client is closed first (a flush can take seconds, and
            // the plugin must not keep calling listed hosts meanwhile).
            var resources = services.GetRequiredService<RunResources>();
            var telemetry = resources.Track(services.GetRequiredService<IIntegrationTelemetryFactory>().Create(instance, secrets));
            var http = resources.Track(services.GetRequiredService<IIntegrationHttpFactory>().Create(instance, descriptor ?? Unknown(instance.PluginKey), secrets));
            return new IntegrationRunContext(instance.Id, instance.TenantId, instance.PluginKey, Parse(instance.Config), instance.ConfigVersion, Parse(instance.Scope),
                secrets, checkpoints, services.GetRequiredService<TimeProvider>(), logger, http, telemetry);
        }

        /// <summary>A plugin that is no longer installed: it declares nothing, so nothing is allowed for it.</summary>
        private static IntegrationDescriptor Unknown(string key) => new(key, key, "0", new HashSet<IntegrationCapability>(), new IntegrationConfigSchema(0, []),
            new IntegrationConfigSchema(0, []), [], [], TimeSpan.Zero, TimeSpan.Zero);

        /// <summary>The secret values this context handed out so far: what its plugin's text is scrubbed of.</summary>
        public static IReadOnlyCollection<string> ResolvedValues(IntegrationRunContext context) => (context.Secrets as InstanceSecrets)?.Values ?? [];

        private static JsonElement Parse(string json)
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
    }

    /// <summary>A logger that removes the secret values resolved so far from messages, exceptions and scopes before they reach the real one.</summary>
    internal sealed class ScrubbingLogger(ILogger inner, Func<IReadOnlyCollection<string>> values) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            => inner.BeginScope(IntegrationScrubber.Scrub(state.ToString(), values()) ?? "");

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!inner.IsEnabled(logLevel))
            {
                return;
            }
            var secrets = values();
            var message = IntegrationScrubber.Scrub(formatter(state, exception), secrets) ?? "";
            // The exception is text too: its message and stack can carry a value.
            var detail = exception is null ? null : IntegrationScrubber.Scrub(exception.ToString(), secrets);
            inner.Log(logLevel, eventId, message + (detail is null ? "" : Environment.NewLine + detail), null, static (text, _) => text);
        }
    }
}
