using Juice.Observability.Api.Retention;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.Retention
{
    /// <summary>Retention of security events (#300, W-72): refusals, audit records with the outcome Denied, after <c>Retention:SecurityEventsDays</c>.</summary>
    public sealed class RetentionSecurityEventsTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        private sealed class FixedClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private static AuditRecord Row(Guid tenant, string id, AuditOutcome outcome, int daysAgo) => new()
        {
            TenantId = tenant, Actor = "anonymous", Operation = "auth.authenticate", TargetType = "endpoint", TargetId = id, Outcome = outcome,
            OccurredAt = Now.AddDays(-daysAgo), Metadata = new Dictionary<string, string> { ["reason"] = "signature", ["address"] = "203.0.113.7" },
        };

        [Fact]
        public void SecurityEventsDays_defaults_to_90_and_is_7_to_3650()
        {
            Assert.Equal(90, new RetentionOptions().SecurityEventsDays);
            var validator = new RetentionOptionsValidator();
            Assert.True(validator.Validate(null, new RetentionOptions { SecurityEventsDays = 7 }).Succeeded);
            Assert.Contains("SecurityEventsDays", validator.Validate(null, new RetentionOptions { SecurityEventsDays = 6 }).FailureMessage);
            Assert.Contains("SecurityEventsDays", validator.Validate(null, new RetentionOptions { SecurityEventsDays = 3651 }).FailureMessage);
        }

        [Fact]
        public async Task Retention_purges_old_refusals_and_keeps_every_other_audit_record_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            Guid tenant;
            await using (var db = database.Context())
            {
                tenant = (await db.Tenants.SingleAsync(Ct)).Id;
                db.AuditRecords.AddRange(Row(tenant, "old-denied", AuditOutcome.Denied, 100), Row(tenant, "recent-denied", AuditOutcome.Denied, 10),
                    Row(tenant, "old-succeeded", AuditOutcome.Succeeded, 100), Row(tenant, "old-failed", AuditOutcome.Failed, 100));
                await db.SaveChangesAsync(Ct);
            }
            await using (var db = database.Context())
            {
                var purger = new RetentionPurger(db, Options.Create(new RetentionOptions { Enabled = true }), new FixedClock(), NullLogger<RetentionPurger>.Instance);
                Assert.Equal(1, (await purger.PurgeAsync(Ct)).Deleted);
            }
            await using var check = database.Context();
            Assert.Equal(["old-failed", "old-succeeded", "recent-denied"],
                await check.AuditRecords.AsNoTracking().Where(a => a.TargetType == "endpoint").OrderBy(a => a.TargetId).Select(a => a.TargetId!).ToListAsync(Ct));
            Assert.Single(await check.AuditRecords.AsNoTracking().Where(a => a.Operation == RetentionPurger.Operation && a.TargetType == RetentionKinds.SecurityEvents).ToListAsync(Ct));
        }
    }
}
