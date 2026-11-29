using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Retention
{
    /// <summary>The leased <c>retention</c> worker (one replica): one <see cref="RetentionPurger"/> pass every <see cref="RetentionOptions.Interval"/>.</summary>
    public sealed class RetentionWorker(IServiceScopeFactory scopes, IOptions<RetentionOptions> options, ILogger<RetentionWorker> logger)
        : LeasedWorkerService(Name, scopes, logger)
    {
        public const string Name = "retention";

        protected override TimeSpan Interval => options.Value.Interval;

        protected override async Task<LeasedPassOutcome> RunOnceAsync(LeasedPass pass, CancellationToken cancellationToken)
        {
            await using var scope = Scopes.CreateAsyncScope();
            var purger = scope.ServiceProvider.GetRequiredService<RetentionPurger>();
            await purger.PurgeAsync(cancellationToken, pass.LeaseLost);
            return LeasedPassOutcome.Succeeded;
        }

        protected override void LogFailure(Exception exception)
            => Logger.LogError(exception, "Retention pass failed; nothing partial is kept (each batch is one transaction); retrying in {Interval}", Interval);
    }

    /// <summary>
    /// With retention on and <c>Database:Migrate</c> false, a pending migration of the platform's schema stops the host (as a module's does): a
    /// deletion worker doesn't run against a schema its build hasn't migrated. Starts before the worker.
    /// </summary>
    internal sealed class RetentionSchemaGuard(IServiceScopeFactory scopes, bool migrates) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            if (migrates)
            {
                return;   // TenantProvisioner migrated it, before this
            }
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            if ((await db.Database.GetPendingMigrationsAsync(cancellationToken)).FirstOrDefault() is { } pending)
            {
                throw new InvalidOperationException($"The platform schema has a migration that is not applied ({pending}), Database:Migrate is false and Retention:Enabled is true: " +
                    "apply the migrations, or start once with Database:Migrate=true.");
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public static class RetentionServiceCollectionExtensions
    {
        /// <summary>
        /// Retention of finished silences, incidents and notification rows (<c>Retention:*</c>, validated on start). The worker is registered
        /// only when <c>Retention:Enabled</c> is true, which it is not by default.
        /// </summary>
        public static IServiceCollection AddRetention(this IServiceCollection services, IConfiguration configuration)
        {
            services.AddOptions<RetentionOptions>().Bind(configuration.GetSection(RetentionOptions.Section)).ValidateOnStart();
            services.AddSingleton<IValidateOptions<RetentionOptions>, RetentionOptionsValidator>();
            services.TryAddSingleton(TimeProvider.System);
            services.AddScoped<RetentionPurger>();
            if (configuration.GetSection(RetentionOptions.Section).GetValue(nameof(RetentionOptions.Enabled), false))
            {
                // Named for every replica's heartbeat, so one that runs it nowhere reads as gone, not as off.
                WorkerPulse.Declare(RetentionWorker.Name);
                var migrates = configuration.GetValue("Database:Migrate", false);
                services.AddHostedService(sp => new RetentionSchemaGuard(sp.GetRequiredService<IServiceScopeFactory>(), migrates));
                services.AddHostedService<RetentionWorker>();
            }
            return services;
        }
    }
}
