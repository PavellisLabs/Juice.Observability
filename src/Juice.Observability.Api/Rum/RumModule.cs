using Juice.Observability.Api.Modules;
using Juice.Observability.Discovery;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Rum
{
    /// <summary>Configuration section <c>Rum</c> (env <c>Rum__Enabled</c>). Off by default: no module, schema, route or menu entry.</summary>
    public sealed class RumOptions
    {
        public const string Section = "Rum";

        public bool Enabled { get; set; }
    }

    /// <summary>
    /// Browser RUM (ADR-034..039, W-79): the module's schema <c>rum</c>, its Console area and whether its ClickHouse storage is set up. Composed only
    /// with <c>Rum:Enabled</c>. The registrations API, Gateway snapshot and views arrive with RUM-1..4.
    /// </summary>
    internal sealed class RumModule : IInternalModule
    {
        public const string Name = "rum";
        public const string StorageCapability = "rum.storage";

        public ModuleInfo Info { get; } = InternalModuleInfo.Of(Name, "Browser RUM");

        public void ConfigureServices(IModuleServicesBuilder module)
        {
            module.AddModuleData<RumDbContext>();
            module.AddCapability(StorageCapability, StorageAsync);
        }

        /// <summary>Available once the <c>rum</c> compose profile created the tables (deploy/local/clickhouse/rum-tables.sh), as the platform's reader sees them.</summary>
        private static async ValueTask<CapabilityInfo> StorageAsync(IServiceProvider services, CancellationToken ct)
        {
            var clickHouse = services.GetRequiredService<IOptions<ClickHouseOptions>>().Value;
            await using var connection = clickHouse.Open(clickHouse.ConnectionString);
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count() FROM system.tables WHERE database = 'rum' AND name IN ('rum_traces', 'rum_logs', 'rum_rollup_1m')";
            return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 3
                ? new CapabilityInfo(StorageCapability, true, "available", null)
                : new CapabilityInfo(StorageCapability, false, "unavailable", "config");
        }
    }
}
