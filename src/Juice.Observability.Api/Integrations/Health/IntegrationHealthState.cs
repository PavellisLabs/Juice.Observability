using System.Diagnostics.Metrics;
using Juice.Observability.Data;

namespace Juice.Observability.Api.Integrations.Health
{
    /// <summary>
    /// The integration metrics (decision 9) and what the worker keeps in memory between passes. The instance label is the id (N format), never the name.
    /// Freshness is read from memory, which each pass replaces (so a deleted instance's series ends); cardinality is bounded by the instances per tenant.
    /// </summary>
    internal sealed class IntegrationHealthState : IDisposable
    {
        private readonly Meter _meter = new(WorkerPulse.MeterName);
        private readonly Counter<long> _runs;
        private readonly Counter<long> _failures;
        private readonly Counter<long> _sinkWrites;
        private readonly TimeProvider _clock;
        private volatile Dictionary<Guid, (string Plugin, DateTimeOffset LastSuccess)> _freshness = [];
        private int _conflictLogged;

        public IntegrationHealthState(TimeProvider clock)
        {
            _clock = clock;
            _runs = _meter.CreateCounter<long>("juice.integration.runs", "{run}", "Integration runs by plugin, instance and outcome");
            _failures = _meter.CreateCounter<long>("juice.integration.failures", "{failure}", "Failed integration runs by plugin, instance and reason");
            _sinkWrites = _meter.CreateCounter<long>("juice.integration.sink.writes", "{write}", "Writes of a plugin's collection sinks by plugin, instance, sink and result");
            _meter.CreateObservableGauge("juice.integration.freshness", Observe, "s", "Seconds since an instance last collected");
        }

        private sealed class Entry(int version, CancellationTokenSource cts)
        {
            public volatile Task? Plugin;
            public int Version { get; } = version;
            public CancellationTokenSource Cts { get; } = cts;
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Entry> _running = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> _started = new();

        /// <summary>
        /// Takes the instance for a run on this replica, or says it is still taken: its previous run, or the plugin call of it, hasn't finished. A plugin that
        /// ignores its cancellation token keeps its instance taken after the run timed out, so it is never called twice at once. The run gets a token of its
        /// own, linked to <paramref name="lease"/>, that <see cref="Cancel"/> or a pass that finds the instance changed cancels.
        /// </summary>
        public bool TryBegin(Guid id, int version, CancellationToken lease, out CancellationToken token)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(lease);
            if (_running.TryAdd(id, new Entry(version, cts)))
            {
                token = cts.Token;
                return true;
            }
            cts.Dispose();
            token = default;
            return false;
        }

        /// <summary>The runs in flight on this replica and the version of the instance each began with.</summary>
        public IReadOnlyList<(Guid Id, int Version)> InFlight() => [.. _running.Select(r => (r.Key, r.Value.Version))];

        /// <summary>Cancels the run of an instance an admin has just disabled or changed (a no-op when none is running here).</summary>
        public void Cancel(Guid id)
        {
            if (_running.TryGetValue(id, out var entry))
            {
                try
                {
                    entry.Cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private void Release(Guid id)
        {
            if (_running.TryRemove(id, out var entry))
            {
                Interlocked.Increment(ref _runsEnded);
                entry.Cts.Dispose();
            }
        }

        /// <summary>The plugin call of a run that began: the instance stays taken until it ends, whatever the run did meanwhile.</summary>
        public void Attach(Guid id, Task plugin)
        {
            if (_running.TryGetValue(id, out var entry))
            {
                entry.Plugin = plugin;
            }
        }

        /// <summary>The run ended: the instance is free once its plugin call has ended too.</summary>
        public void End(Guid id)
        {
            if (!_running.TryGetValue(id, out var entry))
            {
                return;
            }
            if (entry.Plugin is { IsCompleted: false } plugin)
            {
                _ = plugin.ContinueWith(t =>
                {
                    _ = t.Exception;
                    Release(id);
                }, TaskScheduler.Default);
            }
            else
            {
                Release(id);
            }
        }

        /// <summary>Remembers a started run until it ends (what <see cref="WhenRunsDoneAsync"/> waits for).</summary>
        public void Track(Task run)
        {
            // What the set holds, and WhenRunsDoneAsync waits for, is a task that completes only after the run has left the set: waiting on the run's own
            // task could return before its removal ran (a continuation queued to the pool), leaving HasRuns true for a moment after "all runs done".
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _started.TryAdd(done.Task, 0);
            _ = run.ContinueWith(t =>
            {
                _ = t.Exception;
                // Counted before the run leaves the set, so a pass that reads the runs in flight first and the count second, and finds no run, always sees the count move.
                Interlocked.Increment(ref _runsEnded);
                _started.TryRemove(done.Task, out _);
                done.SetResult();
            }, TaskScheduler.Default);
        }

        private long _runsEnded;

        /// <summary>
        /// How many runs have ended on this replica (and how many instances freed after a plugin outlived its run). A pass reads it before each iteration: a
        /// change since means an instance may have become free or due meanwhile (an admin's change stops a run and makes the instance due), so one more
        /// iteration is owed, whether or not any run is still in flight.
        /// </summary>
        public long RunsEnded => Interlocked.Read(ref _runsEnded);

        private CancellationTokenSource _lease = new();
        private readonly object _leaseGate = new();

        /// <summary>
        /// Cancelled when this replica's lease is lost or retaken, and when the host stops: what every run is linked to. It lives with the worker, since a
        /// pass's own lease token is gone when the pass returns.
        /// </summary>
        public CancellationToken RunToken
        {
            get
            {
                lock (_leaseGate)
                {
                    return _lease.Token;
                }
            }
        }

        /// <summary>Cancels the runs in flight; the next ones get a new token.</summary>
        public void CancelRuns()
        {
            CancellationTokenSource old;
            lock (_leaseGate)
            {
                old = _lease;
                _lease = new CancellationTokenSource();
            }
            try
            {
                old.Cancel();
            }
            finally
            {
                old.Dispose();
            }
        }

        /// <summary>A run is in flight.</summary>
        public bool HasRuns => !_started.IsEmpty;

        private SemaphoreSlim? _slots;

        /// <summary>The runs at once across passes (<c>MaxConcurrentRuns</c>), shared by every pass of this replica.</summary>
        public SemaphoreSlim Slots(int max) => _slots ?? Interlocked.CompareExchange(ref _slots, new SemaphoreSlim(Math.Max(1, max)), null) ?? _slots!;

        /// <summary>Where the references' purge got to on this replica (when it last ran, and its two cursors).</summary>
        public SweepState Sweep { get; } = new();

        /// <summary>The runs started so far have ended. For tests and a clean stop; a pass never waits for its runs.</summary>
        public Task WhenRunsDoneAsync() => Task.WhenAll(_started.Keys.ToArray());

        /// <summary>True once the integration rule is known to exist as the platform's (cleared when the lease is retaken).</summary>
        public volatile bool RuleReady;

        /// <summary>True the first time it is asked, once per process: a non-platform rule holding the key is logged once.</summary>
        public bool FirstConflict() => Interlocked.Exchange(ref _conflictLogged, 1) == 0;

        public void Run(string plugin, Guid instance, string outcome, IntegrationFailure failure)
        {
            var id = instance.ToString("N");
            _runs.Add(1, new("plugin", plugin), new("instance", id), new("outcome", outcome));
            // The failures counter counts failed runs only: a partial run names what limited it, but isn't a failure.
            if (failure != IntegrationFailure.None && outcome == "failed")
            {
                _failures.Add(1, new("plugin", plugin), new("instance", id), new("reason", failure.ToString().ToLowerInvariant()));
            }
        }

        /// <summary>
        /// A sink write or a commit's result: <c>accepted</c>, <c>invalid</c>, <c>not_declared</c>, <c>over_limit</c>, <c>closed</c> (the call), <c>unresolved</c> and
        /// <c>committed</c> (the commit). The instance label is the id (N format), never the name.
        /// </summary>
        public void SinkWrite(string plugin, Guid instance, string sink, string result, long count = 1)
        {
            if (count > 0)
            {
                _sinkWrites.Add(count, new("plugin", plugin), new("instance", instance.ToString("N")), new("sink", sink), new("result", result));
            }
        }

        /// <summary>The instances' last successes, replacing every earlier one: what is no longer there stops being reported.</summary>
        public void Replace(IEnumerable<(Guid Id, string Plugin, DateTimeOffset? LastSuccess)> instances)
            => _freshness = instances.Where(i => i.LastSuccess is not null).ToDictionary(i => i.Id, i => (i.Plugin, i.LastSuccess!.Value));

        public void Succeeded(Guid id, string plugin, DateTimeOffset at)
        {
            var copy = new Dictionary<Guid, (string, DateTimeOffset)>(_freshness) { [id] = (plugin, at) };
            _freshness = copy;
        }

        private IEnumerable<Measurement<double>> Observe()
        {
            var now = _clock.GetUtcNow();
            foreach (var (id, entry) in _freshness)
            {
                yield return new Measurement<double>(Math.Max(0, (now - entry.LastSuccess).TotalSeconds), new("plugin", entry.Plugin), new("instance", id.ToString("N")));
            }
        }

        public void Dispose() => _meter.Dispose();
    }
}
