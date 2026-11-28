using System.Runtime.CompilerServices;
using Juice.Observability.Data;

namespace Juice.Observability.Tests.Integrations.Views
{
    /// <summary>
    /// A fixed core seed (fixed ids and times) and the topology text it gave on <c>release/2.0</c>, before the <c>integration</c> member existed:
    /// <c>topology.golden.txt</c> holds the response for <c>?environment=production</c>, a line <c>---</c>, then the response with no environment. This seed file is
    /// the one the golden was made with; it is kept apart from the tests that compare so it never changes with them.
    /// </summary>
    internal static class TopologyGoldenSeed
    {
        private static Guid Id(int n) => new($"0193f0aa-0000-7000-8000-{n:D12}");

        public static readonly Guid Production = Id(1), Staging = Id(2), Orders = Id(3), Billing = Id(4), Old = Id(5), Database = Id(6), Host = Id(7);

        public static string GoldenPath([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "topology.golden.txt");

        public static async Task SeedAsync(PlatformDbContext db, Guid tenant)
        {
            var at = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
            db.AddRange(
                new DeploymentEnvironment { Id = Production, TenantId = tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = at, LastSeen = at },
                new DeploymentEnvironment { Id = Staging, TenantId = tenant, Key = "staging", Type = EnvironmentType.Staging, FirstSeen = at, LastSeen = at },
                new Service { Id = Orders, TenantId = tenant, Namespace = "shop", Name = "orders", FirstSeen = at, LastSeen = at },
                new Service { Id = Billing, TenantId = tenant, Namespace = "shop", Name = "billing", FirstSeen = at, LastSeen = at },
                new Service { Id = Old, TenantId = tenant, Namespace = "shop", Name = "old", FirstSeen = at, LastSeen = at, RetiredAt = at },
                new Resource { Id = Database, TenantId = tenant, Type = ResourceType.Database, Key = "orders-db", DisplayName = "orders-db", FirstSeen = at, LastSeen = at },
                new Resource { Id = Host, TenantId = tenant, Type = ResourceType.Host, Key = "web-1", DisplayName = "web-1", FirstSeen = at, LastSeen = at },
                new Dependency { Id = Id(11), TenantId = tenant, EnvironmentId = Production, SourceServiceId = Orders, Relation = DependencyRelation.Calls, TargetServiceId = Billing,
                    Confidence = DependencyConfidence.Observed, SpanCount = 42, FirstSeen = at, LastSeen = at.AddMinutes(5) },
                new Dependency { Id = Id(12), TenantId = tenant, EnvironmentId = Production, SourceServiceId = Orders, Relation = DependencyRelation.UsesDatabase, TargetResourceId = Database,
                    Confidence = DependencyConfidence.Inferred, SpanCount = 7, FirstSeen = at, LastSeen = at.AddMinutes(4) },
                new Dependency { Id = Id(13), TenantId = tenant, EnvironmentId = Production, SourceServiceId = Billing, Relation = DependencyRelation.Calls, TargetServiceId = Old,
                    Confidence = DependencyConfidence.Observed, SpanCount = 1, FirstSeen = at, LastSeen = at.AddMinutes(3) },
                new Dependency { Id = Id(14), TenantId = tenant, EnvironmentId = Staging, SourceServiceId = Billing, Relation = DependencyRelation.Calls, TargetServiceId = Orders,
                    Confidence = DependencyConfidence.Observed, SpanCount = 3, FirstSeen = at, LastSeen = at.AddMinutes(2) });
            await db.SaveChangesAsync();
        }
    }
}
