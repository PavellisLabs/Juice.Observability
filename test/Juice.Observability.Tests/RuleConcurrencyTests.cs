using System.Data.Common;
using System.Net;
using Juice.MediatR;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using ApiFactory = Juice.Observability.Tests.ApiTests.ApiFactory;

namespace Juice.Observability.Tests
{
    /// <summary>Issue #193: <c>If-Match</c> is checked again under the rule's row lock, so two changes that both passed the endpoint's check can't both save.</summary>
    public class RuleConcurrencyTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        /// <summary>Holds each request before the rule's row lock until two have come: both read the rule and passed the endpoint's check first.</summary>
        private sealed class BothBeforeTheLock : DbCommandInterceptor
        {
            private int _arrived;
            private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int Arrived => Volatile.Read(ref _arrived);

            public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
                InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            {
                if (command.CommandText.Contains("FROM rules", StringComparison.Ordinal) && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref _arrived) == 2) _both.SetResult();
                    await _both.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }
                return result;
            }
        }

        private static async Task<(HttpStatusCode[] Codes, string[] Etags, string Stored, int Updates)> RaceAsync(bool ifMatch, double first = 0.1, double second = 0.2)
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var barrier = new BothBeforeTheLock();
            await using var factory = new ApiFactory(database, services: s => s.ConfigureDbContext<PlatformDbContext>(o => o.AddInterceptors(barrier)));
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var rules = $"/api/v1/tenants/{tenant}/rules";
            var etag = (await Caller.JsonAsync(await admin.PostAsync(rules,
                new { key = "orders-errors", name = "Orders errors", template = "ErrorRate", service = "shop/orders", threshold = 0.05 }))).GetProperty("etag").GetString()!;

            var responses = await Task.WhenAll(new[] { first, second }.Select(t =>
                admin.PutAsync($"{rules}/orders-errors", new { name = "Orders errors", template = "ErrorRate", service = "shop/orders", threshold = t }, ifMatch ? etag : null)));

            Assert.Equal(2, barrier.Arrived);
            var etags = new List<string>();
            foreach (var response in responses.Where(r => r.StatusCode == HttpStatusCode.OK))
            {
                etags.Add((await Caller.JsonAsync(response)).GetProperty("etag").GetString()!);
            }
            await using var db = database.Context();
            return (responses.Select(r => r.StatusCode).Order().ToArray(), [.. etags], (await db.Rules.AsNoTracking().SingleAsync(r => r.Key == "orders-errors", Ct)).DefinitionHash,
                await db.ChangeEvents.CountAsync(c => c.Summary == "Rule orders-errors: update", Ct));
        }

        [Fact]
        public async Task Two_changes_with_the_same_etag_give_one_200_and_one_412_Async()
        {
            var (codes, etags, stored, _) = await RaceAsync(ifMatch: true);

            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.PreconditionFailed], codes);
            Assert.Equal(etags.Single(), stored);
        }

        [Fact]
        public async Task Two_changes_without_if_match_both_save_one_after_the_other_Async()
        {
            var (codes, etags, stored, updates) = await RaceAsync(ifMatch: false);

            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], codes);
            Assert.Contains(stored, etags);
            Assert.Equal(2, updates);
        }

        [Fact]
        public async Task The_second_of_two_identical_changes_changes_nothing_Async()
        {
            var (codes, etags, stored, updates) = await RaceAsync(ifMatch: false, first: 0.1, second: 0.1);

            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], codes);
            Assert.Equal([stored, stored], etags);
            Assert.Equal(1, updates);
        }

        [Fact]
        public async Task A_failed_change_leaves_no_transaction_for_the_next_command_in_its_scope_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var changed = new Rules.RuleDefinition { Key = "orders-errors", Name = "Orders errors", Template = RuleTemplate.ErrorRate, Service = "shop/orders", Threshold = 0.2 };
            Guid tenant, id;
            await using (var db = database.Context())
            {
                tenant = (await db.Tenants.SingleAsync(Ct)).Id;
                var rule = new Rule
                {
                    TenantId = tenant, Key = changed.Key, Name = changed.Name, Template = changed.Template, Definition = changed.ToJson(), DefinitionHash = "old", ManagedBy = ManagedBy.Api,
                };
                db.Rules.Add(rule);
                await db.SaveChangesAsync(Ct);
                id = rule.Id;
            }
            await using var services = PlatformServices.Build(database);
            using var context = PlatformMessageContext.Begin("test");
            await using var scope = services.CreateAsyncScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

            // The handler begins its transaction, then fails: there is no such rule.
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await mediator.Send(new ChangeRule(tenant, Guid.CreateVersion7(), changed, null, "alice", null), Ct));
            Assert.NotNull((await mediator.Send(new ChangeRule(tenant, id, changed, null, "alice", null), Ct)).Rule);

            await using var check = database.Context();
            Assert.Equal(changed.Hash(), (await check.Rules.AsNoTracking().SingleAsync(r => r.Id == id, Ct)).DefinitionHash);
        }
    }
}
