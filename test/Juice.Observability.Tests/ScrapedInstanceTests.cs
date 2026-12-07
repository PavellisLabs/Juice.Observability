using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.EntityFrameworkCore;
using static Juice.Observability.Tests.ApiTests;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// #253 (W-66): a scraped metrics endpoint is linked to the process on its host, in the same tenant, service and environment, so the process
    /// is listed once; with no such process the scrape is listed as a scrape target.
    /// </summary>
    public sealed class ScrapedInstanceTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow.AddMinutes(-4);

        private static ResourceObservation Process(string id, string host, int minute = 0)
            => new() { ServiceName = "hd", InstanceId = id, HostName = host, Environment = "production", FirstSeen = Start.AddMinutes(minute), LastSeen = Start.AddMinutes(minute), Records = 1 };

        private static ResourceObservation Scrape(string target, bool scraped = true)
            => new() { ServiceName = "hd", InstanceId = target, Environment = "production", Scraped = scraped, FirstSeen = Start, LastSeen = Start.AddMinutes(3), Records = 1 };

        private static async Task ApplyAsync(ScratchDatabase database, Guid tenant, params ResourceObservation[] observations)
        {
            await using var db = database.Context();
            await new Reconciler(db, new Normalizer([]), new DiscoveryOptions(), TimeProvider.System).ApplyAsync(tenant, observations, [], [], Ct);
        }

        private static async Task<Guid> TenantAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            return (await db.Tenants.SingleAsync(Ct)).Id;
        }

        private static async Task<Dictionary<string, ServiceInstance>> InstancesAsync(ScratchDatabase database, Guid tenant)
        {
            await using var db = database.Context();
            return await db.Instances.AsNoTracking().Where(i => i.TenantId == tenant).ToDictionaryAsync(i => i.InstanceKey, Ct);
        }

        [Fact]
        public async Task A_scrape_on_the_process_host_is_linked_and_the_process_is_listed_once_with_its_target_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);

            await ApplyAsync(database, tenant, Process("proc-1", "WEB-1"), Scrape("web-1:7290"));

            var instances = await InstancesAsync(database, tenant);
            Assert.True(instances["web-1:7290"].Scraped);
            Assert.Equal(instances["proc-1"].Id, instances["web-1:7290"].ProcessInstanceId);
            Assert.Null(instances["proc-1"].ProcessInstanceId);

            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var detail = await JsonAsync(await Get(client, $"/api/v1/tenants/{tenant}/resources/{instances["proc-1"].ServiceId}", await LocalStack.TokenAsync("victor")));
            var listed = Assert.Single(detail.GetProperty("instances").EnumerateArray());
            Assert.Equal(("proc-1", "web-1:7290", false), (listed.GetProperty("instanceKey").GetString(), listed.GetProperty("scrapeTarget").GetString(), listed.GetProperty("scraped").GetBoolean()));
        }

        [Fact]
        public async Task A_scrape_with_no_process_on_its_host_is_listed_as_a_scrape_target_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);

            await ApplyAsync(database, tenant, Process("proc-1", "web-1"), Scrape("172.16.200.221:7290"));

            var instances = await InstancesAsync(database, tenant);
            Assert.Null(instances["172.16.200.221:7290"].ProcessInstanceId);
            await using var factory = new ApiFactory(database);
            using var client = factory.CreateClient();
            var detail = await JsonAsync(await Get(client, $"/api/v1/tenants/{tenant}/resources/{instances["proc-1"].ServiceId}", await LocalStack.TokenAsync("victor")));
            var listed = detail.GetProperty("instances").EnumerateArray().ToDictionary(i => i.GetProperty("instanceKey").GetString()!, i => i.GetProperty("scraped").GetBoolean());
            Assert.Equal(new Dictionary<string, bool> { ["proc-1"] = false, ["172.16.200.221:7290"] = true }, listed);
        }

        [Fact]
        public async Task Two_hosts_behind_one_scrape_job_each_link_to_the_process_on_their_own_host_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);

            await ApplyAsync(database, tenant, Process("proc-1", "web-1"), Process("proc-2", "web-2"), Scrape("web-1:7290"), Scrape("web-2:7290"));

            var instances = await InstancesAsync(database, tenant);
            Assert.Equal(instances["proc-1"].Id, instances["web-1:7290"].ProcessInstanceId);
            Assert.Equal(instances["proc-2"].Id, instances["web-2:7290"].ProcessInstanceId);
        }

        [Fact]
        public async Task During_a_restarts_overlap_the_scrape_links_to_the_newest_process_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);

            await ApplyAsync(database, tenant, Process("old", "web-1", 0), Scrape("web-1:7290"));
            await ApplyAsync(database, tenant, Process("new", "web-1", 2), Scrape("web-1:7290"));

            var instances = await InstancesAsync(database, tenant);
            Assert.Equal(InstanceState.Active, instances["old"].State);
            Assert.Equal(instances["new"].Id, instances["web-1:7290"].ProcessInstanceId);
        }

        [Fact]
        public async Task A_process_on_the_same_host_in_another_tenant_is_never_linked_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);
            Guid other;
            await using (var db = database.Context())
            {
                var t = new PlatformTenant { Key = "other-site", DisplayName = "Other site" };
                db.Tenants.Add(t);
                await db.SaveChangesAsync(Ct);
                other = t.Id;
            }

            await ApplyAsync(database, other, Process("proc-1", "web-1"));
            await ApplyAsync(database, tenant, Scrape("web-1:7290"));

            Assert.Null((await InstancesAsync(database, tenant))["web-1:7290"].ProcessInstanceId);
        }

        [Fact]
        public async Task A_scrape_recorded_before_the_upgrade_is_kept_then_marked_and_linked_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);

            // Before the upgrade the Collector had no marker: the scrape is an instance like any other.
            await ApplyAsync(database, tenant, Process("proc-1", "web-1"), Scrape("web-1:7290", scraped: false));
            var before = (await InstancesAsync(database, tenant))["web-1:7290"];
            Assert.Equal((false, (Guid?)null), (before.Scraped, before.ProcessInstanceId));

            await ApplyAsync(database, tenant, Scrape("web-1:7290"));

            var instances = await InstancesAsync(database, tenant);
            Assert.Equal((before.Id, true, (Guid?)instances["proc-1"].Id), (instances["web-1:7290"].Id, instances["web-1:7290"].Scraped, instances["web-1:7290"].ProcessInstanceId));
        }

        [Theory]
        [InlineData("172.16.200.221:7290", "172.16.200.221")]
        [InlineData("WEB-1:9100", "web-1")]
        [InlineData("[::1]:9100", "::1")]
        [InlineData("web-1", "web-1")]
        public void The_target_host_is_the_address_without_its_port(string target, string host)
            => Assert.Equal(host, Reconciler.TargetHost(target));
    }
}
