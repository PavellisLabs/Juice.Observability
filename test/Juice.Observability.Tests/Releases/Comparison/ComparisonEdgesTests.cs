using Juice.Observability.Api.Releases.Comparison;
using Juice.Observability.Data;

namespace Juice.Observability.Tests.Releases.Comparison
{
    /// <summary>#337: the comparison's edges and their ends. No stack needed.</summary>
    [Trait("Milestone", "P2b-B")]
    public sealed class ComparisonEdgesTests
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);
        private static readonly Guid Tenant = Guid.NewGuid();

        [Fact]
        public void A_dependency_whose_target_was_retired_mid_read_is_left_out_and_the_others_keep_their_ends()
        {
            var orders = new Service { TenantId = Tenant, Namespace = "shop", Name = "orders", FirstSeen = Now, LastSeen = Now };
            var billing = new Service { TenantId = Tenant, Namespace = "shop", Name = "billing", FirstSeen = Now, LastSeen = Now };
            var sql = new Resource { TenantId = Tenant, Type = ResourceType.Database, Key = "mssql:sql:orders", DisplayName = "orders", FirstSeen = Now, LastSeen = Now };
            Dependency To(Guid? service, Guid? resource) => new()
            {
                TenantId = Tenant, SourceServiceId = orders.Id, Relation = resource is null ? DependencyRelation.Calls : DependencyRelation.UsesDatabase,
                TargetServiceId = service, TargetResourceId = resource,
            };
            var toBilling = To(billing.Id, null);
            var toSql = To(null, sql.Id);
            var toRetiredService = To(Guid.NewGuid(), null);
            var toRetiredResource = To(null, Guid.NewGuid());

            var edges = ComparisonReader.Ends([toBilling, toRetiredService, toSql, toRetiredResource], orders,
                new Dictionary<Guid, Service> { [billing.Id] = billing }, new Dictionary<Guid, Resource> { [sql.Id] = sql });

            Assert.Equal([toBilling, toSql], edges.Select(e => e.Dependency));
            Assert.Same(billing, edges[0].Target);
            Assert.Null(edges[0].Resource);
            Assert.Same(sql, edges[1].Resource);
            Assert.Null(edges[1].Target);
            Assert.All(edges, e => Assert.Same(orders, e.Source));
        }
    }
}
