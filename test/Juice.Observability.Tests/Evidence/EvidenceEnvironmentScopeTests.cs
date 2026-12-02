using System.Collections.Concurrent;
using System.Net;
using Juice.Observability.Api;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Tests.EvidenceContributors
{
    /// <summary>A Resource-target contributor that records what the context carried.</summary>
    public sealed class ResourceRecorder : IEvidenceContributor
    {
        public static readonly ConcurrentQueue<EvidenceContext> Seen = new();

        public string Key => "evidence-scope.resource";

        public EvidenceTarget Target => EvidenceTarget.Resource;

        public string? Policy => null;

        public Task<EvidenceSection?> ContributeAsync(EvidenceContext context, CancellationToken ct)
        {
            Seen.Enqueue(context);
            return Task.FromResult<EvidenceSection?>(new EvidenceSection("Resource", [new EvidenceItem("env", context.EnvironmentId?.ToString() ?? "none")]));
        }
    }

    public sealed class EvidenceScopeModule : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("evidence-scope", "Evidence scope", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddEvidenceContributor<ResourceRecorder>();
    }

    /// <summary>W-36: the environment of an evidence request is checked against the route tenant for every target; a contributor never sees one the core didn't read.</summary>
    [Trait("Milestone", "C2-M3")]
    public sealed class EvidenceEnvironmentScopeTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static async Task<string> Problem(HttpResponseMessage response)
        {
            using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            return document.RootElement.GetProperty("title").GetString() + "|" + document.RootElement.GetProperty("detail").GetString();
        }

        [Fact]
        public async Task Foreign_environment_for_a_non_service_resource_is_a_404_and_never_reaches_the_contributor()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            ResourceRecorder.Seen.Clear();
            await using var host = await ModuleTestHost.StartAsync(b => b.AddObservabilityModule<EvidenceScopeModule>(), database, hostedServices: true);
            Guid tenant, own, foreign, resource;
            await using (var db = database.Context())
            {
                var now = DateTimeOffset.UtcNow;
                tenant = (await db.Tenants.SingleAsync(Ct)).Id;
                var other = new PlatformTenant { Key = $"other-{Guid.NewGuid():N}", DisplayName = "Other" };
                var mine = new DeploymentEnvironment { TenantId = tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
                var theirs = new DeploymentEnvironment { TenantId = other.Id, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
                var web = new Resource { TenantId = tenant, Type = ResourceType.Host, Key = "web-1", DisplayName = "web-1", FirstSeen = now, LastSeen = now };
                db.AddRange(other, mine, theirs, web);
                await db.SaveChangesAsync(Ct);
                (own, foreign, resource) = (mine.Id, theirs.Id, web.Id);
            }
            using var client = host.As("viewer");
            var path = $"/api/v1/tenants/{tenant}/resources/{resource}/evidence-sections";

            var refused = await client.GetAsync($"{path}?environmentId={foreign}", Ct);
            var unknown = await client.GetAsync($"{path}?environmentId={Guid.NewGuid()}", Ct);
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal(await Problem(unknown), await Problem(refused));
            Assert.Empty(ResourceRecorder.Seen);

            // The tenant's own environment, and none, still reach it.
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{path}?environmentId={own}", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path, Ct)).StatusCode);
            Assert.Equal([own, null], ResourceRecorder.Seen.Select(c => c.EnvironmentId));
        }
    }
}
