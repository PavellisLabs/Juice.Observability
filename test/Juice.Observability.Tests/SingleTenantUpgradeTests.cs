using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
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

        [Fact]
        public async Task Two_replicas_start_on_an_existing_tenant_row_unchanged()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync(provisionTenant: true);
            var before = Assert.Single(await TenantsAsync(database));

            await using var first = new ApiTests.ApiFactory(database);
            await using var second = new ApiTests.ApiFactory(database);
            await Task.WhenAll(Task.Run(() => first.CreateClient().Dispose(), Ct), Task.Run(() => second.CreateClient().Dispose(), Ct));

            Assert.Equal(before, Assert.Single(await TenantsAsync(database)));
        }

        /// <summary>Another replica creates the tenant between this one's read and its own insert: this one starts on that row.</summary>
        [Fact]
        public async Task A_replica_that_loses_the_race_to_create_the_tenant_starts_on_the_winners_row()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync(provisionTenant: false);
            var winner = new WinnerInsertsFirst(database);

            await using var factory = new ApiTests.ApiFactory(database, services: s => s.ConfigureDbContext<PlatformDbContext>(o => o.AddInterceptors(winner)));
            factory.CreateClient().Dispose();

            var row = Assert.Single(await TenantsAsync(database));
            Assert.Equal((winner.Id, LocalStack.TenantKey), ((Guid?)row.Id, row.Key));
        }

        private sealed class WinnerInsertsFirst(ScratchDatabase database) : SaveChangesInterceptor
        {
            public Guid? Id { get; private set; }

            public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
            {
                if (Id is null && eventData.Context!.ChangeTracker.Entries<PlatformTenant>().Any(e => e.State == EntityState.Added))
                {
                    await using var db = database.Context();
                    var tenant = new PlatformTenant { Key = LocalStack.TenantKey, DisplayName = "winner" };
                    db.Tenants.Add(tenant);
                    await db.SaveChangesAsync(cancellationToken);
                    Id = tenant.Id;
                }
                return result;
            }
        }

        private static async Task<List<(Guid Id, string Key, string DisplayName)>> TenantsAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            return (await db.Tenants.AsNoTracking().ToListAsync(Ct)).Select(t => (t.Id, t.Key, t.DisplayName)).ToList();
        }
    }
}
