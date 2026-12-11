using Juice.Observability.Discovery;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Endpoints
{
    public static class PlatformStatusEndpoints
    {
        /// <summary>
        /// <c>/health/platform</c> (anonymous): only <c>ok</c> or <c>degraded</c>, 503 when degraded, for alerting probes. Not for a liveness or
        /// readiness probe: every replica gives the same answer, so it would restart or remove them all at once. And <c>/api/v1/platform/status</c>:
        /// every worker, dependency, backlog and replica, for an operator or admin of this deployment's tenant (its tenant claim).
        /// </summary>
        public static IEndpointRouteBuilder MapPlatformStatus(this IEndpointRouteBuilder app)
        {
            app.MapGet("/health/platform", async (HttpContext http, PlatformStatusService status, CancellationToken ct) =>
            {
                var report = await status.GetAsync(ct);
                http.Response.Headers.CacheControl = "no-store";
                return Results.Json(new { status = report.Status }, statusCode: report.Status == PlatformStatus.Ok ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
            }).AllowAnonymous();
            app.MapGet("/api/v1/platform/status", async (HttpContext http, PlatformStatusService status, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await status.GetAsync(ct));
            }).RequireAuthorization(Policies.Operate).AddEndpointFilter(ThisDeploymentAsync);
            // The Overview's platform panel (Phase 11 R8), for the same callers: from the status and the last sample.
            app.MapGet("/api/v1/platform/overview", async (HttpContext http, PlatformOverviewService overview, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await overview.GetAsync(ct));
            }).RequireAuthorization(Policies.Operate).AddEndpointFilter(ThisDeploymentAsync);
            return app;
        }

        /// <summary>An operator of this deployment: one IdP may serve several, and roles alone don't say which (the tenant claim does).</summary>
        private static async ValueTask<object?> ThisDeploymentAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var http = context.HttpContext;
            var claim = http.User.FindFirst(http.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value.TenantClaim)?.Value;
            var key = http.RequestServices.GetRequiredService<IOptions<PlatformOptions>>().Value.TenantKey;
            if (claim is null || claim != key)
            {
                await SecurityEvents.RecordAsync(http, SecurityEvents.Authorize, "tenant", http.User.Actor());
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Not authorized",
                    detail: "The caller is not authorized for this deployment.");
            }
            return await next(context);
        }
    }
}
