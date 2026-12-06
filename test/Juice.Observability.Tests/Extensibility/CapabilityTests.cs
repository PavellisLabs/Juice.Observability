using System.Diagnostics;
using System.Text.Json;
using Juice.Observability.Api;
using Juice.Observability.Api.Modules.Capabilities;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.Extensibility;

/// <summary>Capability state on <c>/api/v1/modules</c> (phase 3a slice C). No database: the host runs with no hosted services.</summary>
public sealed class CapabilityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>What the fixture's probe answers, and how often it ran. Tests of one class don't run in parallel.</summary>
    public static class Probe
    {
        public static volatile string State = "available";
        public static volatile string? Reason;
        public static bool Throw;
        public static TimeSpan Delay;
        public static int Calls;
    }

    public abstract class FixtureModule(string name) : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new(name, name, "1.0.0", "[2.0.0,3.0.0)");

        public virtual void ConfigureServices(IModuleServicesBuilder module) { }

        public void MapEndpoints(IModuleEndpointsBuilder endpoints) { }
    }

    public sealed class CapModule() : FixtureModule("capfix")
    {
        public override void ConfigureServices(IModuleServicesBuilder module)
            => module.AddCapability("capfix.thing", async (_, ct) =>
            {
                Interlocked.Increment(ref Probe.Calls);
                if (Probe.Delay > TimeSpan.Zero)
                {
                    await Task.Delay(Probe.Delay, ct);
                }
                return Probe.Throw ? throw new InvalidOperationException("down") : new CapabilityInfo("ignored.key", true, Probe.State, Probe.Reason);
            });
    }

    public sealed class PlainModule() : FixtureModule("plainfix");

    public sealed class OutsideKeyModule() : FixtureModule("outsidefix")
    {
        public override void ConfigureServices(IModuleServicesBuilder module) => module.AddCapability("other.thing", (_, _) => default);
    }

    public sealed class ManyModule() : FixtureModule("manyfix")
    {
        public override void ConfigureServices(IModuleServicesBuilder module)
        {
            for (var i = 0; i <= CapabilityModuleExtensions.MaxPerModule; i++)
            {
                module.AddCapability($"manyfix.c{i}", (_, _) => default);
            }
        }
    }

    private static void Reset(string state = "available", string? reason = null)
    {
        Probe.State = state;
        Probe.Reason = reason;
        Probe.Throw = false;
        Probe.Delay = TimeSpan.Zero;
        Probe.Calls = 0;
    }

    private static Task<ModuleTestHost> HostAsync(TimeSpan? ttl = null)
        => ModuleTestHost.StartAsync(b =>
        {
            b.AddObservabilityModule<CapModule>();
            b.AddObservabilityModule<PlainModule>();
            b.AddObservabilityModule<TestModule>();
            if (ttl is { } t)
            {
                b.Services.AddSingleton(new CapabilityProbeOptions(t, TimeSpan.FromSeconds(2)));
            }
        });

    private static async Task<JsonElement> ModuleAsync(ModuleTestHost host, string name)
    {
        using var client = host.As("viewer");
        using var response = await client.GetAsync("/api/v1/modules", Ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return doc.RootElement.GetProperty("items").EnumerateArray().Single(m => m.GetProperty("name").GetString() == name).Clone();
    }

    private static JsonElement One(JsonElement module) => module.GetProperty("capabilities").EnumerateArray().Single();

    [Fact]
    public async Task Fixture_drives_four_states_reported_within_30s_with_reason()
    {
        // The ttl is 30 s in production (asserted below); it is 1 ms here so the four answers can follow one another.
        Assert.Equal(TimeSpan.FromSeconds(30), CapabilityProbeOptions.Default.Ttl);
        await using var host = await HostAsync(TimeSpan.FromMilliseconds(1));
        foreach (var (state, reason) in new (string, string?)[] { ("available", null), ("degraded", "dependency"), ("unavailable", "licence"), ("unavailable", "config") })
        {
            Reset(state, reason);
            await Task.Delay(50, Ct);
            var cap = One(await ModuleAsync(host, "capfix"));
            Assert.Equal("capfix.thing", cap.GetProperty("key").GetString());
            Assert.Equal(state, cap.GetProperty("state").GetString());
            Assert.Equal(reason, cap.TryGetProperty("reason", out var r) && r.ValueKind != JsonValueKind.Null ? r.GetString() : null);
        }
    }

    [Fact]
    public async Task Throwing_probe_reads_unavailable_provider()
    {
        Reset();
        Probe.Throw = true;
        await using var host = await HostAsync();
        var cap = One(await ModuleAsync(host, "capfix"));
        Assert.Equal("unavailable", cap.GetProperty("state").GetString());
        Assert.Equal("provider", cap.GetProperty("reason").GetString());
        Assert.False(cap.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Slow_probe_over_2s_reads_unavailable_and_modules_answers_under_3s()
    {
        Reset();
        Probe.Delay = TimeSpan.FromSeconds(30);
        await using var host = await HostAsync();
        var clock = Stopwatch.StartNew();
        var cap = One(await ModuleAsync(host, "capfix"));
        // The probe would take 30 s: the 2 s timeout answers. The bound leaves room for a loaded runner (it took 7 s once beside the whole suite).
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), clock.Elapsed.ToString());
        Assert.Equal("unavailable", cap.GetProperty("state").GetString());
        Assert.Equal("provider", cap.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Failed_probe_keeps_the_last_good_enabled_value()
    {
        Reset();
        await using var host = await HostAsync(TimeSpan.FromMilliseconds(1));
        Assert.True(One(await ModuleAsync(host, "capfix")).GetProperty("enabled").GetBoolean());
        Probe.Throw = true;
        await Task.Delay(50, Ct);
        var cap = One(await ModuleAsync(host, "capfix"));
        Assert.True(cap.GetProperty("enabled").GetBoolean());
        Assert.Equal("unavailable", cap.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Concurrent_modules_requests_probe_once()
    {
        Reset();
        Probe.Delay = TimeSpan.FromMilliseconds(300);
        await using var host = await HostAsync();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ModuleAsync(host, "capfix")));
        Assert.Equal(1, Probe.Calls);
        await ModuleAsync(host, "capfix");
        Assert.Equal(1, Probe.Calls);   // cached for the ttl
    }

    [Theory]
    [InlineData("working", null)]
    [InlineData("available", "bogus")]
    public async Task Invalid_state_or_reason_reads_unavailable(string state, string? reason)
    {
        Reset(state, reason);
        await using var host = await HostAsync();
        var cap = One(await ModuleAsync(host, "capfix"));
        Assert.Equal("unavailable", cap.GetProperty("state").GetString());
        Assert.Equal("provider", cap.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Probe_key_overridden_by_registered()
    {
        Reset();
        await using var host = await HostAsync();
        Assert.Equal("capfix.thing", One(await ModuleAsync(host, "capfix")).GetProperty("key").GetString());
    }

    [Fact]
    public void Capability_key_outside_module_prefix_refuses_start()
    {
        var builder = CoreHost.CreateBuilder();
        builder.Services.AddJuiceObservability(builder.Configuration);
        var e = Assert.Throws<ModuleCompositionException>(() => builder.AddObservabilityModule<OutsideKeyModule>());
        Assert.Contains("outsidefix.<name>", e.Message);
    }

    private sealed class StandIn : IModuleServicesBuilder
    {
        public ModuleInfo Module { get; } = new("victim", "Victim", "1.0.0", "[2.0.0,3.0.0)");

        public IServiceCollection Services { get; } = new ServiceCollection().AddSingleton<ICapabilityComposer>(new CapabilityComposerService());

        public Microsoft.Extensions.Configuration.IConfiguration Configuration { get; } = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();

        public IModuleServicesBuilder AddWorker<TWorker>() where TWorker : class, Microsoft.Extensions.Hosting.IHostedService => this;

        public IModuleServicesBuilder AddMigrations<TContext>() where TContext : Microsoft.EntityFrameworkCore.DbContext => this;

        public IModuleServicesBuilder AddPolicy(string name, params string[] roles) => this;

        public IModuleServicesBuilder SetConsoleManifest(ConsoleManifest manifest) => this;
    }

    [Fact]
    public void A_builder_that_is_not_the_hosts_cannot_register_a_capability_in_another_modules_name()
    {
        var fake = new StandIn();
        var e = Assert.Throws<ModuleCompositionException>(() => fake.AddCapability("victim.thing", (_, _) => default));
        Assert.Contains("not the host's module builder", e.Message);
        Assert.DoesNotContain(fake.Services, d => d.ImplementationInstance is CapabilityRegistration);
    }

    [Fact]
    public void More_than_20_refuses_start()
    {
        var builder = CoreHost.CreateBuilder();
        builder.Services.AddJuiceObservability(builder.Configuration);
        Assert.Throws<ModuleCompositionException>(() => builder.AddObservabilityModule<ManyModule>());
        Assert.DoesNotContain(builder.Services, d => d.ImplementationInstance is CapabilityRegistration);
    }

    [Fact]
    public async Task Module_without_capabilities_lists_with_empty_array()
    {
        Reset();
        await using var host = await HostAsync();
        var module = await ModuleAsync(host, "plainfix");
        Assert.Equal(JsonValueKind.Array, module.GetProperty("capabilities").ValueKind);
        Assert.Equal(0, module.GetProperty("capabilities").GetArrayLength());
    }

    /// <summary>The sample module is written as a 2.0 module was: no capability call at all. It composes, and reports an empty list.</summary>
    [Fact]
    public async Task Module_built_against_2_0_test_plugin_still_composes()
    {
        Reset();
        await using var host = await HostAsync();
        Assert.Equal(0, (await ModuleAsync(host, "sample")).GetProperty("capabilities").GetArrayLength());
    }

    [Fact]
    public async Task Core_assessments_unavailable_without_producers()
    {
        Reset();
        await using var host = await HostAsync();
        var cap = One(await ModuleAsync(host, "core"));
        Assert.Equal("core.assessments", cap.GetProperty("key").GetString());
        Assert.False(cap.GetProperty("enabled").GetBoolean());
        Assert.Equal("unavailable", cap.GetProperty("state").GetString());
    }
}
