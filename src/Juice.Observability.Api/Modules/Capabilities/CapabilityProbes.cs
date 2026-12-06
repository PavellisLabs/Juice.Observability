using System.Text.RegularExpressions;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Modules.Capabilities
{
    /// <summary>One <c>AddCapability</c> call, kept as a service descriptor so a refused module takes it back with the rest of its services.</summary>
    internal sealed record CapabilityRegistration(string Module, string Key, Func<IServiceProvider, CancellationToken, ValueTask<CapabilityInfo>> Probe);

    /// <summary>The host's <see cref="ICapabilityComposer"/>, registered as an instance before any module composes.</summary>
    internal sealed partial class CapabilityComposerService : ICapabilityComposer
    {
        [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,29}$")]
        private static partial Regex Name();

        public void AddCapability(IModuleServicesBuilder b, string key, Func<IServiceProvider, CancellationToken, ValueTask<CapabilityInfo>> probe)
        {
            var module = b.Module.Name;
            ArgumentNullException.ThrowIfNull(probe);
            if (key is null || !key.StartsWith(module + ".", StringComparison.Ordinal) || !Name().IsMatch(key[(module.Length + 1)..]))
            {
                throw new ModuleCompositionException($"Module '{module}' capability '{key}' is refused: the key is '{module}.<name>' with a name of 1-30 characters (a-z, 0-9, '-').");
            }
            var own = b.Services.Where(d => d.ImplementationInstance is CapabilityRegistration r && r.Module == module).Select(d => ((CapabilityRegistration)d.ImplementationInstance!).Key).ToList();
            if (own.Contains(key) || own.Count >= CapabilityModuleExtensions.MaxPerModule)
            {
                throw new ModuleCompositionException($"Module '{module}' capability '{key}' is refused: declared twice, or more than {CapabilityModuleExtensions.MaxPerModule} capabilities.");
            }
            b.Services.AddSingleton(new CapabilityRegistration(module, key, probe));
        }
    }

    /// <summary>How long a probe's answer is kept, and how long a probe may take.</summary>
    internal sealed record CapabilityProbeOptions(TimeSpan Ttl, TimeSpan Timeout)
    {
        public static CapabilityProbeOptions Default { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// What <c>/api/v1/modules</c> reports per module. A probe is cached for the TTL and runs once at a time; one that throws, times out or answers with an
    /// unknown state or reason reads <c>unavailable</c> / <c>provider</c>, so a hung probe never stalls the endpoint.
    /// </summary>
    internal sealed class CapabilityProbes(IServiceProvider services, IEnumerable<CapabilityRegistration> registrations, IServiceCollection descriptors,
        CapabilityProbeOptions options, TimeProvider clock)
    {
        public const string CoreAssessments = "core.assessments";

        private static readonly string[] States = ["available", "degraded", "unavailable"];
        private static readonly string[] Reasons = ["config", "licence", "policy", "provider", "dependency"];

        private readonly Dictionary<string, Slot> _slots = registrations.ToDictionary(r => r.Key, r => new Slot(r.Probe));
        private readonly Slot _core = new((_, _) => ValueTask.FromResult(ProducersRegistered(descriptors)
            ? new CapabilityInfo(CoreAssessments, true, "available", null)
            : new CapabilityInfo(CoreAssessments, false, "unavailable", "config")));
        private readonly Dictionary<string, IReadOnlyList<string>> _byModule = registrations.GroupBy(r => r.Module).ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(r => r.Key).ToList());

        // A producer is registered as IAssessmentWriter<TProducer>, and only by AddAssessmentProducer.
        private static bool ProducersRegistered(IServiceCollection d)
            => d.Any(s => s.ServiceType.IsGenericType && s.ServiceType.GetGenericTypeDefinition() == typeof(IAssessmentWriter<>));

        public async Task<IReadOnlyList<CapabilityInfo>> OfAsync(string module, CancellationToken ct)
        {
            if (module == "core")
            {
                return [await ReadAsync(CoreAssessments, _core, ct)];
            }
            if (!_byModule.TryGetValue(module, out var keys))
            {
                return [];
            }
            return await Task.WhenAll(keys.Select(k => ReadAsync(k, _slots[k], ct)));
        }

        private Task<CapabilityInfo> ReadAsync(string key, Slot slot, CancellationToken ct)
        {
            Task<CapabilityInfo> run;
            lock (slot)
            {
                if (slot.Cached is not null && clock.GetUtcNow() < slot.Expires)
                {
                    return Task.FromResult(slot.Cached);
                }
                run = slot.Running ??= Refresh(key, slot);
            }
            return run.WaitAsync(ct);
        }

        private async Task<CapabilityInfo> Refresh(string key, Slot slot)
        {
            await Task.Yield();   // the caller stores this task under the slot's lock before any of it runs
            CapabilityInfo result;
            var timeout = new CancellationTokenSource();
            try
            {
                await using var scope = services.CreateAsyncScope();
                var probe = slot.Probe(scope.ServiceProvider, timeout.Token).AsTask();
                var finished = await Task.WhenAny(probe, Task.Delay(options.Timeout, clock));
                if (finished != probe)
                {
                    timeout.Cancel();   // not disposed: the probe may still hold its token
                    _ = probe.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw new TimeoutException();
                }
                var info = await probe;
                timeout.Dispose();
                result = info is not null && States.Contains(info.State) && (info.Reason is null || Reasons.Contains(info.Reason))
                    ? info with { Key = key }
                    : Failed(key, slot);
            }
            catch (Exception)
            {
                result = Failed(key, slot);
            }
            lock (slot)
            {
                slot.Cached = result;
                slot.Expires = clock.GetUtcNow() + options.Ttl;
                slot.Running = null;
            }
            return result;
        }

        private static CapabilityInfo Failed(string key, Slot slot) => new(key, slot.Cached?.Enabled ?? false, "unavailable", "provider");

        private sealed class Slot(Func<IServiceProvider, CancellationToken, ValueTask<CapabilityInfo>> probe)
        {
            public Func<IServiceProvider, CancellationToken, ValueTask<CapabilityInfo>> Probe { get; } = probe;
            public CapabilityInfo? Cached;
            public DateTimeOffset Expires;
            public Task<CapabilityInfo>? Running;
        }
    }
}
