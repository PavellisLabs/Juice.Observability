using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Juice.Observability.Api.Rum
{
    /// <summary>For <c>dotnet ef migrations</c>: the model only, no live database needed (the history table is the module's, as at runtime).</summary>
    internal sealed class RumDesignTimeFactory : IDesignTimeDbContextFactory<RumDbContext>
    {
        public RumDbContext CreateDbContext(string[] args)
        {
            var options = new DbContextOptionsBuilder<RumDbContext>()
                .UseNpgsql("Host=localhost;Database=design_time", npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", "rum"));
            return new RumDbContext(options.Options);
        }
    }
}
