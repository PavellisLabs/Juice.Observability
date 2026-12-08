using Juice.Notifications.Hosting;
using Juice.Observability.Api.Modules;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api
{
    public static class MigrateOnlyExtensions
    {
        /// <summary>
        /// With <c>Database:MigrateOnly</c>, applies every migration (the platform's, the notification pipeline's, each module's) and returns true,
        /// without starting the host: no worker runs as the migrator. The deployment then runs the API as a role that can't change the schema (G3,
        /// W-70). Returns false otherwise. A host calls it before <c>Run</c> and exits when it returns true.
        /// </summary>
        public static async Task<bool> MigrateOnlyAsync(this WebApplication app, CancellationToken cancellationToken = default)
        {
            if (!app.Configuration.GetValue("Database:MigrateOnly", false))
            {
                return false;
            }
            var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Juice.Observability.Migrate");
            var scopes = app.Services.GetRequiredService<IServiceScopeFactory>();
            await using (var scope = scopes.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Database.MigrateAsync(cancellationToken);
            }
            await NotificationsDatabase.MigrateAsync(scopes, logger, cancellationToken);
            if (app.Services.GetRequiredService<ModuleRegistry>().RunnerRegistered)
            {
                await ActivatorUtilities.CreateInstance<ModuleMigrationRunner>(app.Services).RunAsync(migrate: true, cancellationToken);
            }
            logger.LogInformation("Migrations applied (Database:MigrateOnly); exiting");
            return true;
        }
    }
}
