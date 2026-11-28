using System.Diagnostics.Metrics;
using System.Text.Json;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Integrations.Health;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.Integrations.Refs
{
    /// <summary>Seeds the core's tables, runs the sample plugin with a collection, and reads the module's rows back, for the I2 tests on the local stack.</summary>
    internal static class RefData
    {
        public static CancellationToken Ct => TestContext.Current.CancellationToken;

        public static async Task<Guid> ServiceAsync(this IntegrationHealthHost host, string ns, string name, Guid? tenant = null, bool retired = false)
        {
            await using var db = host.Platform();
            var now = DateTimeOffset.UtcNow;
            var service = new Service { TenantId = tenant ?? host.Host.TenantId, Namespace = ns, Name = name, FirstSeen = now, LastSeen = now, RetiredAt = retired ? now : null };
            db.Services.Add(service);
            await db.SaveChangesAsync(Ct);
            return service.Id;
        }

        public static async Task<Guid> ResourceAsync(this IntegrationHealthHost host, ResourceType type, string key, Guid? tenant = null)
        {
            await using var db = host.Platform();
            var now = DateTimeOffset.UtcNow;
            var resource = new Resource { TenantId = tenant ?? host.Host.TenantId, Type = type, Key = key, DisplayName = key, FirstSeen = now, LastSeen = now };
            db.Resources.Add(resource);
            await db.SaveChangesAsync(Ct);
            return resource.Id;
        }

        public static async Task<Guid> EnvironmentAsync(this IntegrationHealthHost host, string key)
        {
            await using var db = host.Platform();
            var now = DateTimeOffset.UtcNow;
            var environment = new DeploymentEnvironment { TenantId = host.Host.TenantId, Key = key, Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
            db.Environments.Add(environment);
            await db.SaveChangesAsync(Ct);
            return environment.Id;
        }

        public static async Task<Guid> OtherTenantAsync(this IntegrationHealthHost host)
        {
            await using var db = host.Platform();
            var tenant = new PlatformTenant { Key = Guid.NewGuid().ToString(), DisplayName = "other" };
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync(Ct);
            return tenant.Id;
        }

        /// <summary>Makes the plugin report what <paramref name="report"/> does in its next collection, runs the instance and waits for the run to end.</summary>
        public static async Task RunAsync(this IntegrationHealthHost host, Guid instance, Action<ICollectionSinks> report)
        {
            host.Control.OnCollect = (_, sinks, _) =>
            {
                report(sinks);
                return Task.CompletedTask;
            };
            await host.MakeDueAsync(instance);
            await host.PassAsync();
        }

        public static async Task<List<ExternalRef>> RefsAsync(this IntegrationHealthHost host, Guid instance)
        {
            await using var scope = host.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().ExternalRefs.AsNoTracking().Where(r => r.InstanceId == instance).OrderBy(r => r.ExternalId).ToListAsync(Ct);
        }

        public static async Task<List<EntityMapping>> MappingsAsync(this IntegrationHealthHost host)
        {
            await using var scope = host.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Mappings.AsNoTracking().OrderBy(m => m.FirstSeen).ThenBy(m => m.Id).ToListAsync(Ct);
        }

        public static async Task<List<RelationshipEvidence>> EdgesAsync(this IntegrationHealthHost host)
        {
            await using var scope = host.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Relationships.AsNoTracking().OrderBy(r => r.Id).ToListAsync(Ct);
        }

        /// <summary>Every core table a plugin must not change, serialized: two equal strings are two equal states.</summary>
        public static async Task<string> CoreSignatureAsync(this IntegrationHealthHost host)
        {
            await using var db = host.Platform();
            return JsonSerializer.Serialize(new object[]
            {
                await db.Services.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct),
                await db.Resources.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct),
                await db.Dependencies.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct),
                await db.Instances.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct),
                await db.Environments.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct),
                await db.Applications.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct),
                await db.ServiceEnvironments.AsNoTracking().OrderBy(x => x.ServiceId).ThenBy(x => x.EnvironmentId).ToListAsync(Ct),
            });
        }

        public static async Task WaitUntilAsync(Func<Task<bool>> condition)
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (!await condition())
            {
                if (DateTime.UtcNow > until)
                {
                    throw new TimeoutException("Not seen in time");
                }
                await Task.Delay(25, Ct);
            }
        }

        public static MeterListener Listen(string name, List<(double Value, Dictionary<string, object?> Tags)> into)
        {
            var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Name == name)
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                },
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                lock (into)
                {
                    into.Add((value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
                }
            });
            listener.Start();
            return listener;
        }
    }
}
