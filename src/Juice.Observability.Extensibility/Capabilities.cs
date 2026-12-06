namespace Juice.Observability.Extensibility;

/// <summary><paramref name="State"/> is <c>available</c>, <c>degraded</c> or <c>unavailable</c>; <paramref name="Reason"/> is <c>config</c>, <c>licence</c>, <c>policy</c>, <c>provider</c> or <c>dependency</c>.</summary>
public sealed record CapabilityInfo(string Key, bool Enabled, string State, string? Reason);

public static class CapabilityModuleExtensions
{
    public const int MaxPerModule = 20;

    /// <summary>
    /// Reports a capability of the module on <c>/modules</c>. The key is <c>&lt;module&gt;.&lt;name&gt;</c> (the registered key wins over the probe's). The probe is cached for
    /// at most 30 s, runs single-flight under a 2 s timeout, and reads <c>unavailable</c> with reason <c>provider</c> when it throws or times out.
    /// </summary>
    public static IModuleServicesBuilder AddCapability(this IModuleServicesBuilder b, string key, Func<IServiceProvider, CancellationToken, ValueTask<CapabilityInfo>> probe)
    {
        ArgumentNullException.ThrowIfNull(b);
        HostComposers.Find<ICapabilityComposer>(b).AddCapability(b, key, probe);
        return b;
    }
}

/// <summary>The host's side of <see cref="CapabilityModuleExtensions.AddCapability"/>: internal, implemented and registered by the host.</summary>
internal interface ICapabilityComposer
{
    void AddCapability(IModuleServicesBuilder b, string key, Func<IServiceProvider, CancellationToken, ValueTask<CapabilityInfo>> probe);
}
