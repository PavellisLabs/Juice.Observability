using Juice.Observability.Api.Releases.Comparison;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Tests.Releases.Comparison
{
    /// <summary>Phase 2b A: the comparison planner. Pure: windows, halfAt, scope, state, overlaps, minimums and row state.</summary>
    [Trait("Milestone", "P2b-A")]
    public sealed class ComparisonPlannerTests
    {
        private static readonly Guid Service = Guid.NewGuid();
        private static readonly DateTimeOffset Start = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        private static readonly TimeSpan W30 = TimeSpan.FromMinutes(30);

        private static Release Rel(DateTimeOffset? started = null, string to = "2.0", string? from = "1.0", string state = "rolling", DateTimeOffset? completed = null)
            => new(Guid.NewGuid(), Service, "production", from, to, started ?? Start, completed, 0, 0, state);

        private static VersionMinute M(int minute, string version, int instances) => new(Start.AddMinutes(minute), version, instances);

        private static ComparisonPlan Plan(Release release, IReadOnlyList<VersionMinute> rollout, DateTimeOffset now, IReadOnlyList<Release>? neighbours = null, TimeSpan? window = null)
            => ComparisonPlanner.Plan(release, neighbours ?? [release], rollout, window ?? W30, now);

        private static VersionMinute[] Half(string version = "2.0") => [M(0, version, 5), M(0, "1.0", 5)];

        [Fact]
        public void Three_of_ten_is_waiting_half()
        {
            var plan = Plan(Rel(), [M(0, "2.0", 3), M(0, "1.0", 7)], Start.AddMinutes(10));

            Assert.Equal("waiting-half", plan.State);
            Assert.Null(plan.HalfAt);
            Assert.Null(plan.AfterFrom);
            Assert.Null(plan.AfterTo);
            Assert.Null(plan.FinalAt);
            Assert.Equal("new-version", plan.AfterScope);
            Assert.Equal(["2.0"], plan.NewVersionRaw);
        }

        [Fact]
        public void Five_of_ten_sets_halfAt_to_that_minute()
        {
            var plan = Plan(Rel(), [M(0, "2.0", 3), M(0, "1.0", 7), M(1, "2.0", 4), M(1, "1.0", 6), M(2, "2.0", 5), M(2, "1.0", 5), M(3, "2.0", 9), M(3, "1.0", 1)], Start.AddMinutes(10));

            Assert.Equal(Start.AddMinutes(2), plan.HalfAt);
            Assert.Equal(Start.AddMinutes(2), plan.AfterFrom);
            Assert.Equal(Start.AddMinutes(32), plan.AfterTo);
            Assert.Equal("open", plan.State);
        }

        [Fact]
        public void An_instance_switching_inside_a_minute_counts_twice_for_that_minute()
        {
            // 2 on new of total 5 (2 + 3 old): not half. Had the switcher counted once, 2 of 4 would be half.
            var plan = Plan(Rel(), [M(0, "2.0", 2), M(0, "1.0", 3)], Start.AddMinutes(10));

            Assert.Equal("waiting-half", plan.State);
        }

        [Fact]
        public void Straight_to_complete_halfAt_is_start()
        {
            var plan = Plan(Rel(), [M(0, "2.0", 10)], Start.AddMinutes(10));

            Assert.Equal(Start, plan.HalfAt);
        }

        [Fact]
        public void HalfAt_never_before_start_when_half_in_start_minute()
        {
            var started = Start.AddSeconds(40);

            var plan = Plan(Rel(started), Half(), Start.AddMinutes(10));

            Assert.Equal(started, plan.HalfAt);
            Assert.Equal(started, plan.AfterFrom);
        }

        [Fact]
        public void Versions_not_reported_scope_all_halfAt_start()
        {
            var plan = Plan(Rel(), [M(0, "", 4), M(1, "  ", 4)], Start.AddMinutes(10));

            Assert.Equal("all-instances", plan.AfterScope);
            Assert.Equal(Start, plan.HalfAt);
            Assert.Equal("open", plan.State);
            Assert.Empty(plan.NewVersionRaw);
        }

        [Fact]
        public void No_rollout_rows_waits_then_stalls_not_all_instances()
        {
            var window = TimeSpan.FromMinutes(15);

            var waiting = Plan(Rel(), [], Start.AddMinutes(20), window: window);
            Assert.Equal("waiting-half", waiting.State);
            Assert.Null(waiting.HalfAt);
            Assert.Equal("new-version", waiting.AfterScope);

            Assert.Equal("stalled", Plan(Rel(), [], Start.AddHours(24), window: window).State);
        }

        [Fact]
        public void Versions_reported_but_none_match_waits_then_stalls()
        {
            var rollout = new[] { M(0, "1.0", 5), M(1, "1.0", 5) };

            var waiting = Plan(Rel(), rollout, Start.AddHours(23));
            Assert.Equal("waiting-half", waiting.State);
            Assert.Equal("new-version", waiting.AfterScope);
            Assert.Empty(waiting.NewVersionRaw);
            Assert.Null(waiting.HalfAt);

            Assert.Equal("stalled", Plan(Rel(), rollout, Start.AddHours(24)).State);
            Assert.Equal("stalled", Plan(Rel(state: "stalled"), rollout, Start.AddMinutes(40)).State);
        }

        [Fact]
        public void Raw_version_trim_and_256_cut_matches_Reconciler()
        {
            var plan = Plan(Rel(to: "2.0"), [M(0, "\t2.0 ", 5), M(0, "1.0", 5)], Start.AddMinutes(5));
            Assert.Equal(Start, plan.HalfAt);
            Assert.Equal(["\t2.0 "], plan.NewVersionRaw);

            var to256 = new string('a', 256);
            var cut = Plan(Rel(to: to256), [M(0, to256 + "b", 5), M(0, "1.0", 5)], Start.AddMinutes(5));
            Assert.Equal(Start, cut.HalfAt);

            var differs = Plan(Rel(to: to256), [M(0, new string('a', 255) + "b", 5), M(0, "1.0", 5)], Start.AddMinutes(5));
            Assert.Equal("waiting-half", differs.State);
        }

        [Theory]
        [InlineData("v1.5.0", "V1.5.0")]
        [InlineData("v1.5.0", "1.5.0")]
        [InlineData("1.5.0", "v1.5.0")]
        public void Version_compare_ordinal(string toVersion, string reported)
        {
            var plan = Plan(Rel(to: toVersion), [M(0, reported, 10)], Start.AddMinutes(5));

            Assert.Equal("waiting-half", plan.State);
            Assert.Empty(plan.NewVersionRaw);
        }

        [Fact]
        public void Version_with_pipe_percent_markup_control_chars_matches_exactly()
        {
            const string version = "1.0|%41<b>\"x\"\u0001\n;'--";

            var plan = Plan(Rel(to: version), [M(0, version, 6), M(0, "1.0", 4)], Start.AddMinutes(5));

            Assert.Equal([version], plan.NewVersionRaw);
            Assert.Equal(Start, plan.HalfAt);
        }

        [Fact]
        public void More_than_16_raw_variants_capped()
        {
            var rollout = Enumerable.Range(0, 20).Select(i => M(0, "2.0" + new string(' ', i + 1), 1)).ToArray();

            var plan = Plan(Rel(), rollout, Start.AddMinutes(5));

            Assert.Equal(16, plan.NewVersionRaw.Count);
            Assert.Equal(16, plan.NewVersionRaw.Distinct().Count());
            Assert.Equal(Start, plan.HalfAt);
        }

        [Fact]
        public void The_cap_keeps_the_variants_on_most_instances()
        {
            var rollout = Enumerable.Range(1, 17).Select(i => M(0, new string(' ', i) + "2.0", 1))
                .Concat([M(0, "2.0", 100), M(0, "1.0", 5)]).ToArray();

            var plan = Plan(Rel(), rollout, Start.AddMinutes(5));

            Assert.Equal(16, plan.NewVersionRaw.Count);
            Assert.Equal("2.0", plan.NewVersionRaw[0]);
        }

        [Fact]
        public void Rolled_back_compares_versions_ordinally()
        {
            var release = Rel(from: "v1.0", to: "2.0");
            var next = Rel(Start.AddMinutes(20), to: "V1.0", from: "2.0");

            Assert.Equal("superseded", Plan(release, [M(0, "2.0", 3), M(0, "1.0", 7)], Start.AddHours(1), [release, next]).State);
        }

        [Fact]
        public void A_next_release_wins_over_a_stalled_state()
        {
            var release = Rel(state: "stalled");
            var rollout = new[] { M(0, "2.0", 3), M(0, "1.0", 7) };
            var superseded = Rel(Start.AddMinutes(20), to: "3.0", from: "2.0");
            var rollback = Rel(Start.AddMinutes(20), to: "1.0", from: "2.0");

            Assert.Equal("superseded", Plan(release, rollout, Start.AddHours(1), [release, superseded]).State);
            Assert.Equal("rolled-back", Plan(release, rollout, Start.AddHours(1), [release, rollback]).State);
        }

        [Fact]
        public void Releases_starting_at_the_same_instant_see_each_other_by_id()
        {
            var first = new Release(Guid.Parse("00000000-0000-0000-0000-000000000001"), Service, "production", "1.0", "2.0", Start, null, 0, 0, "rolling");
            var second = new Release(Guid.Parse("00000000-0000-0000-0000-000000000002"), Service, "production", "2.0", "1.0", Start, null, 0, 0, "rolling");
            var rollout = new[] { M(0, "2.0", 3), M(0, "1.0", 7) };

            Assert.Equal("rolled-back", Plan(first, rollout, Start.AddHours(1), [first, second]).State);
            Assert.Equal("closed", Plan(second, rollout, Start.AddHours(1), [first, second]).State);
        }

        [Fact]
        public void An_uncompleted_rollout_ends_at_the_next_releases_start()
        {
            var release = Rel();
            var open = Rel(Start.AddMinutes(-120), to: "0.8", from: "0.7");
            var next = Rel(Start.AddMinutes(-90), to: "0.9", from: "0.8", completed: Start.AddMinutes(-85));

            Assert.Empty(Plan(release, Half(), Start.AddMinutes(5), [open, next, release]).Overlaps);
        }

        [Fact]
        public void Rolled_back_before_half()
        {
            var release = Rel(from: "1.0", to: "2.0");
            var next = Rel(Start.AddMinutes(20), to: "1.0", from: "2.0");

            var plan = Plan(release, [M(0, "2.0", 3), M(0, "1.0", 7)], Start.AddHours(1), [release, next]);

            Assert.Equal("rolled-back", plan.State);
            Assert.Null(plan.AfterFrom);
            Assert.Null(plan.FinalAt);
        }

        [Fact]
        public void Superseded_by_other_version_before_half()
        {
            var release = Rel(from: "1.0", to: "2.0");
            var next = Rel(Start.AddMinutes(20), to: "3.0", from: "2.0");

            var plan = Plan(release, [M(0, "2.0", 3), M(0, "1.0", 7)], Start.AddHours(1), [release, next]);

            Assert.Equal("superseded", plan.State);
        }

        [Fact]
        public void A_release_without_from_version_is_never_rolled_back()
        {
            var release = Rel(from: null);
            var next = Rel(Start.AddMinutes(20), to: "1.0", from: "2.0");

            Assert.Equal("superseded", Plan(release, [M(0, "2.0", 3), M(0, "1.0", 7)], Start.AddHours(1), [release, next]).State);
        }

        [Fact]
        public void Half_then_rollback_inside_after_window_lists_after_overlap()
        {
            var release = Rel();
            var next = Rel(Start.AddMinutes(10), to: "1.0", from: "2.0");

            var plan = Plan(release, Half(), Start.AddMinutes(20), [release, next]);

            Assert.Equal("open", plan.State);
            var overlap = Assert.Single(plan.Overlaps);
            Assert.Equal(new ComparisonOverlap("after", next.Id, "1.0", next.StartedAt, null), overlap);
        }

        [Fact]
        public void Before_window_overlapping_earlier_rollout_lists_it_unshrunk()
        {
            var release = Rel();
            var earlier = Rel(Start.AddMinutes(-50), to: "1.0", from: "0.9", completed: Start.AddMinutes(-20));
            var ended = Rel(Start.AddMinutes(-120), to: "0.9", from: "0.8", completed: Start.AddMinutes(-30));
            var open = Rel(Start.AddMinutes(-25), to: "0.95", from: "0.9");

            var plan = Plan(release, Half(), Start.AddMinutes(5), [ended, earlier, release, open]);

            Assert.Equal(
                [new ComparisonOverlap("before", earlier.Id, "1.0", Start.AddMinutes(-50), Start.AddMinutes(-20)),
                 new ComparisonOverlap("before", open.Id, "0.95", Start.AddMinutes(-25), null)],
                plan.Overlaps);
        }

        [Fact]
        public void Overlap_intervals_are_half_open_at_window_edges()
        {
            var release = Rel();
            var endsAtBeforeFrom = Rel(Start.AddMinutes(-90), to: "0.8", from: "0.7", completed: Start.AddMinutes(-30));
            var startsAtAfterTo = Rel(Start.AddMinutes(30), to: "3.0", from: "2.0");
            var startsJustBeforeAfterTo = Rel(Start.AddMinutes(30).AddTicks(-1), to: "3.0", from: "2.0");

            Assert.Empty(Plan(release, Half(), Start.AddMinutes(5), [endsAtBeforeFrom, release, startsAtAfterTo]).Overlaps);
            Assert.Single(Plan(release, Half(), Start.AddMinutes(5), [endsAtBeforeFrom, release, startsJustBeforeAfterTo]).Overlaps);
        }

        [Fact]
        public void Horizon_capped_at_24h_and_next_release()
        {
            var release = Rel(Start.AddSeconds(42));
            var floor = Start;

            Assert.Equal((floor, Start.AddHours(1)), ComparisonPlanner.RolloutRange(release, [release], Start.AddHours(1)));
            Assert.Equal((floor, Start.AddSeconds(42).AddHours(24)), ComparisonPlanner.RolloutRange(release, [release], Start.AddDays(3)));

            var next = Rel(Start.AddHours(2), to: "3.0", from: "2.0");
            Assert.Equal((floor, Start.AddHours(2)), ComparisonPlanner.RolloutRange(release, [release, next], Start.AddDays(3)));
            Assert.Equal((floor, Start.AddHours(1)), ComparisonPlanner.RolloutRange(release, [release, next], Start.AddHours(1)));

            var late = Rel(Start.AddHours(30), to: "3.0", from: "2.0");
            Assert.Equal((floor, Start.AddSeconds(42).AddHours(24)), ComparisonPlanner.RolloutRange(release, [release, late], Start.AddDays(3)));
        }

        [Fact]
        public void Start_with_fractional_seconds_floors_to_second()
        {
            var started = Start.AddSeconds(12).AddTicks(7_000_000 - 1);

            var plan = Plan(Rel(started), Half(), Start.AddMinutes(5));

            var s = Start.AddSeconds(12);
            Assert.Equal(s, plan.BeforeTo);
            Assert.Equal(s, plan.HalfAt);
            Assert.Equal(TimeSpan.Zero, plan.BeforeTo.Offset);
            Assert.Equal(0, plan.BeforeFrom.Ticks % TimeSpan.TicksPerSecond);
            Assert.Equal(Start, ComparisonPlanner.RolloutRange(Rel(started), [], Start.AddHours(1)).From);
        }

        [Theory]
        [InlineData(15)]
        [InlineData(30)]
        [InlineData(60)]
        [InlineData(360)]
        public void Windows_half_open_and_equal_length(int minutes)
        {
            var window = TimeSpan.FromMinutes(minutes);

            var plan = Plan(Rel(), Half(), Start.AddDays(1), window: window);

            Assert.Equal(Start, plan.BeforeTo);
            Assert.Equal(window, plan.BeforeTo - plan.BeforeFrom);
            Assert.Equal(plan.HalfAt, plan.AfterFrom);
            Assert.Equal(window, plan.AfterTo - plan.AfterFrom);
            Assert.True(plan.BeforeTo <= plan.AfterFrom);
        }

        [Fact]
        public void Open_until_finalAt_then_closed()
        {
            var finalAt = Start.AddMinutes(35);

            var open = Plan(Rel(), Half(), finalAt.AddTicks(-1));
            var closed = Plan(Rel(), Half(), finalAt);

            Assert.Equal(finalAt, open.FinalAt);
            Assert.Equal("open", open.State);
            Assert.Equal("closed", closed.State);
            Assert.Equal(finalAt, closed.FinalAt);
        }

        [Fact]
        public void Closed_beats_a_later_rollback()
        {
            var release = Rel();
            var next = Rel(Start.AddMinutes(10), to: "1.0", from: "2.0");

            Assert.Equal("closed", Plan(release, Half(), Start.AddHours(2), [release, next]).State);
        }

        [Theory]
        [InlineData("errorRate", 15, 500)]
        [InlineData("errorRate", 360, 500)]
        [InlineData("latencyP95", 30, 200)]
        [InlineData("throughput", 15, 8)]
        [InlineData("throughput", 30, 15)]
        [InlineData("throughput", 60, 30)]
        [InlineData("throughput", 360, 180)]
        public void Minimums_per_signal_and_window(string signal, int minutes, int expected)
        {
            var window = TimeSpan.FromMinutes(minutes);
            Assert.Equal(expected, ComparisonPlanner.MinimumSamples(signal, window));

            Assert.Equal("ready", ComparisonPlanner.RowState("closed", (1, expected), (1, expected), expected));
            Assert.Equal("insufficient", ComparisonPlanner.RowState("closed", (1, expected), (1, expected - 1), expected));
            Assert.Equal("insufficient", ComparisonPlanner.RowState("closed", (1, expected - 1), (1, expected), expected));
        }

        [Fact]
        public void Unknown_signal_is_rejected()
            => Assert.Throws<ArgumentOutOfRangeException>(() => ComparisonPlanner.MinimumSamples("saturation", W30));

        [Fact]
        public void Row_state_order()
        {
            (double, long)? enough = (1, 1000);

            Assert.Equal("no-data", ComparisonPlanner.RowState("waiting-half", null, null, 500));
            Assert.Equal("no-data", ComparisonPlanner.RowState("rolled-back", null, null, 500));
            foreach (var state in new[] { "waiting-half", "stalled", "open" })
            {
                Assert.Equal("pending", ComparisonPlanner.RowState(state, enough, enough, 500));
                Assert.Equal("pending", ComparisonPlanner.RowState(state, enough, null, 500));
            }
            foreach (var state in new[] { "rolled-back", "superseded" })
            {
                Assert.Equal("insufficient", ComparisonPlanner.RowState(state, enough, null, 500));
            }
            Assert.Equal("insufficient", ComparisonPlanner.RowState("closed", null, enough, 500));
            Assert.Equal("ready", ComparisonPlanner.RowState("closed", enough, enough, 500));
        }

        [Theory]
        [InlineData(null, 30)]
        [InlineData("15m", 15)]
        [InlineData("30m", 30)]
        [InlineData("1h", 60)]
        [InlineData("6h", 360)]
        public void Window_tokens(string? token, int minutes)
        {
            Assert.True(ComparisonPlanner.TryParseWindow(token, out var window));
            Assert.Equal(TimeSpan.FromMinutes(minutes), window);
        }

        [Theory]
        [InlineData("30M")]
        [InlineData(" 30m")]
        [InlineData("30m ")]
        [InlineData("60m")]
        [InlineData("1800s")]
        [InlineData("")]
        [InlineData("15m,1h")]
        [InlineData("6H")]
        public void Window_tokens_reject_everything_else(string token)
            => Assert.False(ComparisonPlanner.TryParseWindow(token, out _));
    }
}
