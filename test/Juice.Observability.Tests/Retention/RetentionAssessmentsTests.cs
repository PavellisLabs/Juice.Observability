using Juice.Observability.Api.Retention;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.Retention
{
    /// <summary>Retention of assessments (3a slice B): <c>Retention:AssessmentsDays</c> (30 to 3650, default 180), purged by the assessment's <c>at</c>.</summary>
    [Trait("Milestone", "3a-B")]
    public sealed class RetentionAssessmentsTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

        private sealed class FixedClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private static AssessmentRecord Row(Guid tenant, string key, int daysAgo) => new()
        {
            TenantId = tenant, Key = key, Producer = "pro-changes.changes", ProducerKind = "rule", ProducerVersion = "1", Target = EvidenceTarget.Incident, SubjectId = Guid.CreateVersion7(),
            At = Now.AddDays(-daysAgo), Finding = "f", ConfidenceLevel = "low", ConfidenceBasis = "b", Claims = "[]", Actions = "[]", Verification = "[]", RecordedAt = Now.AddDays(-daysAgo),
        };

        [Theory]
        [InlineData("29", false)]
        [InlineData("30", true)]
        [InlineData("3650", true)]
        [InlineData("3651", false)]
        public void AssessmentsDays_is_30_to_3650(string days, bool valid)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Retention:AssessmentsDays"] = days }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddRetention(configuration);
            using var provider = services.BuildServiceProvider();
            if (valid)
            {
                Assert.Equal(int.Parse(days), provider.GetRequiredService<IOptions<RetentionOptions>>().Value.AssessmentsDays);
            }
            else
            {
                Assert.Contains("AssessmentsDays", Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<RetentionOptions>>().Value).Message);
            }
            Assert.Equal(180, new RetentionOptions().AssessmentsDays);
        }

        [Fact]
        public async Task Retention_purges_assessments_by_atAsync()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            Guid tenant, other;
            await using (var db = database.Context())
            {
                tenant = (await db.Tenants.SingleAsync(Ct)).Id;
                var foreign = new PlatformTenant { Key = "other-tenant", DisplayName = "Other" };
                db.Tenants.Add(foreign);
                await db.SaveChangesAsync(Ct);
                other = foreign.Id;
                // 200 days is past the 180, 10 is not; the old row of the other tenant goes too (retention is per tenant, with the same age).
                db.AddRange(Row(tenant, "old", 200), Row(tenant, "recent", 10), Row(other, "old", 200));
                await db.SaveChangesAsync(Ct);
            }
            await using (var db = database.Context())
            {
                var purger = new RetentionPurger(db, Options.Create(new RetentionOptions { Enabled = true, AssessmentsDays = 180 }), new FixedClock(), NullLogger<RetentionPurger>.Instance);
                Assert.Equal(2, (await purger.PurgeAsync(Ct)).Deleted);
            }
            await using var check = database.Context();
            Assert.Equal(["recent"], await check.Assessments.AsNoTracking().Select(a => a.Key).ToListAsync(Ct));
            var audit = await check.AuditRecords.AsNoTracking().Where(a => a.Operation == RetentionPurger.Operation && a.TargetType == RetentionKinds.Assessments).ToListAsync(Ct);
            Assert.Equal(2, audit.Count);
        }
    }
}
