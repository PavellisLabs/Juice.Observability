using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Integrations.Outbound
{
    /// <summary>
    /// <c>/integrations/instances/{id}/destinations</c> (W-27): the host and port pairs an instance's plugin may call. Anyone who can read the instance reads the list;
    /// changing it is the admin's, in the deployment's own tenant, needs the instance's <c>If-Match</c>, and is audited with the old and the new list.
    /// </summary>
    internal static class DestinationEndpoints
    {
        private const string TargetType = "integration-instance";
        private const int MaxAuditText = 4000;

        public static void Map(RouteGroupBuilder group)
        {
            group.MapGet("/instances/{id:guid}/destinations", GetAsync);
            group.MapPut("/instances/{id:guid}/destinations", PutAsync);
        }

        private static IResult NotFound(Guid id) => IntegrationEndpoints.Problem(StatusCodes.Status404NotFound, "Integration not found", $"No integration instance {id:N}.");

        private static async Task<IResult> GetAsync(Guid tenantId, Guid id, HttpContext http, IntegrationsDbContext db, CancellationToken ct)
        {
            var instance = await db.Instances.AsNoTracking().SingleOrDefaultAsync(i => i.TenantId == tenantId && i.Id == id, ct);
            if (instance is null)
            {
                return NotFound(id);
            }
            http.Response.Headers.ETag = IntegrationMapping.Etag(instance);
            return Results.Ok(new DestinationsDto(IntegrationDestinations.ToDtos(instance.Destinations), IntegrationMapping.Etag(instance)));
        }

        private static async Task<IResult> PutAsync(Guid tenantId, Guid id, DestinationsRequest request, HttpContext http, IntegrationsDbContext db, TimeProvider clock,
            Health.IntegrationHealthState runs, CancellationToken ct)
        {
            var (mutation, refused) = await IntegrationEndpoints.BeginAdminAsync(http, tenantId, "integrations.destinations.update", TargetType, id.ToString(), ct);
            if (mutation is null)
            {
                return refused!;
            }
            var instance = await db.Instances.SingleOrDefaultAsync(i => i.TenantId == tenantId && i.Id == id, ct);
            if (instance is null)
            {
                return NotFound(id);
            }
            if (IntegrationEndpoints.PreconditionFailure(http, instance.RowVersion) is { } precondition)
            {
                return precondition;
            }
            var (list, errors) = IntegrationDestinations.Validate(request?.Destinations);
            if (list is null)
            {
                return IntegrationEndpoints.Invalid(errors);
            }
            var before = IntegrationDestinations.Parse(instance.Destinations);
            var stored = IntegrationDestinations.Serialize(list);
            if (before.SequenceEqual(list))
            {
                http.Response.Headers.ETag = IntegrationMapping.Etag(instance);
                return Results.Ok(new DestinationsDto(IntegrationDestinations.ToDtos(instance.Destinations), IntegrationMapping.Etag(instance)));
            }
            var now = clock.GetUtcNow();
            instance.Destinations = stored;
            // What a run depends on changed: the version bump drops the outcome of a run still holding the old list, and the run is cancelled. The state stays
            // (an instance that was refused for want of a destination resumes as soon as it is listed): the next pass picks it up at once.
            instance.Version++;
            instance.RowVersion++;
            instance.UpdatedBy = mutation.Actor;
            instance.UpdatedAt = now;
            if (instance.State is IntegrationState.Enabled or IntegrationState.Degraded or IntegrationState.Failed)
            {
                instance.RunToken = null;
                instance.NextRunAt = now;
            }
            mutation.Audit(ModuleAuditOutcome.Succeeded, id.ToString(), new Dictionary<string, string>
            {
                ["plugin"] = instance.PluginKey,
                ["old"] = Cap(IntegrationDestinations.Describe(before)),
                ["new"] = Cap(IntegrationDestinations.Describe(list)),
            });
            if (await IntegrationEndpoints.SaveAsync(mutation, StatusCodes.Status412PreconditionFailed, "Integration changed", ct) is { } problem)
            {
                return problem;
            }
            runs.Cancel(id);
            http.Response.Headers.ETag = IntegrationMapping.Etag(instance);
            return Results.Ok(new DestinationsDto(IntegrationDestinations.ToDtos(instance.Destinations), IntegrationMapping.Etag(instance)));
        }

        private static string Cap(string text) => text.Length > MaxAuditText ? text[..MaxAuditText] : text;
    }
}
