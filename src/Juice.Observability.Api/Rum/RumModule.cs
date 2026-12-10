using Juice.Observability.Api.Modules;
using Juice.Observability.Api.Rum.Gateway;
using Juice.Observability.Api.Rum.Registrations;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Rum
{
    /// <summary>Configuration section <c>Rum</c> (env <c>Rum__Enabled</c>). Off by default: no module, schema, route or menu entry.</summary>
    public sealed class RumOptions
    {
        public const string Section = "Rum";

        public bool Enabled { get; set; }

        /// <summary>The registrations the Gateway admits (a <c>RumSnapshot</c>), in a volume only the Gateway reads besides the API. Empty: none written.</summary>
        public string? SnapshotPath { get; set; }

        /// <summary>The Gateway's own source token, in that volume (W-84). Empty: none issued.</summary>
        public string? GatewayTokenFile { get; set; }

        /// <summary>The RUM receiver's token file, beside the backend receiver's: <c>RumGateway</c> tokens only (W-83).</summary>
        public string? GatewayTokensFile { get; set; }

        /// <summary>The rows a raw read of the Browser views (errors, URL templates) may read before it answers "narrow the range".</summary>
        public long RawMaxRowsToRead { get; set; } = 20_000_000;
    }

    /// <summary>
    /// Browser RUM (ADR-034..039, W-79): the module's schema <c>rum</c>, its Console area and whether its ClickHouse storage is set up. Composed only
    /// with <c>Rum:Enabled</c>. Registrations and app keys (RUM-1c), and the <c>rum-gateway</c> worker that keeps the Gateway's snapshot and token.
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
            // 0 would lift the ClickHouse cap (max_rows_to_read = 0 is no limit).
            module.Services.AddOptions<RumOptions>().Bind(module.Configuration.GetSection(RumOptions.Section))
                .Validate(o => o.RawMaxRowsToRead > 0, "Rum:RawMaxRowsToRead is a positive number of rows.").ValidateOnStart();
            module.Services.AddSingleton<RumSnapshotFile>();
            module.AddLeasedWorker<RumGatewayWorker>(RumGatewayWorker.Name);
            module.AddRuleTemplate<Rules.LcpP75>().AddRuleTemplate<Rules.InpP75>().AddRuleTemplate<Rules.ClsP75>()
                .AddRuleTemplate<Rules.JsErrorRate>().AddRuleTemplate<Rules.ApiP95>();
        }

        public void MapEndpoints(IModuleEndpointsBuilder endpoints)
        {
            endpoints.Tenant.MapRumRegistrationEndpoints();
            Queries.RumQueries.Map(endpoints.Tenant.MapGroup("/rum"));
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
