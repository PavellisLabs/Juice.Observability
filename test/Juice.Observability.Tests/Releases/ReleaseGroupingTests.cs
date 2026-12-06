using Juice.Observability.Api.Releases;

namespace Juice.Observability.Tests.Releases
{
    /// <summary>Phase 3a A: how changes become releases. Pure: no database, no clock but the one passed in.</summary>
    [Trait("Milestone", "P3a-A")]
    public sealed class ReleaseGroupingTests
    {
        private static readonly Guid Service = Guid.NewGuid();
        private static readonly DateTimeOffset Start = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

        private static ReleaseChange Change(int minute, string? from, string to, string environment = "production", Guid? id = null, Guid? service = null)
            => new(id ?? Guid.CreateVersion7(Start.AddMinutes(minute)), service ?? Service, environment, from, to, Start.AddMinutes(minute));

        private static ReleaseInstance Instance(string? version, int minute = 0, string environment = "production", Guid? service = null)
            => new(service ?? Service, environment, version, Start.AddMinutes(minute));

        private static IEnumerable<ReleaseInstance> Instances(string version, int count, int minute = 0) => Enumerable.Range(0, count).Select(i => Instance(version, minute + i));

        [Fact]
        public void Groups_pipeline_and_telemetry_changes_into_one_release()
        {
            var releases = ReleaseGrouping.Build([Change(0, "1.0", "2.0"), Change(2, "1.0", "2.0"), Change(4, "1.0", "2.0")], [.. Instances("2.0", 3, 1)], Start.AddMinutes(10));

            var release = Assert.Single(releases);
            Assert.Equal(("1.0", "2.0", "complete", 3, 3), (release.FromVersion, release.ToVersion, release.State, release.InstancesOnNew, release.InstancesTotal));
            Assert.Equal(Start, release.StartedAt);
            Assert.Equal(Start.AddMinutes(3), release.CompletedAt);
        }

        [Fact]
        public void A_run_far_in_the_past_is_judged_by_the_next_run_not_by_todays_instances()
        {
            var now = Start.AddDays(100);
            var changes = new[] { Change(0, "1.0", "2.0"), Change(90 * 24 * 60, "2.0", "1.0") };

            var releases = ReleaseGrouping.Build(changes, [Instance("1.0")], now).OrderBy(r => r.StartedAt).ToList();
            Assert.Equal(["rolled-back", "complete"], releases.Select(r => r.State));
            // Without the later change the old run would read stalled against today's instance.
            Assert.Equal("stalled", Assert.Single(ReleaseGrouping.Build([changes[0]], [Instance("1.0")], now)).State);
        }

        [Fact]
        public void Env_key_matches_case_insensitively()
        {
            var releases = ReleaseGrouping.Build([Change(0, "1.0", "2.0", "Production"), Change(1, "1.0", "2.0", "production")], [Instance("2.0", environment: "PRODUCTION")], Start.AddMinutes(5));

            var release = Assert.Single(releases);
            Assert.Equal(("production", 1, 1), (release.Environment, release.InstancesOnNew, release.InstancesTotal));
        }

        [Fact]
        public void Environments_and_services_are_separate_releases()
        {
            var other = Guid.NewGuid();
            var releases = ReleaseGrouping.Build([Change(0, "1.0", "2.0"), Change(0, "1.0", "2.0", "staging"), Change(0, "1.0", "2.0", service: other)], [], Start.AddMinutes(1));
            Assert.Equal(3, releases.Count);
        }

        [Fact]
        public void Version_compare_is_exact()
        {
            var releases = ReleaseGrouping.Build([Change(0, null, "v1.2"), Change(1, "v1.2", "1.2")], [Instance("1.2")], Start.AddMinutes(5));

            Assert.Equal(["v1.2", "1.2"], releases.OrderBy(r => r.StartedAt).Select(r => r.ToVersion));
            // An instance on 1.2 isn't on v1.2, and 1.2 differs from 1.2.0.
            Assert.Equal(["complete", "complete"], releases.OrderBy(r => r.StartedAt).Select(r => r.State));
            Assert.Equal(1, releases.Single(r => r.ToVersion == "1.2").InstancesOnNew);
            Assert.Equal(0, releases.Single(r => r.ToVersion == "v1.2").InstancesOnNew);
        }

        [Fact]
        public void Version_compare_is_case_sensitive()
            => Assert.Equal(2, ReleaseGrouping.Build([Change(0, null, "1.0-RC1"), Change(1, "1.0-RC1", "1.0-rc1")], [], Start.AddMinutes(5)).Count);

        [Fact]
        public void Rollback_marks_previous_rolled_back()
        {
            var releases = ReleaseGrouping.Build([Change(0, "1.0", "2.0"), Change(10, "2.0", "1.0")], [.. Instances("1.0", 2)], Start.AddMinutes(20)).OrderBy(r => r.StartedAt).ToList();

            Assert.Equal(["rolled-back", "complete"], releases.Select(r => r.State));
            Assert.Equal(("1.0", "2.0"), (releases[1].ToVersion, releases[1].FromVersion));
        }

        [Fact]
        public void A_move_forward_again_is_complete_not_rolled_back()
        {
            var releases = ReleaseGrouping.Build([Change(0, "1.0", "2.0"), Change(10, "2.0", "3.0")], [.. Instances("3.0", 2)], Start.AddMinutes(20)).OrderBy(r => r.StartedAt).ToList();
            Assert.Equal(["complete", "complete"], releases.Select(r => r.State));
        }

        [Fact]
        public void Stalled_after_30min()
        {
            ReleaseInstance[] mixed = [Instance("2.0"), Instance("1.0")];
            var change = new[] { Change(0, "1.0", "2.0") };

            Assert.Equal("rolling", Assert.Single(ReleaseGrouping.Build(change, mixed, Start.AddMinutes(30))).State);
            var stalled = Assert.Single(ReleaseGrouping.Build(change, mixed, Start.AddMinutes(31)));
            Assert.Equal(("stalled", 1, 2), (stalled.State, stalled.InstancesOnNew, stalled.InstancesTotal));
            Assert.Null(stalled.CompletedAt);
        }

        [Fact]
        public void Superseded_run_counts_zero()
        {
            // Both runs see the same instances today: only the newest run counts them.
            var releases = ReleaseGrouping.Build([Change(0, "1.0", "2.0"), Change(10, "2.0", "3.0")], [.. Instances("3.0", 4)], Start.AddMinutes(11)).OrderBy(r => r.StartedAt).ToList();

            Assert.Equal((0, 0), (releases[0].InstancesOnNew, releases[0].InstancesTotal));
            Assert.Null(releases[0].CompletedAt);
            Assert.Equal((4, 4), (releases[1].InstancesOnNew, releases[1].InstancesTotal));
        }

        [Fact]
        public void Id_stable_when_late_event_joins_run()
        {
            var first = Change(0, "1.0", "2.0");
            var before = ReleaseGrouping.Build([first, Change(3, "1.0", "2.0")], [], Start.AddMinutes(5)).Single();
            // A late event: backdated, recorded afterwards, so its id is the newest.
            var late = new ReleaseChange(Guid.CreateVersion7(Start.AddMinutes(30)), Service, "production", "1.0", "2.0", Start.AddMinutes(1));
            var after = ReleaseGrouping.Build([first, Change(3, "1.0", "2.0"), late], [], Start.AddMinutes(40)).Single();

            Assert.Equal((first.Id, first.Id), (before.Id, after.Id));
            Assert.Equal(before.StartedAt, after.StartedAt);
        }

        [Fact]
        public void Mixed_version_rollout_makes_one_release_not_flip_flops()
        {
            // The reconciler records a change only when an instance announces a version: instances alternating between the two versions add none.
            var releases = ReleaseGrouping.Build([Change(0, "1.0", "2.0")], [Instance("2.0", 1), Instance("1.0"), Instance("2.0", 2), Instance("1.0")], Start.AddMinutes(5));

            var release = Assert.Single(releases);
            Assert.Equal(("rolling", 2, 4), (release.State, release.InstancesOnNew, release.InstancesTotal));
        }

        [Fact]
        public void No_instances_is_complete_at_its_start()
        {
            var release = Assert.Single(ReleaseGrouping.Build([Change(0, null, "2.0")], [], Start.AddHours(5)));
            Assert.Equal(("complete", 0, 0), (release.State, release.InstancesOnNew, release.InstancesTotal));
            Assert.Equal(Start, release.CompletedAt);
        }

        [Fact]
        public void Complete_is_dated_by_the_latest_instance_on_the_new_version_and_never_before_the_start()
        {
            var release = Assert.Single(ReleaseGrouping.Build([Change(10, "1.0", "2.0")], [Instance("2.0", 3), Instance("2.0", 14)], Start.AddMinutes(30)));
            Assert.Equal(Start.AddMinutes(14), release.CompletedAt);
            Assert.Equal(Start.AddMinutes(10), Assert.Single(ReleaseGrouping.Build([Change(10, "1.0", "2.0")], [Instance("2.0", 3)], Start.AddMinutes(30))).CompletedAt);
        }

        [Fact]
        public void Twenty_rolling_releases_of_fifty_instances_group_fast()
        {
            var services = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToList();
            var changes = services.Select((s, i) => Change(i, "1.0", "2.0", service: s)).ToList();
            var instances = services.SelectMany(s => Enumerable.Range(0, 50).Select(i => Instance(i < 25 ? "2.0" : "1.0", i, service: s))).ToList();

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var releases = ReleaseGrouping.Build(changes, instances, Start.AddMinutes(25));
            watch.Stop();

            Assert.All(releases, r => Assert.Equal(("rolling", 25, 50), (r.State, r.InstancesOnNew, r.InstancesTotal)));
            Assert.Equal(20, releases.Count);
            Assert.InRange(watch.ElapsedMilliseconds, 0, 500);
        }
    }
}
