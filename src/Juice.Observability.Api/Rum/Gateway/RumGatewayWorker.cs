using Juice.Observability.Api.Sources;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Rum.Gateway
{
    /// <summary>
    /// The leased <c>rum-gateway</c> worker (W-84): each minute it rewrites the snapshot, so a deleted file comes back, and keeps the Gateway's own
    /// <c>RumGateway</c> source with a token of at least 30 days left in the Gateway's file. The Gateway never sees the other tokens. A renewed token
    /// overlaps the old one for one pass, then the old one is revoked.
    /// </summary>
    internal sealed class RumGatewayWorker(PlatformDbContext db, RumDbContext rum, RumSnapshotFile snapshot, SourceTokenFile tokens, IOptions<SourceTokenOptions> tokenOptions,
        IOptions<RumOptions> options, IOptions<PlatformOptions> platform, TimeProvider clock, ILogger<RumGatewayWorker> logger) : ILeasedWorker
    {
        public const string Name = "rum-gateway";
        public const string SourceName = "rum-gateway";
        public const string Actor = "platform";

        public TimeSpan Interval => TimeSpan.FromMinutes(1);

        public async Task<LeasedPassOutcome> RunOnceAsync(LeasedPass pass, CancellationToken ct)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await rum.Database.UseTransactionAsync(transaction.GetDbTransaction(), ct);
            await RumSnapshotFile.LockAsync(db, ct);
            await snapshot.WriteAsync(db, rum, ct);
            // Configuration problems are said once per lease, not every minute.
            if (!tokens.Enabled)
            {
                if (pass.Retaken) logger.LogWarning("Source tokens are off (Otlp:SourceTokens:File): the RUM Gateway gets no token, so it can't forward");
            }
            else if (options.Value.GatewayTokenFile is { Length: > 0 } path)
            {
                if (pass.Retaken && options.Value.GatewayTokensFile is not { Length: > 0 })
                {
                    logger.LogWarning("Rum:GatewayTokensFile is not set: the RUM receiver never learns the Gateway's token and refuses what it forwards");
                }
                await KeepTokenAsync(path, pass.Retaken, ct);
            }
            await transaction.CommitAsync(ct);
            return LeasedPassOutcome.Succeeded;
        }

        private async Task KeepTokenAsync(string path, bool retaken, CancellationToken ct)
        {
            await SourceTokenFile.LockAsync(db, ct);
            var tenantId = await db.Tenants.Where(t => t.Key == platform.Value.TenantKey).Select(t => t.Id).SingleAsync(ct);
            var now = clock.GetUtcNow();
            var source = await db.TelemetrySources.SingleOrDefaultAsync(s => s.TenantId == tenantId && s.Name == SourceName, ct);
            if (source is { Kind: not TelemetrySourceKind.RumGateway })
            {
                if (retaken) logger.LogError("The telemetry source rum-gateway is a {Kind} source, not the RUM Gateway's: no Gateway token is issued until it is renamed", source.Kind);
                return;
            }
            if (source is null)
            {
                source = new TelemetrySource { TenantId = tenantId, Name = SourceName, Kind = TelemetrySourceKind.RumGateway, CreatedBy = Actor, CreatedAt = now };
                db.TelemetrySources.Add(source);
            }
            // The database keeps hashes only: the token in the Gateway's file is the one in use. Gone, revoked or near its end: a new one.
            // Never more than half a token's life, or a short Otlp:SourceTokens:MaxDays would issue one every pass.
            var maxDays = tokenOptions.Value.MaxDays;
            var renewAt = now.AddDays(Math.Min(30, maxDays / 2.0));
            var current = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
            var hash = SourceTokenText.Hash(current);
            var sourceId = source.Id;
            var inUse = SourceTokenText.IsToken(current)
                ? await db.SourceTokens.SingleOrDefaultAsync(t => t.SourceId == sourceId && t.Hash == hash && t.RevokedAt == null && t.ExpiresAt > renewAt, ct)
                : null;
            if (inUse is not null)
            {
                // A pass old, the Gateway has read the new file: the tokens before it go.
                if (inUse.CreatedAt <= now - Interval) await RevokeOthersAsync(inUse, now, ct);
                return;
            }
            var text = SourceTokenText.New(sourceId);
            var token = new SourceToken
            {
                TenantId = tenantId, SourceId = sourceId, Hash = SourceTokenText.Hash(text), Last4 = text[^4..], CreatedBy = Actor, CreatedAt = now, ExpiresAt = now.AddDays(maxDays),
            };
            db.SourceTokens.Add(token);
            Audit(token, "rum-gateway-token.issue", now);
            await db.SaveChangesAsync(ct);
            // The receiver's file first, so the Collector knows the token before the Gateway sends it.
            await tokens.RewriteAsync(db, text, ct);
            await RumSnapshotFile.WriteFileAsync(path, text + "\n", ct);
        }

        private async Task RevokeOthersAsync(SourceToken inUse, DateTimeOffset now, CancellationToken ct)
        {
            var older = await db.SourceTokens.Where(t => t.SourceId == inUse.SourceId && t.Id != inUse.Id && t.RevokedAt == null && t.ExpiresAt > now).ToListAsync(ct);
            if (older.Count == 0) return;
            foreach (var token in older)
            {
                token.RevokedAt = now;
                token.RevokedBy = Actor;
                Audit(token, "rum-gateway-token.revoke", now);
            }
            await db.SaveChangesAsync(ct);
            await tokens.RewriteAsync(db, null, ct);
        }

        private void Audit(SourceToken token, string operation, DateTimeOffset now) => db.AuditRecords.Add(new AuditRecord
        {
            TenantId = token.TenantId, Actor = Actor, Operation = operation, TargetType = "source-token", TargetId = token.Id.ToString(),
            Outcome = AuditOutcome.Succeeded, OccurredAt = now, Metadata = new() { ["source"] = token.SourceId.ToString(), ["last4"] = token.Last4 },
        });
    }
}
