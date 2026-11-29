using System.Security.Claims;

namespace Juice.Observability.Api.Modules.CoreServices
{
    /// <summary>
    /// The requests the core itself authenticated and handed to one module (core 2.0 M5, W-29): an inbox decision of the module's item, or a request to the module's own
    /// tenant endpoint after the core's tenant filter let the caller in. The core records the request's <b>object</b>, the module it was handed to and the actor read from its
    /// token here, so <see cref="ModuleSystemWrites.ForRequest"/> can tell a request the core vouched for, for that module, from an <see cref="HttpContext"/> a module made up
    /// (the endpoint metadata and the tenant item are public, so they prove nothing). Scoped; only the core calls <see cref="Vouch"/> (internal).
    /// </summary>
    internal sealed class VerifiedRequests
    {
        private readonly List<(HttpContext Http, IServiceProvider Scope, string Module, string Actor, string? Via)> _requests = [];

        /// <summary>The actor of a token as the core's audit names it; null when the caller isn't authenticated or has no name.</summary>
        internal static string? ActorOf(ClaimsPrincipal? user)
            => user?.Identity is { IsAuthenticated: true } && user.Actor() is var actor && actor != "unknown" ? actor : null;

        /// <summary>The core vouches for <paramref name="http"/> for <paramref name="module"/> only: its token passed the core's checks, and the module receives it by way of <paramref name="via"/> (null: its own endpoint).</summary>
        public void Vouch(HttpContext http, string module, string? via)
        {
            if (ActorOf(http.User) is { } actor)
            {
                _requests.Add((http, http.RequestServices, module, actor, via));
            }
        }

        public (string Actor, string? Via)? Find(HttpContext http, string module)
        {
            foreach (var request in _requests)
            {
                // Kestrel reuses HttpContext objects: the same object in another request scope is not the request that was vouched for.
                if (ReferenceEquals(request.Http, http) && ReferenceEquals(request.Scope, http.RequestServices) && request.Module == module)
                {
                    return (request.Actor, request.Via);
                }
            }
            return null;
        }
    }
}
