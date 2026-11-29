using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>
    /// Makes the outbound client of one run or validation (I3, decision 5). The destination list is read again for every call (not snapshotted), so a
    /// change is effective on the plugin's next call; it also bumps the instance's version, so the run in flight is dropped. The run is bounded by <c>RunTimeout</c>. The result is
    /// <see cref="IAsyncDisposable"/>; the runner disposes it when the plugin call returns, after which every call is <c>Closed</c>. Replaced by the outbound
    /// composition (<c>Outbound/IntegrationOutboundComposition</c>); until then the default refuses every call.
    /// </summary>
    internal interface IIntegrationHttpFactory
    {
        IIntegrationHttpClient Create(IntegrationInstance instance, IntegrationDescriptor descriptor, IIntegrationSecrets secrets);
    }

    /// <summary>
    /// Makes the telemetry of one run or validation (I3, decision 3). The result is <see cref="IAsyncDisposable"/>: disposing flushes it (bounded) and ends it.
    /// Replaced by the ingest composition (<c>Ingest/IntegrationIngestComposition</c>); until then the default is disabled.
    /// </summary>
    internal interface IIntegrationTelemetryFactory
    {
        IIntegrationTelemetry Create(IntegrationInstance instance, IIntegrationSecrets secrets);
    }

    /// <summary>The default client: nothing is listed, so every call is refused with <see cref="IntegrationEgressRefusal.NotListed"/>.</summary>
    internal sealed class RefusingHttpClient : IIntegrationHttpClient, IAsyncDisposable
    {
        public Task<IntegrationHttpResponse> SendAsync(IntegrationHttpRequest request, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(request);
            var uri = request.Uri;
            throw new IntegrationEgressException(IntegrationEgressRefusal.NotListed, uri is { IsAbsoluteUri: true } ? $"{uri.IdnHost}:{uri.Port}" : "unlisted");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The default telemetry: <see cref="Enabled"/> is false and the source has no listener, so spans started on it record nothing.</summary>
    internal sealed class DisabledTelemetry : IIntegrationTelemetry, IAsyncDisposable
    {
        public bool Enabled => false;

        public ActivitySource Executions { get; } = new($"Juice.Integration.disabled.{Guid.NewGuid():N}");

        public ValueTask DisposeAsync()
        {
            Executions.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class DefaultIntegrationHttpFactory : IIntegrationHttpFactory
    {
        public IIntegrationHttpClient Create(IntegrationInstance instance, IntegrationDescriptor descriptor, IIntegrationSecrets secrets) => new RefusingHttpClient();
    }

    internal sealed class DefaultIntegrationTelemetryFactory : IIntegrationTelemetryFactory
    {
        public IIntegrationTelemetry Create(IntegrationInstance instance, IIntegrationSecrets secrets) => new DisabledTelemetry();
    }

    /// <summary>
    /// What one scope's run objects (the client and the telemetry) need disposed. The runner disposes it when the plugin call returns; the scope's end is the
    /// backstop (a validation, or a path that never reached the runner's dispose). Disposing twice is harmless.
    /// </summary>
    internal sealed class RunResources : IAsyncDisposable
    {
        private readonly List<object> _items = [];
        private readonly object _gate = new();

        public T Track<T>(T item) where T : notnull
        {
            lock (_gate)
            {
                _items.Add(item);
            }
            return item;
        }

        public async ValueTask DisposeAsync()
        {
            object[] items;
            lock (_gate)
            {
                items = [.. _items];
                _items.Clear();
            }
            // In reverse, and one failure never stops the others: a flush that fails must not leave the client open.
            for (var i = items.Length - 1; i >= 0; i--)
            {
                try
                {
                    if (items[i] is IAsyncDisposable async)
                    {
                        await async.DisposeAsync();
                    }
                    else if (items[i] is IDisposable sync)
                    {
                        sync.Dispose();
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                }
            }
        }
    }

    internal static class IntegrationRunServices
    {
        /// <summary>
        /// A call the host stopped waiting for: its token is cancelled and its run objects closed now, and <paramref name="releaseLater"/> hands the rest (the scope)
        /// to the end of the call. A callback the plugin registered on its token may throw when it is cancelled (an <see cref="AggregateException"/> from
        /// <c>Cancel</c>): that is no failure of the host's, and the run objects are closed and the rest released all the same.
        /// </summary>
        public static async Task AbandonAsync(CancellationTokenSource token, RunResources resources, Action releaseLater)
        {
            try
            {
                token.Cancel();
            }
            catch (Exception e) when (e is AggregateException or ObjectDisposedException)
            {
            }
            finally
            {
                try
                {
                    await resources.DisposeAsync();
                }
                finally
                {
                    releaseLater();
                }
            }
        }

        /// <summary>
        /// The defaults, registered after the outbound and ingest compositions: those register their factories with <c>AddSingleton</c> (the last registration wins),
        /// and these only fill what they left unset.
        /// </summary>
        public static void AddDefaults(IModuleServicesBuilder module)
        {
            module.Services.TryAddSingleton<IIntegrationHttpFactory, DefaultIntegrationHttpFactory>();
            module.Services.TryAddSingleton<IIntegrationTelemetryFactory, DefaultIntegrationTelemetryFactory>();
            module.Services.TryAddScoped<RunResources>();
        }
    }
}
