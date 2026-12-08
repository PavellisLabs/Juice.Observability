using Juice.Observability.Api.Endpoints;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Releases.Comparison
{
    /// <summary>
    /// <c>GET /releases/{releaseId}/comparison?window=15m|30m|1h|6h</c> under the tenant group (the core's tenant filter and the read policy). The release is looked up in the route
    /// tenant first: another tenant's release is a 404 like an unknown one, and only then is the cache read.
    /// </summary>
    internal static class ComparisonEndpoints
    {
        public static void MapComparison(this RouteGroupBuilder tenant) => tenant.MapGet("/releases/{releaseId:guid}/comparison", GetAsync);

        private static async Task<IResult> GetAsync(Guid tenantId, Guid releaseId, string? window, HttpContext http, IReleases releases, ComparisonReader reader, ComparisonCache cache,
            CancellationToken ct)
        {
            if (!ComparisonPlanner.TryParseWindow(window, out var span))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid query", detail: "window is 15m, 30m, 1h or 6h.");
            }
            if (await releases.GetAsync(tenantId, releaseId, ct) is not { } release)
            {
                return NotFound();
            }
            var tenantKey = (string)http.Items[TelemetryEndpoints.TenantKeyItem]!;
            return await cache.GetAsync(tenantId, release.Id, span, () => reader.ReadAsync(tenantKey, tenantId, release, span, ct), ct) is { } comparison
                ? Results.Ok(comparison)
                : NotFound();
        }

        private static IResult NotFound() => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Release not found", detail: "No such release.");
    }
}
