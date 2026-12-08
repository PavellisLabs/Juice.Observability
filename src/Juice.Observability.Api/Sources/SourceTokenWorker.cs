using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Sources
{
    /// <summary>
    /// The leased <c>source-tokens</c> worker: every <see cref="SourceTokenOptions.Interval"/>, records the tokens that expired
    /// (<c>source-token.expire</c>, actor <c>system:expiry</c>) and rewrites the Collector's file without them. Its first pass writes the file at start.
    /// </summary>
    public sealed class SourceTokenWorker(IServiceScopeFactory scopes, IOptions<SourceTokenOptions> options, ILogger<SourceTokenWorker> logger)
        : LeasedWorkerService(Name, scopes, logger)
    {
        public const string Name = "source-tokens";
        public const string Actor = "system:expiry";

        protected override TimeSpan Interval => options.Value.Interval;

        protected override async Task<LeasedPassOutcome> RunOnceAsync(LeasedPass pass, CancellationToken cancellationToken)
        {
            await PassAsync(Scopes, cancellationToken);
            return LeasedPassOutcome.Succeeded;
        }

        /// <summary>One pass: the expired tokens recorded and the file rewritten, in one transaction.</summary>
        internal static async Task PassAsync(IServiceScopeFactory scopes, CancellationToken cancellationToken)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await SourceTokenFile.LockAsync(db, cancellationToken);
            foreach (var token in await db.SourceTokens.Where(t => t.RevokedAt == null && t.ExpiresAt <= now).ToListAsync(cancellationToken))
            {
                token.RevokedAt = token.ExpiresAt;
                token.RevokedBy = Actor;
                db.AuditRecords.Add(new AuditRecord
                {
                    TenantId = token.TenantId, Actor = Actor, Operation = "source-token.expire", TargetType = "source-token", TargetId = token.Id.ToString(),
                    Outcome = AuditOutcome.Succeeded, OccurredAt = now, Metadata = new() { ["source"] = token.SourceId.ToString(), ["last4"] = token.Last4 },
                });
            }
            await db.SaveChangesAsync(cancellationToken);
            await scope.ServiceProvider.GetRequiredService<SourceTokenFile>().RewriteAsync(db, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    public static class SourceTokenServiceCollectionExtensions
    {
        /// <summary>Per-source OTLP tokens. The worker runs only when <c>Otlp:SourceTokens:File</c> is set; the endpoints say the feature is off otherwise.</summary>
        public static IServiceCollection AddSourceTokens(this IServiceCollection services, IConfiguration configuration)
        {
            services.AddOptions<SourceTokenOptions>().Bind(configuration.GetSection(SourceTokenOptions.Section))
                .Validate(o => o.MaxDays is >= 1 and <= 365, "Otlp:SourceTokens:MaxDays is 1 to 365.")
                .Validate(o => o.Interval >= TimeSpan.FromSeconds(1), "Otlp:SourceTokens:Interval is at least a second.")
                .ValidateOnStart();
            services.AddSingleton<SourceTokenFile>();
            if (configuration.GetSection(SourceTokenOptions.Section)[nameof(SourceTokenOptions.File)] is { Length: > 0 })
            {
                services.AddHostedService<SourceTokenWorker>();
            }
            return services;
        }
    }
}
