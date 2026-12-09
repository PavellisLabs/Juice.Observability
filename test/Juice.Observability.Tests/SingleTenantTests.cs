using System.Net;
using System.Text.RegularExpressions;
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

        /// <summary>
        /// A problem's title, detail and field messages reach a page as they are: none says "tenant". Read from the source, so an endpoint added later is
        /// held to it too (the 403s above are the ones a test can reach without data). Scanned: each Problem( / Invalid( call, and the text built
        /// before one: errors.Add(…) / errors[…] = …, reasons.Add(…) (a preview's reasons), and yield return (a validator such as RuleDefinition.Validate).
        /// Not scanned: text a helper returns from elsewhere; the journey (e2e/single-tenant.mjs) reads the pages for that.
        /// </summary>
        [Fact]
        public void No_problem_text_names_a_tenant()
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "Juice.Observability.slnx"))) root = root.Parent;
            Assert.NotNull(root);
            var calls = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
                .SelectMany(file => Regex.Matches(File.ReadAllText(file),
                    @"(Problem|Invalid)\([^;]*;|\b(errors|reasons)\s*(\.Add\(|\[[^\]]*\]\s*=)[^;]*;|\byield return\b[^;]*;").Select(call => (file, call.Value)))
                .ToList();
            Assert.True(calls.Count(c => c.Value.StartsWith("errors", StringComparison.Ordinal)) > 20 && calls.Count(c => c.Value.StartsWith("yield", StringComparison.Ordinal)) > 20,
                "too few errors / yield return lines found: the scan is looking in the wrong place");
            Assert.True(calls.Count > 50, $"only {calls.Count} Problem( or Invalid( calls found: the scan is looking in the wrong place");
            Assert.Empty(calls
                .Where(c => Regex.Matches(c.Value, "\"[^\"]*\"").Any(literal => literal.Value.Contains("tenant", StringComparison.OrdinalIgnoreCase)))
                .Select(c => $"{Path.GetFileName(c.file)}: {c.Value.ReplaceLineEndings(" ")}"));
        }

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
