using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// W-60 keeps the deployment's fixed tenant stored as it is: an existing deployment starts on its data unchanged, and replicas starting
    /// together leave one tenant row.
    /// </summary>
    public sealed class SingleTenantUpgradeTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Theory]
        [InlineData(true)]    // an existing deployment: its tenant row is kept, not renamed or recreated
        [InlineData(false)]   // a first start: the two race to create it
        public async Task Two_replicas_starting_together_leave_one_tenant_row(bool existing)
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync(provisionTenant: existing);
            var before = await TenantsAsync(database);

            await using var first = new ApiTests.ApiFactory(database);
            await using var second = new ApiTests.ApiFactory(database);
            await Task.WhenAll(Task.Run(() => first.CreateClient().Dispose(), Ct), Task.Run(() => second.CreateClient().Dispose(), Ct));

            var after = Assert.Single(await TenantsAsync(database));
            Assert.Equal(LocalStack.TenantKey, after.Key);
            if (existing)
            {
                Assert.Equal(Assert.Single(before), after);
            }
        }

        private static async Task<List<(Guid Id, string Key, string DisplayName)>> TenantsAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            return (await db.Tenants.AsNoTracking().ToListAsync(Ct)).Select(t => (t.Id, t.Key, t.DisplayName)).ToList();
        }
    }
}
