using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Releases
{
    /// <summary>A Deployment or Version change that names a service, an environment key and the version it moved to.</summary>
    internal sealed record ReleaseChange(Guid Id, Guid ServiceId, string Environment, string? FromVersion, string ToVersion, DateTimeOffset OccurredAt);

    /// <summary>An active instance of a service in an environment (by key), and the version it reports.</summary>
    internal sealed record ReleaseInstance(Guid ServiceId, string Environment, string? Version, DateTimeOffset FirstSeen);

    /// <summary>
    /// Groups changes into releases: a consecutive run, in time order, of changes with the same service, environment key (case-insensitive) and target version
    /// (ordinal). A run's id is its smallest change id, so a late event joining the run doesn't rename it. Only the newest run of a service and environment is
    /// still being rolled out: it carries the instance counts. An older run was superseded, and counts none.
    /// </summary>
    internal static class ReleaseGrouping
    {
        public static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(30);

        public static List<Release> Build(IEnumerable<ReleaseChange> changes, IReadOnlyCollection<ReleaseInstance> instances, DateTimeOffset now)
        {
            var releases = new List<Release>();
            foreach (var group in changes.GroupBy(c => (c.ServiceId, Environment: c.Environment.ToLowerInvariant())))
            {
                var runs = Runs(group.OrderBy(c => c.OccurredAt).ThenBy(c => c.Id));
                var current = instances.Where(i => i.ServiceId == group.Key.ServiceId && string.Equals(i.Environment, group.Key.Environment, StringComparison.OrdinalIgnoreCase)).ToList();
                for (var i = 0; i < runs.Count; i++)
                {
                    var run = runs[i];
                    var (first, to) = (run[0], run[0].ToVersion);
                    var id = run.Min(c => c.Id);
                    if (i < runs.Count - 1)
                    {
                        var state = first.FromVersion is not null && string.Equals(runs[i + 1][0].ToVersion, first.FromVersion, StringComparison.Ordinal) ? "rolled-back" : "complete";
                        releases.Add(new Release(id, group.Key.ServiceId, group.Key.Environment, first.FromVersion, to, first.OccurredAt, null, 0, 0, state));
                        continue;
                    }
                    var onNew = current.Where(c => string.Equals(c.Version, to, StringComparison.Ordinal)).ToList();
                    if (onNew.Count == current.Count)
                    {
                        var completed = onNew.Select(c => c.FirstSeen).Append(first.OccurredAt).Max();
                        releases.Add(new Release(id, group.Key.ServiceId, group.Key.Environment, first.FromVersion, to, first.OccurredAt, completed, onNew.Count, current.Count, "complete"));
                    }
                    else
                    {
                        var state = now - first.OccurredAt > StallAfter ? "stalled" : "rolling";
                        releases.Add(new Release(id, group.Key.ServiceId, group.Key.Environment, first.FromVersion, to, first.OccurredAt, null, onNew.Count, current.Count, state));
                    }
                }
            }
            return releases;
        }

        private static List<List<ReleaseChange>> Runs(IEnumerable<ReleaseChange> ordered)
        {
            var runs = new List<List<ReleaseChange>>();
            foreach (var change in ordered)
            {
                if (runs.Count > 0 && string.Equals(runs[^1][0].ToVersion, change.ToVersion, StringComparison.Ordinal))
                {
                    runs[^1].Add(change);
                }
                else
                {
                    runs.Add([change]);
                }
            }
            return runs;
        }
    }
}
