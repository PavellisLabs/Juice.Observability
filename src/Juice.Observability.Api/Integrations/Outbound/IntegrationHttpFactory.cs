using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Integrations.Outbound
{
    /// <summary>
    /// Builds the outbound client of one run or validation. The client doesn't keep a snapshot of the destination list: it reads the instance's list as it is
    /// now for every call, so a host an admin removes is refused on the plugin's next call, however long the run or validation that holds the client lives
    /// (a validation that timed out may still be running). A row that is gone reads as an empty list.
    /// </summary>
    internal sealed class IntegrationHttpFactory(IOptions<IntegrationsHttpOptions> options, IntegrationHttpMetrics metrics, ILoggerFactory loggers, IServiceScopeFactory scopes) : IIntegrationHttpFactory
    {
        public IIntegrationHttpClient Create(IntegrationInstance instance, IntegrationDescriptor descriptor, IIntegrationSecrets secrets)
        {
            var id = instance.Id;
            async ValueTask<IReadOnlyList<IntegrationDestination>> Current(CancellationToken ct)
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
                var json = await db.Instances.AsNoTracking().Where(i => i.Id == id).Select(i => i.Destinations).SingleOrDefaultAsync(ct);
                return IntegrationDestinations.Parse(json);
            }
            return new IntegrationHttpClient(id, instance.PluginKey, Current, descriptor.Secrets.Select(s => s.Name).ToHashSet(StringComparer.Ordinal), secrets, options.Value, metrics,
                loggers.CreateLogger($"Juice.Integration.{instance.PluginKey}"));
        }
    }
}
