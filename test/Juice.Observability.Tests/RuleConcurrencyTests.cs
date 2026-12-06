using System.Net;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using ApiFactory = Juice.Observability.Tests.ApiTests.ApiFactory;

namespace Juice.Observability.Tests
{
    /// <summary>Issue #193: two changes with the same <c>If-Match</c> can't both succeed, even when both pass the check before either saves.</summary>
    public class RuleConcurrencyTests
    {
        [Fact]
        public void A_rule_saves_only_over_the_row_it_read()
        {
            var options = new DbContextOptionsBuilder<PlatformDbContext>();
            PlatformDbContext.Configure(options, "Host=localhost;Database=model_check");
            using var db = new PlatformDbContext(options.Options);

            var token = db.Model.FindEntityType(typeof(Rule))!.FindProperty("xmin");
            Assert.True(token is { IsConcurrencyToken: true }, "rules need xmin as their concurrency token");
        }

        [Fact]
        public async Task Two_changes_with_the_same_etag_give_one_200_and_one_412_Async()
        {
            LocalStack.RequireAvailable();
            var ct = TestContext.Current.CancellationToken;
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var rules = $"/api/v1/tenants/{tenant}/rules";
            var etag = (await Caller.JsonAsync(await admin.PostAsync(rules,
                new { key = "orders-errors", name = "Orders errors", template = "ErrorRate", service = "shop/orders", threshold = 0.05 }))).GetProperty("etag").GetString()!;

            // A race isn't certain in one round; without the token, some round saves both.
            for (var round = 1; round <= 5; round++)
            {
                var thresholds = new[] { 0.1 + round / 100.0, 0.5 + round / 100.0 };
                var responses = await Task.WhenAll(thresholds.Select(t =>
                    admin.PutAsync($"{rules}/orders-errors", new { name = "Orders errors", template = "ErrorRate", service = "shop/orders", threshold = t }, etag)));

                Assert.Equal([HttpStatusCode.OK, HttpStatusCode.PreconditionFailed], responses.Select(r => r.StatusCode).Order());
                var winner = await Caller.JsonAsync(responses.Single(r => r.StatusCode == HttpStatusCode.OK));
                etag = winner.GetProperty("etag").GetString()!;
                await using var db = database.Context();
                var stored = await db.Rules.AsNoTracking().SingleAsync(r => r.Key == "orders-errors", ct);
                Assert.Equal((etag, winner.GetProperty("definition").GetProperty("threshold").GetDouble()),
                    (stored.DefinitionHash, Rules.RuleDefinition.FromJson(stored.Definition).Threshold));
            }
        }
    }
}
