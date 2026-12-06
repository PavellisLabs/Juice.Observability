using Juice.Observability.Api.Endpoints;
using Juice.Observability.Rules;

namespace Juice.Observability.Tests.BaselineReadsTests
{
    /// <summary>The rule list's <c>baseline</c> object from what a rule learned and fired: stale past the provider's cut-off, the false-positive share from 5 fired.</summary>
    [Trait("Milestone", "2a")]
    public sealed class BaselineRuleListTests
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 8, 14, 0, 0, TimeSpan.Zero);
        private static readonly BaselineOptions Options = new() { Interval = TimeSpan.FromMinutes(20) };

        private static RuleBaselineDto Dto(DateTimeOffset? computedAt, int fired = 0, int falsePositives = 0)
            => AlertEndpoints.ToBaselineDto(new BaselineSummary(2, 1, 3, 7, computedAt), (fired, falsePositives), Options, Now);

        [Fact]
        public void Stale_past_three_intervals_as_the_provider_has_it()
        {
            Assert.False(Dto(Now - TimeSpan.FromMinutes(60)).Stale);
            Assert.True(Dto(Now - TimeSpan.FromMinutes(60) - TimeSpan.FromTicks(1)).Stale);
            Assert.Equal(Options.StaleAfter, 3 * Options.Interval);
            // Not computed yet is not stale.
            Assert.False(Dto(null).Stale);
        }

        [Fact]
        public void False_positive_share_needs_five_fired()
        {
            Assert.Null(Dto(Now, fired: 4, falsePositives: 4).FalsePositiveShare);
            Assert.Equal(0.3, Dto(Now, fired: 10, falsePositives: 3).FalsePositiveShare);
            Assert.Equal((2, 1, 3, 7, 10), (Dto(Now, 10).Subjects, Dto(Now, 10).Ready, Dto(Now, 10).LearnedDays, Dto(Now, 10).MinimumDays, Dto(Now, 10).FiredLast7Days));
        }
    }
}
