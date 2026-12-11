using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Endpoints
{
    /// <summary>
    /// Whether the caller's token is for a tenant (requirements §6.1): its tenant claim names an Active tenant row of that id. The group filter of
    /// every tenant route and the inbox's in-process decisions judge it here, so neither can be looser than the other.
    /// </summary>
    internal static class TenantScope
    {
        /// <summary>
        /// Null when the caller may use the tenant; otherwise the 403. An unknown id and another tenant's id get the same answer, so the response
        /// does not reveal which tenants exist. On success the tenant's key is kept for the telemetry endpoints (<see cref="TelemetryEndpoints.TenantKeyItem"/>).
        /// </summary>
        public static async ValueTask<IResult?> AuthorizeAsync(HttpContext http, Guid tenantId)
        {
            var claim = http.User.FindFirst(http.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value.TenantClaim)?.Value;
            var db = http.RequestServices.GetRequiredService<PlatformDbContext>();
            var tenant = claim is null ? null : await db.Tenants.AsNoTracking()
                .SingleOrDefaultAsync(t => t.Id == tenantId && t.Key == claim && t.Status == TenantStatus.Active, http.RequestAborted);
            if (tenant is null)
            {
                await SecurityEvents.RecordAsync(http, SecurityEvents.Authorize, "tenant", http.User.Actor());
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Not authorized",
                    detail: "The caller is not authorized for this deployment.");
            }
            http.Items[TelemetryEndpoints.TenantKeyItem] = tenant.Key;
            // A module's own tenant endpoint: the core vouches for this request object, for that module, so the module can write as its caller (IModuleSystemWrites.ForRequest).
            if (http.GetEndpoint()?.Metadata.GetMetadata<ModuleEndpointMetadata>() is { } module)
            {
                http.RequestServices.GetService<Modules.CoreServices.VerifiedRequests>()?.Vouch(http, module.Module, null);
            }
            return null;
        }
    }
}
