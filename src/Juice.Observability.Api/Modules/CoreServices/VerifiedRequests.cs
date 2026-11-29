using System.Security.Claims;

namespace Juice.Observability.Api.Modules.CoreServices
{
    /// <summary>
    /// The requests the core itself authenticated and handed to a module outside the module's own tenant endpoints (the inbox decision of a module's item, core 2.0 M5, W-29):
    /// the core records the request's <b>object</b> and the actor read from its token here, after the tenant check, so <see cref="ModuleSystemWrites.ForRequest"/> can tell a
    /// request the core vouched for from an <see cref="HttpContext"/> a module made up. Scoped; only the core calls <see cref="Vouch"/> (internal).
    /// </summary>
    internal sealed class VerifiedRequests
    {
        private readonly List<(HttpContext Http, string Actor, string Via)> _requests = [];

        /// <summary>The actor of a token as the core's audit names it; null when the caller isn't authenticated or has no name.</summary>
        internal static string? ActorOf(ClaimsPrincipal? user)
            => user?.Identity is { IsAuthenticated: true } && user.Actor() is var actor && actor != "unknown" ? actor : null;

        /// <summary>The core vouches for <paramref name="http"/>: its token passed the core's checks, and the module receives it by way of <paramref name="via"/>.</summary>
        public void Vouch(HttpContext http, string via)
        {
            if (ActorOf(http.User) is { } actor)
            {
                _requests.Add((http, actor, via));
            }
        }

        public (string Actor, string Via)? Find(HttpContext http)
        {
            foreach (var request in _requests)
            {
                if (ReferenceEquals(request.Http, http))
                {
                    return (request.Actor, request.Via);
                }
            }
            return null;
        }
    }
}
