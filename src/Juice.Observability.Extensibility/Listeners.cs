using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;

namespace Juice.Observability.Extensibility;

/// <summary>
/// A listener a module owns (core 2.0 M5, W-29): its own port, with TLS, that serves its endpoints and nothing else. The configuration section holds
/// <c>Enabled</c> (default false: no listener, no routes) and <c>Port</c>. <see cref="PathPrefix"/> is <c>/&lt;module&gt;/</c>, or one moved prefix of the core
/// (<c>/agent/</c>) that exactly one module claims. <see cref="Name"/> is the module's name or <c>&lt;module&gt;-&lt;x&gt;</c>.
/// </summary>
public sealed record ModuleListenerSpec(string Name, string ConfigSection, string PathPrefix);

public static class ModuleListenerExtensions
{
    /// <summary>
    /// Gives the module a listener. It is the one module path outside the core's tenant filter and roles: whatever authenticates a caller there (the agent's client
    /// certificate) is the module's own trusted code (W-15). The core:
    /// <list type="bullet">
    /// <item>refuses at composition a prefix that isn't the module's own or a moved one nobody claimed, a prefix claimed twice, a name that isn't the module's, an
    /// enabled listener with no valid <c>Port</c>, and a <paramref name="configureTls"/> that doesn't make the endpoint TLS (<c>ListenOptions.IsTls</c>);</item>
    /// <item>maps <paramref name="map"/>'s endpoints under the prefix, for that port only (<c>RequireHost</c>), with no authorization of the core's: the module
    /// authenticates;</item>
    /// <item>answers the prefix with 404 on every other port, and everything but the prefix on this one (<c>UseObservabilityModuleListeners</c>).</item>
    /// </list>
    /// <paramref name="configureTls"/> runs when Kestrel is configured (and once at composition to check it), with the host configuration. The host's own
    /// addresses stay as they were (<c>URLS</c>, <c>HTTP_PORTS</c>, <c>Kestrel:Endpoints</c>).
    /// </summary>
    public static IModuleServicesBuilder AddListener(this IModuleServicesBuilder b, ModuleListenerSpec spec, Action<ListenOptions, IConfiguration> configureTls,
        Action<IEndpointRouteBuilder> map)
    {
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(configureTls);
        ArgumentNullException.ThrowIfNull(map);
        CoreBuilders.Require(b);
        HostComposers.Find<IListenerComposer>(b).AddListener(b, spec, configureTls, map);
        return b;
    }
}

/// <summary>The host's side of <see cref="ModuleListenerExtensions.AddListener"/>: internal, implemented and registered by the host (see <c>IModuleDataComposer</c>).</summary>
internal interface IListenerComposer
{
    void AddListener(IModuleServicesBuilder b, ModuleListenerSpec spec, Action<ListenOptions, IConfiguration> configureTls, Action<IEndpointRouteBuilder> map);
}
