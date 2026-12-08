using Juice.Observability.Api;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>
    /// A module's interactive read (<see cref="TelemetryScope.QueryInteractiveAsync{T}"/>, A3): an API read, so it takes the API slot and limits and a busy store
    /// is a typed exception the module answers 503; <see cref="TelemetryScope.QueryAsync{T}"/> is the unchanged worker path.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class InteractiveScopeTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static Task<ModuleTestHost> HostAsync(ScratchDatabase database, Dictionary<string, string?> extra)
        {
            var settings = new Dictionary<string, string?>();
            settings["ClickHouse:ConnectionString"] = LocalStack.ClickHouseReader;
            settings["ClickHouse:CaFile"] = LocalStack.CaFile;
            foreach (var (key, value) in extra)
            {
                settings[key] = value;
            }
            return ModuleTestHost.StartAsync(b => { b.AddObservabilityModule<CapacityStub>(); }, database, hostedServices: false, settings);
        }

        private static async Task<TelemetryScope> ScopeAsync(IServiceScope scope)
            => await scope.ServiceProvider.GetRequiredKeyedService<ITelemetryScopes>("capacity")
                .EnvironmentAsync(null, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, 100, Ct);

        private const string Limit = "LIMIT {limit:UInt32}";

        // The scope's predicate rides in a subquery, so the text carries it whole while the query needs no table of its own.
        private static string Inside(string where) => $"(SELECT count() FROM otel.otel_traces WHERE {where}) >= 0";

        private static string Slow(string where)
            => $"SELECT sum(sleepEachRow(0.5)) FROM numbers(6) WHERE {Inside(where)} {Limit} SETTINGS max_block_size = 1";

        private const string Settings = "toInt64(getSetting('max_execution_time')) * 1000 + toInt64(getSetting('max_threads'))";

        [Fact]
        public async Task An_interactive_read_takes_the_api_slot_and_limits_and_the_old_path_does_not()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database, new()
            {
                ["ClickHouse:Api:MaxConcurrent"] = "1",
                ["ClickHouse:Api:QueueTimeout"] = "00:00:00",
                ["ClickHouse:Api:MaxExecutionSeconds"] = "7",
                ["ClickHouse:Api:MaxThreads"] = "3",
            });
            await using var scope = host.App.Services.CreateAsyncScope();
            var telemetry = await ScopeAsync(scope);
            var where = telemetry.Where("Timestamp");

            // The API's settings, not the profile's.
            var query = $"SELECT {Settings} FROM system.one WHERE {Inside(where)} {Limit}";
            Assert.Equal([7003L], await telemetry.QueryInteractiveAsync(query, r => Convert.ToInt64(r.GetValue(0)), Ct));
            Assert.NotEqual([7003L], await telemetry.QueryAsync(query, r => Convert.ToInt64(r.GetValue(0)), Ct));

            var held = Task.Run(() => telemetry.QueryInteractiveAsync(Slow(where), r => 1L, Ct), Ct);
            await Task.Delay(500, Ct);

            // The only slot is taken: another interactive read is busy, the worker path is not held back, and the slot returns.
            var busy = await Assert.ThrowsAsync<ScopedQueryBusyException>(() => telemetry.QueryInteractiveAsync(query, r => 1L, Ct));
            Assert.Equal(TimeSpan.FromSeconds(5), busy.RetryAfter);
            Assert.IsType<TelemetryBusyException>(busy.InnerException);
            Assert.Single(await telemetry.QueryAsync(query, r => 1L, Ct));
            await held;
            Assert.Single(await telemetry.QueryInteractiveAsync(query, r => 1L, Ct));
        }

        [Fact]
        public async Task A_busy_code_from_clickhouse_is_the_typed_exception_and_the_worker_path_keeps_the_raw_one()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            // max_execution_time 1 s: a query that sleeps longer is cut by ClickHouse (code 159).
            await using var host = await HostAsync(database, new() { ["ClickHouse:Api:MaxExecutionSeconds"] = "1" });
            await using var scope = host.App.Services.CreateAsyncScope();
            var telemetry = await ScopeAsync(scope);
            var where = telemetry.Where("Timestamp");
            var slow = Slow(where);

            var busy = await Assert.ThrowsAsync<ScopedQueryBusyException>(() => telemetry.QueryInteractiveAsync(slow, r => 1L, Ct));
            Assert.IsType<TelemetryBusyException>(busy.InnerException);
            // The old path: no API limit applies (the reader profile's 60 s), so the same query finishes.
            Assert.Single(await telemetry.QueryAsync(slow, r => 1L, Ct));
        }

        [Fact]
        public async Task The_busy_exception_maps_to_the_core_503_body()
        {
            var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider() };
            http.Response.Body = new MemoryStream();

            await new ScopedQueryBusyException("busy").ToResult().ExecuteAsync(http);

            Assert.Equal(StatusCodes.Status503ServiceUnavailable, http.Response.StatusCode);
            Assert.Equal("5", http.Response.Headers.RetryAfter.ToString());
            http.Response.Body.Position = 0;
            var body = await new StreamReader(http.Response.Body).ReadToEndAsync(Ct);
            Assert.Contains(ScopedQueryBusyException.Title, body);
            Assert.Contains(ScopedQueryBusyException.Detail, body);
            // The core's own handler answers with the same text and retry.
            Assert.Equal(Api.TelemetryStoreExceptionHandler.BusyRetrySeconds, (int)new ScopedQueryBusyException("x").RetryAfter.TotalSeconds);
        }
    }
}
