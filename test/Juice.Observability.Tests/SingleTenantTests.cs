using System.Net;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// A local deployment shows no tenant (W-60): the refusals a user can see say "Not authorized", while both tenant checks stay as they were.
    /// </summary>
    public sealed class SingleTenantTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Theory]
        [InlineData("foreign", HttpStatusCode.Forbidden)]
        [InlineData("uppercase", HttpStatusCode.Forbidden)]
        [InlineData("empty", HttpStatusCode.Forbidden)]
        [InlineData("none", HttpStatusCode.Forbidden)]
        [InlineData("this", HttpStatusCode.OK)]
        public async Task Forbidden_titles_say_not_authorized_and_the_checks_are_unchanged(string claim, HttpStatusCode expected)
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, services: InboxHostTests.SignInByHeader);
            using var client = factory.CreateClient();
            Guid tenantId;
            await using (var db = database.Context())
            {
                tenantId = (await db.Tenants.AsNoTracking().SingleAsync(Ct)).Id;
            }
            var tenant = claim switch
            {
                "foreign" => $";platform_tenant={Guid.CreateVersion7()}",
                "uppercase" => $";platform_tenant={LocalStack.TenantKey.ToUpperInvariant()}",
                "empty" => ";platform_tenant=",
                "this" => $";platform_tenant={LocalStack.TenantKey}",
                _ => "",
            };

            // ThisDeploymentAsync, then TenantScope.AuthorizeAsync.
            foreach (var path in new[] { "/api/v1/platform/status", $"/api/v1/tenants/{tenantId}/resources" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Add("X-Test-Claims", $"sub=s-1;preferred_username=erin;roles=operator{tenant}");
                using var response = await client.SendAsync(request, Ct);
                Assert.Equal(expected, response.StatusCode);
                if (expected == HttpStatusCode.Forbidden)
                {
                    var problem = await ApiTests.ProblemAsync(response);
                    Assert.Equal("Not authorized", problem.GetProperty("title").GetString());
                    Assert.DoesNotContain("tenant", problem.GetRawText(), StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }
}
