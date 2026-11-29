using System.Data;
using System.Text.RegularExpressions;
using Juice.Observability.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Modules.MovedFeatures
{
    /// <summary>
    /// Once at start (W-28): which features that moved out of the core (<see cref="CoreMovedFeatures"/>) have rows and no module. Their tables stay in the core's
    /// migrations, so a core-only site has them, empty or not. The probe asks only whether a table has a row (never reads one), drops, alters and writes
    /// nothing, logs a warning once per feature, and keeps the answer for <c>/api/v1/modules</c> (<c>unclaimed</c>), which so stays free of the database. A database
    /// it can't read leaves the answer null: unknown, not none.
    /// </summary>
    internal sealed partial class MovedFeatureProbe(IServiceScopeFactory scopes, ModuleRegistry registry, ILogger<MovedFeatureProbe> logger)
    {
        // Constants of the core, never input: the names are still checked, since they are put in a statement.
        [GeneratedRegex("^[a-z][a-z0-9_]*\\z", RegexOptions.CultureInvariant)]
        private static partial Regex Identifier();

        /// <summary>Starts the probe; <see cref="ModuleRegistry.Probed"/> completes when it has answered.</summary>
        public Task RunAsync(CancellationToken ct) => registry.Probed = ProbeAsync(ct);

        private async Task ProbeAsync(CancellationToken ct)
        {
            try
            {
                var open = CoreMovedFeatures.All.Where(f => !registry.Claims(f.Name)).ToList();
                if (open.Count == 0)
                {
                    registry.Unclaimed = [];
                    return;
                }
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
                await db.Database.OpenConnectionAsync(ct);
                var unclaimed = new List<string>();
                foreach (var feature in open)
                {
                    var holding = new List<string>();
                    foreach (var table in feature.Tables.Where(t => Identifier().IsMatch(t)))
                    {
                        if (await HasRowAsync(db, table, ct))
                        {
                            holding.Add(table);
                        }
                    }
                    if (holding.Count > 0)
                    {
                        unclaimed.Add(feature.Name);
                        logger.LogWarning("The database holds {Feature} data ({Tables}) and this site has no '{Feature}' module. The data is left as it is: nothing reads, changes or drops it{Raised}.",
                            feature.Name, string.Join(", ", holding), feature.Name,
                            feature.Templates.Count == 0 ? "" : $", and no {string.Join(", ", feature.Templates)} alert is raised until a module for it is added");
                    }
                }
                registry.Unclaimed = unclaimed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                // The answer stays null: nothing says the features have no data.
                logger.LogWarning(e, "The moved features' data could not be checked at start; /api/v1/modules does not say which are unclaimed");
            }
        }

        private static async Task<bool> HasRowAsync(PlatformDbContext db, string table, CancellationToken ct)
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandTimeout = 15;
            // A table that is not there (a database not yet migrated) has no rows; a statement over it would not even plan, so it is looked for first.
            command.CommandText = $"SELECT to_regclass('{CoreMovedTables.Schema}.{table}') IS NOT NULL";
            if (await command.ExecuteScalarAsync(ct) is not true)
            {
                return false;
            }
            command.CommandText = $"SELECT EXISTS (SELECT 1 FROM {CoreMovedTables.Schema}.{table} LIMIT 1)";
            return await command.ExecuteScalarAsync(ct) is true;
        }
    }

    /// <summary>Starts the probe once the host has started, and so after the hosted services (the migrations among them) have.</summary>
    internal sealed class MovedFeatureProbeStartup(MovedFeatureProbe probe, IHostApplicationLifetime lifetime) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            lifetime.ApplicationStarted.Register(() => _ = probe.RunAsync(lifetime.ApplicationStopping));
            return next;
        }
    }
}
