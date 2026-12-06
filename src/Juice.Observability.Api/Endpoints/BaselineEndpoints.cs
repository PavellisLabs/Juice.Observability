using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Rules;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Endpoints
{
    /// <summary>
    /// <c>GET /baselines</c> (W-53): the normal range of a service in an environment, or of a host, one band per enabled baseline rule that learned it
    /// (or only <c>rule</c>), with a point every 5 minutes. The subject comes only from this tenant's own service or host, never from the caller's text.
    /// </summary>
    public static class BaselineEndpoints
    {
        public static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(6), MaxWindow = TimeSpan.FromDays(7);

        public static RouteGroupBuilder MapBaselineEndpoints(this RouteGroupBuilder tenant)
        {
            tenant.MapGet("/baselines", GetAsync);
            return tenant;
        }

        private static async Task<IResult> GetAsync(Guid tenantId, Guid? serviceId, string? environment, Guid? resourceId, string? rule, DateTimeOffset? from,
            DateTimeOffset? to, PlatformDbContext db, BaselineReads reads, TimeProvider clock, CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            var end = to ?? now;
            var start = from ?? end - DefaultWindow;
            if (start >= end || end - start > MaxWindow) return Mutation.Invalid(["from must be before to, at most 7 days apart."]);

            string subject;
            if (serviceId is { } id && resourceId is null)
            {
                if (string.IsNullOrWhiteSpace(environment) || environment.Length > 128) return Mutation.Invalid(["A service's band needs its environment, at most 128 characters."]);
                var service = await db.Services.AsNoTracking().SingleOrDefaultAsync(s => s.TenantId == tenantId && s.Id == id, ct);
                if (service is null) return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Service not found");
                subject = RuleTemplates.ServiceSubjectKey(service.Namespace, service.Name, new Normalizer([]).EnvironmentKey(environment));
            }
            else if (resourceId is { } hostId && serviceId is null)
            {
                var host = await db.Resources.AsNoTracking().SingleOrDefaultAsync(r => r.TenantId == tenantId && r.Id == hostId, ct);
                if (host is null) return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Resource not found");
                if (host.Type != ResourceType.Host) return Mutation.Invalid(["Baselines are learned for services and hosts; resourceId must be a host."]);
                subject = $"host:{host.Key}";
            }
            else
            {
                return Mutation.Invalid(["Give serviceId and environment, or resourceId."]);
            }
            if (rule is not null && !await db.Rules.AnyAsync(r => r.TenantId == tenantId && r.Key == rule, ct))
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Rule not found");
            }
            return Results.Ok(new { Items = await reads.BandsAsync(tenantId, subject, rule, start, end, now, ct) });
        }
    }
}
