using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Data;
using Juice.Observability.Tests.Integrations.Health;
using Juice.Observability.Tests.Integrations.Refs;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Tests.Integrations.Outbound
{
    /// <summary>The destinations API on the local stack (W-27): roles, tenancy, concurrency, audit and the version bump.</summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class OutboundApiTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static string Url(IntegrationHealthHost host, Guid id) => $"/api/v1/tenants/{host.Host.TenantId}/integrations/instances/{id}/destinations";

        private static object Body(params object[] destinations) => new { destinations };

        private static object Entry(string host, int? port = null, bool internalAddress = false, bool allowHttp = false) => new { host, port, @internal = internalAddress, allowHttp };

        private static async Task<(HttpResponseMessage Response, JsonElement Json)> SendAsync(HttpClient client, HttpMethod method, string url, object? body = null, string? ifMatch = null)
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }
            if (ifMatch is not null)
            {
                request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            }
            var response = await client.SendAsync(request, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            return (response, text.Length > 0 && text[0] is '{' or '[' ? JsonDocument.Parse(text).RootElement.Clone() : default);
        }

        private static async Task<string> EtagAsync(HttpClient client, string url)
        {
            using var response = await client.GetAsync(url, Ct);
            return response.Headers.ETag!.Tag;
        }

        [Fact]
        public async Task Destinations_put_audited_bumps_version()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var id = await host.AddAsync(IntegrationState.Enabled);
            using var admin = host.Host.As("admin");
            var url = Url(host, id);

            // A new instance has none, and says so.
            var (read, empty) = await SendAsync(admin, HttpMethod.Get, url);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            Assert.Empty(empty.GetProperty("destinations").EnumerateArray());
            var before = await host.GetAsync(id);

            var (put, saved) = await SendAsync(admin, HttpMethod.Put, url, Body(Entry("Api.Example.com"), Entry("10.1.2.3", 8080, true, true)), ifMatch: await EtagAsync(admin, url));
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.Equal(["api.example.com", "10.1.2.3"], saved.GetProperty("destinations").EnumerateArray().Select(d => d.GetProperty("host").GetString()));
            Assert.Equal(443, saved.GetProperty("destinations")[0].GetProperty("port").GetInt32());

            // The version a run depends on and the tag both moved; the instance stays Enabled and is due at once.
            var after = await host.GetAsync(id);
            Assert.Equal(before.Version + 1, after.Version);
            Assert.Equal(before.RowVersion + 1, after.RowVersion);
            Assert.Equal(IntegrationState.Enabled, after.State);
            Assert.True(after.NextRunAt <= DateTimeOffset.UtcNow);
            Assert.Equal($"\"{after.RowVersion}\"", put.Headers.ETag!.Tag);
            Assert.Equal(saved.GetProperty("etag").GetString(), put.Headers.ETag.Tag);

            // Audited with the old and the new lists.
            await using var platform = host.Platform();
            var audit = await platform.AuditRecords.AsNoTracking().SingleAsync(a => a.Operation == "integrations.destinations.update" && a.Outcome == AuditOutcome.Succeeded, Ct);
            Assert.Equal(id.ToString(), audit.TargetId);
            Assert.Equal("", audit.Metadata["old"]);
            Assert.Equal("api.example.com:443,10.1.2.3:8080(internal,http)", audit.Metadata["new"]);

            // The instance DTO carries them for a reader of the instance.
            var (_, instance) = await SendAsync(admin, HttpMethod.Get, $"/api/v1/tenants/{host.Host.TenantId}/integrations/instances/{id}");
            Assert.Equal(2, instance.GetProperty("destinations").GetArrayLength());

            // The same list again changes nothing: no bump, no second audit.
            var (same, _) = await SendAsync(admin, HttpMethod.Put, url, Body(Entry("api.example.com", 443), Entry("10.1.2.3", 8080, true, true)), ifMatch: await EtagAsync(admin, url));
            Assert.Equal(HttpStatusCode.OK, same.StatusCode);
            Assert.Equal(after.Version, (await host.GetAsync(id)).Version);
            Assert.Equal(1, await platform.AuditRecords.CountAsync(a => a.Operation == "integrations.destinations.update", Ct));

            // Emptying the list is a change too, and is how access is withdrawn.
            var (cleared, _) = await SendAsync(admin, HttpMethod.Put, url, Body(), ifMatch: await EtagAsync(admin, url));
            Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
            Assert.Equal("[]", (await host.GetAsync(id)).Destinations);
        }

        [Fact]
        public async Task Bad_entries_400_keyed_by_entry_and_field_and_nothing_saved()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var id = await host.AddAsync();
            using var admin = host.Host.As("admin");
            var url = Url(host, id);
            var (response, json) = await SendAsync(admin, HttpMethod.Put, url,
                Body(Entry("ok.example.com"), Entry("*.example.com"), Entry("127.0.0.1", 80, true), Entry("a.example.com", 80, false, true), Entry("b.example.com", 0)), ifMatch: await EtagAsync(admin, url));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var errors = json.GetProperty("errors");
            Assert.True(errors.TryGetProperty("destinations[1].host", out _));
            Assert.True(errors.TryGetProperty("destinations[2].host", out _));
            Assert.True(errors.TryGetProperty("destinations[3].allowHttp", out _));
            Assert.True(errors.TryGetProperty("destinations[4].port", out _));
            Assert.False(errors.TryGetProperty("destinations[0].host", out _));
            Assert.Equal("[]", (await host.GetAsync(id)).Destinations);
            // More than 20 entries.
            var many = Enumerable.Range(0, 21).Select(i => Entry($"h{i}.example.com")).ToArray();
            var (tooMany, big) = await SendAsync(admin, HttpMethod.Put, url, Body(many), ifMatch: await EtagAsync(admin, url));
            Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
            Assert.True(big.GetProperty("errors").TryGetProperty("destinations", out _));
            // A body with no list is not an empty list.
            var (missing, _) = await SendAsync(admin, HttpMethod.Put, url, new { }, ifMatch: await EtagAsync(admin, url));
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        }

        [Fact]
        public async Task Missing_if_match_428_stale_412()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var id = await host.AddAsync();
            using var admin = host.Host.As("admin");
            var url = Url(host, id);
            var etag = await EtagAsync(admin, url);

            Assert.Equal((HttpStatusCode)428, (await SendAsync(admin, HttpMethod.Put, url, Body(Entry("a.example.com")))).Response.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(admin, HttpMethod.Put, url, Body(Entry("a.example.com")), ifMatch: etag)).Response.StatusCode);
            // The tag moved: the old one is stale, and nothing is saved.
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await SendAsync(admin, HttpMethod.Put, url, Body(Entry("b.example.com")), ifMatch: etag)).Response.StatusCode);
            Assert.Contains("a.example.com", (await host.GetAsync(id)).Destinations);
            Assert.DoesNotContain("b.example.com", (await host.GetAsync(id)).Destinations);
            // Another admin write to the instance (a rename moves the tag too) makes a held tag stale.
            var held = await EtagAsync(admin, url);
            await host.UpdateAsync(id, i => i.RowVersion++);
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await SendAsync(admin, HttpMethod.Put, url, Body(Entry("c.example.com")), ifMatch: held)).Response.StatusCode);
        }

        [Fact]
        public async Task Non_admin_403_audited()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var id = await host.AddAsync();
            var url = Url(host, id);
            foreach (var role in new[] { "viewer", "operator" })
            {
                using var client = host.Host.As(role);
                // Anyone who can read the instance reads the list.
                Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, url)).Response.StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Put, url, Body(Entry("a.example.com")), ifMatch: "\"1\"")).Response.StatusCode);
            }
            Assert.Equal("[]", (await host.GetAsync(id)).Destinations);
            await using var platform = host.Platform();
            Assert.Equal(2, await platform.AuditRecords.CountAsync(a => a.Operation == "integrations.destinations.update" && a.Outcome == AuditOutcome.Denied, Ct));
        }

        [Fact]
        public async Task Non_deployment_tenant_403()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var other = await host.OtherTenantAsync();
            await using var platform = host.Platform();
            var key = (await platform.Tenants.AsNoTracking().SingleAsync(t => t.Id == other, Ct)).Key;
            var id = await host.AddAsync();
            using var client = host.Host.As("admin", key);
            var (response, _) = await SendAsync(client, HttpMethod.Put, $"/api/v1/tenants/{other}/integrations/instances/{id}/destinations", Body(Entry("a.example.com")), ifMatch: "\"1\"");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("[]", (await host.GetAsync(id)).Destinations);
            Assert.Equal(1, await platform.AuditRecords.CountAsync(a => a.Operation == "integrations.destinations.update" && a.Outcome == AuditOutcome.Denied && a.TenantId == other, Ct));
        }

        [Fact]
        public async Task Other_tenant_instance_404()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var other = await host.OtherTenantAsync();
            await using var platform = host.Platform();
            var key = (await platform.Tenants.AsNoTracking().SingleAsync(t => t.Id == other, Ct)).Key;
            var id = await host.AddAsync();
            // The other tenant's own admin, naming the deployment tenant's instance on its own route: not found, for a read and for a write.
            using var client = host.Host.As("admin", key);
            var route = $"/api/v1/tenants/{other}/integrations/instances/{id}/destinations";
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, route)).Response.StatusCode);
            // The write is refused earlier still (the deployment's own tenant only), so it can't even probe for the id.
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Put, route, Body(Entry("a.example.com")), ifMatch: "\"1\"")).Response.StatusCode);
            // An unknown id in the deployment tenant is a 404 for its admin.
            using var admin = host.Host.As("admin");
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(admin, HttpMethod.Put, Url(host, Guid.NewGuid()), Body(), ifMatch: "\"1\"")).Response.StatusCode);
        }
    }
}
