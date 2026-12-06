using Juice.Observability.Api.Releases.Comparison;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Releases
{
    public sealed record ReleasesDto(IReadOnlyList<Release> Items, bool Truncated);

    /// <summary>Releases under the tenant group (the core's tenant filter and the read policy). A foreign tenant's id is the filter's 403, and a release of another tenant is a 404.</summary>
    public static class ReleaseEndpoints
    {
        public const int MaxItems = 200, MaxEnvironment = 128;
        public static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(24);
        public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);

        public static RouteGroupBuilder MapReleaseEndpoints(this RouteGroupBuilder tenant)
        {
            tenant.MapGet("/releases", ListAsync);
            tenant.MapGet("/releases/{releaseId:guid}", GetAsync);
            tenant.MapComparison();
            return tenant;
        }

        private static async Task<IResult> ListAsync(Guid tenantId, Guid? serviceId, string? environment, DateTimeOffset? from, DateTimeOffset? to, ReleaseReader releases,
            TimeProvider clock, CancellationToken ct)
        {
            var end = to ?? clock.GetUtcNow();
            var start = from ?? end - DefaultWindow;
            if (start >= end || end - start > MaxWindow || environment?.Length > MaxEnvironment)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid query", detail: "from must be before to, at most 30 days apart, and the environment at most 128 characters.");
            }
            var found = await releases.ListAsync(tenantId, serviceId, environment, start, end, ct);
            return Results.Ok(new ReleasesDto(found.Take(MaxItems).ToList(), found.Count > MaxItems || releases.Truncated));
        }

        private static async Task<IResult> GetAsync(Guid tenantId, Guid releaseId, IReleases releases, CancellationToken ct)
            => await releases.GetAsync(tenantId, releaseId, ct) is { } release
                ? Results.Ok(release)
                : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Release not found", detail: "No such release.");
    }
}
