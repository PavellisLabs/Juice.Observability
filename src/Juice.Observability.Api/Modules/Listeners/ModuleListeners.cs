using System.Net;
using System.Text.RegularExpressions;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Modules.Listeners
{
    /// <summary>A listener prefix a module claimed: kept for every claim, enabled or not, so a prefix is claimed once and the main port can refuse it.</summary>
    internal sealed record ModuleListenerClaim(string Module, string Name, string Prefix, int? Port);

    /// <summary>An enabled listener: its port, how it is made TLS and the endpoints it serves.</summary>
    internal sealed record ModuleListenerRegistration(string Module, ModuleListenerSpec Spec, int Port, Action<ListenOptions, IConfiguration> ConfigureTls,
        Action<IEndpointRouteBuilder> Map);

    /// <summary>Marks the endpoints of a module listener: the one module path that has no tenant filter and no core role.</summary>
    internal sealed record ModuleListenerMetadata(string Module);

    /// <summary>The host's <see cref="IListenerComposer"/>, registered as an instance before any module composes.</summary>
    internal sealed partial class ListenerComposerService : IListenerComposer
    {
        [GeneratedRegex(@"^/[a-z][a-z0-9-]{0,30}/\z", RegexOptions.CultureInvariant)]
        private static partial Regex PrefixRule();

        [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9:_-]{0,63}\z", RegexOptions.CultureInvariant)]
        private static partial Regex SectionRule();

        public void AddListener(IModuleServicesBuilder b, ModuleListenerSpec spec, Action<ListenOptions, IConfiguration> configureTls, Action<IEndpointRouteBuilder> map)
        {
            var module = b.Module.Name;
            var claims = b.Services.Where(d => d.ServiceType == typeof(ModuleListenerClaim)).Select(d => d.ImplementationInstance).OfType<ModuleListenerClaim>().ToList();
            string Refused(string why) => $"Module '{module}' listener '{spec.Name}' is refused: {why}";

            if (spec.Name is null || ModuleValidation.Name(spec.Name, allowReserved: true) is not null || (spec.Name != module && !spec.Name.StartsWith(module + "-", StringComparison.Ordinal)))
            {
                throw new ModuleCompositionException(Refused($"the name must be '{module}' or '{module}-<x>'."));
            }
            if (spec.ConfigSection is null || !SectionRule().IsMatch(spec.ConfigSection))
            {
                throw new ModuleCompositionException(Refused("the configuration section is a plain path such as 'Agents'."));
            }
            if (spec.PathPrefix is null || !PrefixRule().IsMatch(spec.PathPrefix))
            {
                throw new ModuleCompositionException(Refused("the path prefix is '/<name>/' in lower case."));
            }
            var moved = CoreMovedListenerPrefixes.All.Contains(spec.PathPrefix);
            if (spec.PathPrefix != $"/{module}/" && !moved)
            {
                throw new ModuleCompositionException(Refused($"the path prefix must be '/{module}/' or a prefix that moved out of the core ({string.Join(", ", CoreMovedListenerPrefixes.All)})."));
            }
            // The host's own first segments are never a module's: the API, the sign-in callback, the health checks, the notification pages, the tenant-root routes of the
            // core and the Console's pages. Only a prefix that moved out of the core may sit on one (/agent/), and only for the module that claims it.
            if (!moved && b.Services.LastOrDefault(d => d.ServiceType == typeof(ModuleRegistry))?.ImplementationInstance is ModuleRegistry registry)
            {
                var segment = spec.PathPrefix.Trim('/');
                if (segment is "api" or "auth" or "health" or "notifications" or "agent" || registry.CoreSegments.Contains(segment) || registry.IsReservedSegment(segment))
                {
                    throw new ModuleCompositionException(Refused($"'{spec.PathPrefix}' starts with '{segment}', which the host uses."));
                }
            }
            // A prefix the core's own agent listener still serves is not a moved one to take: the core's route is there until its switch is off.
            if (moved && b.Configuration.GetValue(CoreMovedFeatures.SwitchKey(CoreMovedFeatures.Agents), true))
            {
                throw new ModuleCompositionException(Refused($"'{spec.PathPrefix}' is still served by the core ({CoreMovedFeatures.SwitchKey(CoreMovedFeatures.Agents)} is true)."));
            }
            if (claims.FirstOrDefault(c => c.Prefix.Equals(spec.PathPrefix, StringComparison.OrdinalIgnoreCase) || c.Name == spec.Name) is { } held)
            {
                throw new ModuleCompositionException(Refused($"the prefix '{held.Prefix}' (or the name) is already claimed by module '{held.Module}'."));
            }

            var section = b.Configuration.GetSection(spec.ConfigSection);
            var enabled = section.GetValue("Enabled", false);
            int? port = null;
            if (enabled)
            {
                port = section.GetValue<int?>("Port");
                if (port is not (> 0 and <= 65535))
                {
                    throw new ModuleCompositionException(Refused($"{spec.ConfigSection}:Port must be a port from 1 to 65535."));
                }
                if (claims.Any(c => c.Port == port))
                {
                    throw new ModuleCompositionException(Refused($"port {port} is another listener's."));
                }
                // TLS is required: judged by what the module's own configuration makes of an endpoint, here and not when the host starts to listen.
                // Kestrel runs the delegate at once on a scratch set of options, so nothing listens.
                var tls = false;
                try
                {
                    using var probe = TlsProbe.Create();
                    probe.Options.Listen(IPAddress.Loopback, port.Value, listen =>
                    {
                        configureTls(listen, b.Configuration);
                        tls = TlsCheck.IsTls(listen);
                    });
                }
                catch (Exception e) when (e is not ModuleCompositionException)
                {
                    throw new ModuleCompositionException(Refused($"its TLS settings are invalid: {e.Message}"));
                }
                if (!tls)
                {
                    throw new ModuleCompositionException(Refused("the listener must require TLS (call UseHttps in configureTls)."));
                }
            }

            b.Services.AddSingleton(new ModuleListenerClaim(module, spec.Name, spec.PathPrefix, port));
            if (port is { } p)
            {
                b.Services.AddSingleton(new ModuleListenerRegistration(module, spec, p, configureTls, map));
                // Once, for every listener: Kestrel is given them all, with the host's own addresses.
                if (!b.Services.Any(d => d.ServiceType == typeof(IConfigureOptions<KestrelServerOptions>) && d.ImplementationType == typeof(ModuleListenerKestrel)))
                {
                    b.Services.AddSingleton<IConfigureOptions<KestrelServerOptions>, ModuleListenerKestrel>();
                }
            }
        }
    }

    /// <summary>
    /// Names the module listeners to Kestrel. Once code names an endpoint, Kestrel listens only on the endpoints it names, so the host's own are named too, as it
    /// would have chosen them (<see cref="HostAddresses"/>), unless the core's own agent listener does that already.
    /// </summary>
    internal sealed class ModuleListenerKestrel(IEnumerable<ModuleListenerRegistration> listeners, IConfiguration configuration) : IConfigureOptions<KestrelServerOptions>
    {
        public void Configure(KestrelServerOptions kestrel)
        {
            var all = listeners.ToList();
            if (all.Count == 0)
            {
                return;
            }
            var coreNamesHost = configuration.GetValue(CoreMovedFeatures.SwitchKey(CoreMovedFeatures.Agents), true) && configuration.GetValue("Agents:Enabled", false);
            var host = HostAddresses.Of(configuration);
            foreach (var listener in all)
            {
                if (host.Any(a => a.Port == listener.Port))
                {
                    throw new InvalidOperationException($"The host's address uses port {listener.Port}, which is module '{listener.Module}' listener '{listener.Spec.Name}'s: a listener needs a port of its own.");
                }
            }
            if (!coreNamesHost)
            {
                foreach (var address in host)
                {
                    void Configure(ListenOptions listen)
                    {
                        if (address.Https)
                        {
                            listen.UseHttps();
                        }
                    }
                    switch (address.Host)
                    {
                        case "localhost":
                            kestrel.ListenLocalhost(address.Port, Configure);
                            break;
                        case null:
                            kestrel.ListenAnyIP(address.Port, Configure);
                            break;
                        default:
                            kestrel.Listen(IPAddress.Parse(address.Host), address.Port, Configure);
                            break;
                    }
                }
            }
            foreach (var listener in all)
            {
                kestrel.ListenAnyIP(listener.Port, listen =>
                {
                    listener.ConfigureTls(listen, configuration);
                    if (!TlsCheck.IsTls(listen))
                    {
                        throw new InvalidOperationException($"Module '{listener.Module}' listener '{listener.Spec.Name}' must require TLS.");
                    }
                });
            }
        }
    }

    /// <summary>One address the host listens on: <see cref="Host"/> is null for every address, <c>localhost</c> for loopback, or an IP.</summary>
    internal sealed record HostAddress(string Url, string? Host, int Port, bool Https);

    internal static class HostAddresses
    {
        /// <summary>
        /// The host's addresses, from the settings Kestrel would have used without a listener of code: <c>URLS</c>, otherwise <c>HTTP_PORTS</c> and <c>HTTPS_PORTS</c>,
        /// otherwise 8080. None when the host names its endpoints in <c>Kestrel:Endpoints</c>: Kestrel binds those itself.
        /// </summary>
        public static IReadOnlyList<HostAddress> Of(IConfiguration configuration)
        {
            static IEnumerable<string> List(string? value) => (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
            {
                return [];
            }
            if (List(configuration["URLS"]).ToList() is { Count: > 0 } urls)
            {
                return [.. urls.Select(Parse)];
            }
            var ports = List(configuration["HTTP_PORTS"]).Select(p => new HostAddress($"http://*:{p}", null, int.Parse(p, System.Globalization.CultureInfo.InvariantCulture), false))
                .Concat(List(configuration["HTTPS_PORTS"]).Select(p => new HostAddress($"https://*:{p}", null, int.Parse(p, System.Globalization.CultureInfo.InvariantCulture), true)))
                .ToList();
            return ports.Count > 0 ? ports : [new HostAddress("http://*:8080", null, 8080, false)];
        }

        private static HostAddress Parse(string url)
        {
            var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0)
            {
                throw new InvalidOperationException($"URLS entry '{url}' has no scheme");
            }
            var scheme = url[..schemeEnd].ToLowerInvariant();
            if (scheme is not ("http" or "https"))
            {
                throw new InvalidOperationException($"URLS entry '{url}' must be http or https");
            }
            var authority = url[(schemeEnd + 3)..].Split('/')[0];
            var colon = authority.LastIndexOf(':');
            var (host, port) = colon > 0 && !authority.EndsWith(']') ? (authority[..colon], int.Parse(authority[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture))
                : (authority, scheme == "https" ? 443 : 80);
            host = host.Trim('[', ']');
            var bind = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? "localhost"
                : IPAddress.TryParse(host, out var ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any) ? host
                : null;
            return new HostAddress(url, bind, port, scheme == "https");
        }
    }

    /// <summary>
    /// Kestrel's options as a host gives them (its services behind them, which <c>UseHttps</c> needs), on a host that is built and never started: where a module's TLS
    /// settings are tried at composition. Nothing listens.
    /// </summary>
    internal sealed class TlsProbe : IDisposable
    {
        private readonly IHost _host;

        private TlsProbe(IHost host)
        {
            _host = host;
            Options = host.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
        }

        public KestrelServerOptions Options { get; }

        public static TlsProbe Create()
            => new(new HostBuilder().ConfigureWebHost(web => web.UseKestrel().Configure(_ => { })).Build());

        public void Dispose() => _host.Dispose();
    }

    /// <summary>
    /// Whether Kestrel made an endpoint TLS (<c>UseHttps</c> was called on it). Kestrel keeps that in an internal property of <see cref="ListenOptions"/>: read by
    /// reflection, and a runtime without it answers false, so a listener is never taken for TLS on a guess (a test pins the property on the runtime in use).
    /// </summary>
    internal static class TlsCheck
    {
        private static readonly System.Reflection.PropertyInfo? Property = typeof(ListenOptions).GetProperty("IsTls",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

        internal static bool Available => Property is not null;

        public static bool IsTls(ListenOptions listen) => Property?.GetValue(listen) is true;
    }

    public static class ModuleListenerHostExtensions
    {
        /// <summary>
        /// Keeps each module listener's prefix off every other port, and every other path off its port (404), before routing: the host's own pages are never
        /// served on a module's port, and the module's endpoints never on the host's. Call it early in the pipeline, beside the agent listener's.
        /// <c>RequireHost</c> alone would trust the request's Host header; the connection's local port is what is checked here.
        /// </summary>
        public static IApplicationBuilder UseObservabilityModuleListeners(this IApplicationBuilder app)
        {
            var claims = app.ApplicationServices.GetServices<ModuleListenerClaim>().ToList();
            if (claims.Count == 0)
            {
                return app;
            }
            return app.Use((context, next) =>
            {
                var port = context.Connection.LocalPort;
                foreach (var claim in claims)
                {
                    var inPrefix = context.Request.Path.StartsWithSegments(claim.Prefix.TrimEnd('/'));
                    if (claim.Port is { } own && port == own ? !inPrefix : inPrefix)
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return Task.CompletedTask;
                    }
                }
                return next(context);
            });
        }
    }
}
