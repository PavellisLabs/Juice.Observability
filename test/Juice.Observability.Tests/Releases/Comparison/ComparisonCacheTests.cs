using Juice.Observability.Api.Releases.Comparison;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Tests.Releases.Comparison
{
    /// <summary>Phase 2b B: the per-replica cache of comparisons, with no stack.</summary>
    [Trait("Milestone", "P2b-B")]
    public sealed class ComparisonCacheTests
    {
        private sealed class Clock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private static readonly TimeSpan Window = TimeSpan.FromMinutes(30);

        private static ReleaseComparison Of(string state)
        {
            var at = DateTimeOffset.UnixEpoch;
            return new ReleaseComparison(EvidenceRef.Of("release", Guid.Empty), "30m", state, null, "all-instances", new ComparisonSpan(at, at), null, null, [], [], false);
        }

        private sealed class Counter(string state)
        {
            public int Calls;
            public Task<ReleaseComparison?> Compute() { Interlocked.Increment(ref Calls); return Task.FromResult<ReleaseComparison?>(Of(state)); }
        }

        [Fact]
        public async Task Closed_cached_1h_open_never_kept()
        {
            var clock = new Clock(DateTimeOffset.UnixEpoch.AddDays(1));
            var cache = new ComparisonCache(clock);
            var (open, closed) = (new Counter("open"), new Counter("closed"));
            var (tenant, release) = (Guid.NewGuid(), Guid.NewGuid());

            await cache.GetAsync(tenant, release, Window, open.Compute);
            await cache.GetAsync(tenant, release, TimeSpan.FromHours(1), closed.Compute);
            clock.Now += TimeSpan.FromSeconds(1);
            await cache.GetAsync(tenant, release, Window, open.Compute);
            await cache.GetAsync(tenant, release, TimeSpan.FromHours(1), closed.Compute);
            Assert.Equal((2, 1), (open.Calls, closed.Calls));

            clock.Now += TimeSpan.FromMinutes(59);
            await cache.GetAsync(tenant, release, TimeSpan.FromHours(1), closed.Compute);
            Assert.Equal(1, closed.Calls);
            clock.Now += TimeSpan.FromMinutes(2);
            await cache.GetAsync(tenant, release, TimeSpan.FromHours(1), closed.Compute);
            Assert.Equal(2, closed.Calls);
        }

        [Fact]
        public async Task Store_down_not_cached_next_call_recomputes()
        {
            var cache = new ComparisonCache(new Clock(DateTimeOffset.UnixEpoch));
            var (tenant, release) = (Guid.NewGuid(), Guid.NewGuid());
            var calls = 0;

            await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(tenant, release, Window, () => { calls++; return Task.FromException<ReleaseComparison?>(new InvalidOperationException()); }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(tenant, release, Window, () => { calls++; throw new InvalidOperationException(); }));
            Assert.NotNull(await cache.GetAsync(tenant, release, Window, () => { calls++; return Task.FromResult<ReleaseComparison?>(Of("open")); }));

            Assert.Equal(3, calls);
        }

        [Fact]
        public async Task Concurrent_reads_share_one_computation()
        {
            var cache = new ComparisonCache(new Clock(DateTimeOffset.UnixEpoch));
            var (tenant, release) = (Guid.NewGuid(), Guid.NewGuid());
            var gate = new TaskCompletionSource<ReleaseComparison?>();
            var calls = 0;

            var reads = Enumerable.Range(0, 20).Select(_ => Task.Run(() => cache.GetAsync(tenant, release, Window, () => { Interlocked.Increment(ref calls); return gate.Task; }))).ToList();
            await Task.Delay(100, TestContext.Current.CancellationToken);
            gate.SetResult(Of("open"));
            await Task.WhenAll(reads);

            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task A_waiter_still_gets_a_result_when_the_first_caller_cancels()
        {
            var cache = new ComparisonCache(new Clock(DateTimeOffset.UnixEpoch));
            var (tenant, release) = (Guid.NewGuid(), Guid.NewGuid());
            using var first = new CancellationTokenSource();
            var started = new TaskCompletionSource();

            var a = cache.GetAsync(tenant, release, Window, async () => { started.SetResult(); await Task.Delay(Timeout.Infinite, first.Token); return null; }, first.Token);
            await started.Task;
            var b = cache.GetAsync(tenant, release, Window, () => Task.FromResult<ReleaseComparison?>(Of("open")), TestContext.Current.CancellationToken);
            await first.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
            Assert.NotNull(await b);
        }

        [Fact]
        public async Task The_key_starts_with_the_tenant()
        {
            var cache = new ComparisonCache(new Clock(DateTimeOffset.UnixEpoch));
            var (a, b, release) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var counter = new Counter("open");

            await cache.GetAsync(a, release, Window, counter.Compute);
            await cache.GetAsync(b, release, Window, counter.Compute);

            Assert.Equal(2, counter.Calls);
        }
    }
}
