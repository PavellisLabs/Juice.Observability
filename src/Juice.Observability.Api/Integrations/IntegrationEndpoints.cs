using System.Text.Json;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>
    /// <c>/api/v1/tenants/{tenantId}/integrations</c>: plugins, and instances with an admin-only, audited lifecycle (decisions 5 and 6). Every query filters on
    /// the route tenant; every mutation needs the admin role and the deployment's own tenant. Config, scope and references reach only an admin reading one instance.
    /// </summary>
    internal static partial class IntegrationEndpoints
    {
        private const string TargetType = "integration-instance";

        public static RouteGroupBuilder MapIntegrationEndpoints(this RouteGroupBuilder tenant)
        {
            // The module's metadata lets the instance mutations use IModuleMutations (audit and idempotency in the module's transaction).
            var group = tenant.MapGroup("/integrations").WithMetadata(new ModuleEndpointMetadata("integrations"));
            group.MapGet("/plugins", (IIntegrationPluginRegistry plugins) => Results.Ok(plugins.All.Select(IntegrationMapping.ToDto).ToList()));
            group.MapGet("/instances", ListAsync);
            group.MapGet("/instances/{id:guid}", GetAsync);
            group.MapPost("/instances", CreateAsync);
            group.MapPut("/instances/{id:guid}", UpdateAsync);
            group.MapDelete("/instances/{id:guid}", DeleteAsync);
            group.MapPost("/instances/{id:guid}/validate", ValidateAsync);
            group.MapPost("/instances/{id:guid}/enable", EnableAsync);
            group.MapPost("/instances/{id:guid}/disable", DisableAsync);
            RefEndpoints.Map(group);
            Outbound.DestinationEndpoints.Map(group);
            return group;
        }

        internal static IResult Problem(int status, string title, string detail) => Mutation.Problem(status, title, detail);

        private static IResult NotFound(Guid id) => Problem(StatusCodes.Status404NotFound, "Integration not found", $"No integration instance {id:N}.");

        internal static IResult Invalid(Dictionary<string, List<string>> errors)
            => Results.ValidationProblem(errors.ToDictionary(e => e.Key, e => e.Value.ToArray()), title: "Invalid request");

        // ── Reads ──────────────────────────────────────────────────────────────

        private static async Task<IResult> ListAsync(Guid tenantId, string? state, string? plugin, int? limit, string? cursor, IntegrationsDbContext db,
            IIntegrationPluginRegistry plugins, TimeProvider clock, CancellationToken ct)
        {
            if (Paging.Validate(limit, cursor, out var take, out var after) is { } bad)
            {
                return bad;
            }
            IntegrationState? wanted = null;
            if (state is not null)
            {
                if (!Enum.TryParse<IntegrationState>(state, true, out var parsed) || !Enum.IsDefined(parsed))
                {
                    return Problem(StatusCodes.Status400BadRequest, "Invalid state", "state is one of Configured, Validated, Enabled, Degraded, Disabled, Failed.");
                }
                wanted = parsed;
            }
            var query = db.Instances.AsNoTracking().Where(i => i.TenantId == tenantId);
            if (wanted is { } s)
            {
                query = query.Where(i => i.State == s);
            }
            if (!string.IsNullOrEmpty(plugin))
            {
                query = query.Where(i => i.PluginKey == plugin);
            }
            if (after is not null)
            {
                var last = after.After;
                query = query.Where(i => i.Id.CompareTo(last) > 0);
            }
            var rows = await query.OrderBy(i => i.Id).Take(take + 1).ToListAsync(ct);
            var now = clock.GetUtcNow();
            var items = rows.Take(take).Select(i => IntegrationMapping.ToDto(i, plugins, now, detail: false)).ToList();
            return Results.Ok(new Page<IntegrationInstanceDto>(items, rows.Count > take ? new PageCursor("i", rows[take - 1].Id).Encode() : null));
        }

        private static async Task<IResult> GetAsync(Guid tenantId, Guid id, HttpContext http, IntegrationsDbContext db, IIntegrationPluginRegistry plugins, TimeProvider clock, CancellationToken ct)
        {
            var instance = await db.Instances.AsNoTracking().SingleOrDefaultAsync(i => i.TenantId == tenantId && i.Id == id, ct);
            if (instance is null)
            {
                return NotFound(id);
            }
            http.Response.Headers.ETag = IntegrationMapping.Etag(instance);
            return Results.Ok(IntegrationMapping.ToDto(instance, plugins, clock.GetUtcNow(), detail: http.User.IsInRole(CoreRoles.Admin)));
        }

        // ── Mutations ──────────────────────────────────────────────────────────

        /// <summary>The admin role, then the deployment's own tenant: a refusal of either is audited as Denied. Nothing is written for a caller who passes both.</summary>
        private static Task<(IModuleMutation? Mutation, IResult? Refused)> BeginAsync(HttpContext http, Guid tenantId, string operation, string? target, CancellationToken ct)
            => BeginAdminAsync(http, tenantId, $"integrations.instance.{operation}", TargetType, target, ct);

        /// <summary>The same two checks for any of the module's admin mutations: <paramref name="operation"/> is the whole audit operation (<c>integrations.mapping.declare</c>).</summary>
        internal static async Task<(IModuleMutation? Mutation, IResult? Refused)> BeginAdminAsync(HttpContext http, Guid tenantId, string operation, string targetType, string? target, CancellationToken ct)
        {
            var mutation = http.RequestServices.GetRequiredService<IModuleMutations>().Begin(http, tenantId, operation, targetType);
            if (await mutation.RequireAsync(target, ct, CoreRoles.Admin) is { } denied)
            {
                return (null, denied);
            }
            var deployment = http.RequestServices.GetRequiredService<IOptions<PlatformOptions>>().Value.TenantKey;
            if ((string?)http.Items[TelemetryEndpoints.TenantKeyItem] != deployment)
            {
                mutation.Audit(ModuleAuditOutcome.Denied, target, new Dictionary<string, string> { ["reason"] = "tenant" });
                await mutation.SaveAsync(ct);
                return (null, Problem(StatusCodes.Status403Forbidden, "Forbidden", "Integrations are changed only by this deployment."));
            }
            return (mutation, null);
        }

        private static Dictionary<string, string> AuditData(IntegrationInstance i) => new()
        {
            ["plugin"] = i.PluginKey, ["state"] = i.State.ToString(), ["hash"] = i.ValidatedHash ?? IntegrationHash.Of(i),
        };

        /// <summary>Saves the module's rows with the audit record, and turns a lost race (concurrency token) or a taken name into the refusal.</summary>
        internal static async Task<IResult?> SaveAsync(IModuleMutation mutation, int staleStatus, string staleTitle, CancellationToken ct)
        {
            try
            {
                await mutation.SaveAsync(ct);
                return null;
            }
            catch (DbUpdateConcurrencyException)
            {
                return Problem(staleStatus, staleTitle, "The integration changed since you read it. Read it again.");
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return Problem(StatusCodes.Status409Conflict, "Name taken", "An integration with this name already exists.");
            }
        }

        private static async Task<IResult> CreateAsync(Guid tenantId, IntegrationInstanceRequest request, HttpContext http, IntegrationsDbContext db, IIntegrationPluginRegistry plugins,
            IOptions<IntegrationsOptions> options, TimeProvider clock, CancellationToken ct)
        {
            var (mutation, refused) = await BeginAsync(http, tenantId, "create", null, ct);
            if (mutation is null)
            {
                return refused!;
            }
            if (string.IsNullOrEmpty(request.PluginKey))
            {
                return Invalid(new() { ["pluginKey"] = ["is required"] });
            }
            if (!plugins.TryGet(request.PluginKey, out var descriptor))
            {
                return Problem(StatusCodes.Status409Conflict, "Plugin not installed", $"No integration plugin '{request.PluginKey}' is installed.");
            }
            var (normalized, errors) = Normalize(request, descriptor, options.Value);
            if (normalized is null)
            {
                return Invalid(errors);
            }

            await mutation.BeginTransactionAsync(ct);
            if (await mutation.ReplayAsync("POST /instances", request, ct) is { } replay)
            {
                return replay;
            }
            // Creates in one tenant take turns from here to the commit, so the count below is the count the new row is added to.
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({WorkerLease.KeyOf($"integrations:create:{tenantId}")})", ct);
            if (await db.Instances.CountAsync(i => i.TenantId == tenantId, ct) >= options.Value.MaxInstances)
            {
                return Problem(StatusCodes.Status409Conflict, "Too many integrations", $"This deployment has at most {options.Value.MaxInstances} integration instances.");
            }
            var key = normalized.Name.ToLowerInvariant();
            if (await db.Instances.AnyAsync(i => i.TenantId == tenantId && i.NameKey == key, ct))
            {
                return Problem(StatusCodes.Status409Conflict, "Name taken", "An integration with this name already exists.");
            }
            var now = clock.GetUtcNow();
            var instance = new IntegrationInstance
            {
                TenantId = tenantId, PluginKey = descriptor.Key, Name = normalized.Name, Config = normalized.Config, ConfigVersion = descriptor.Config.Version,
                SecretRefs = normalized.Refs, Scope = normalized.Scope, IntervalSeconds = normalized.Interval, State = IntegrationState.Configured,
                CreatedBy = mutation.Actor, CreatedAt = now, UpdatedBy = mutation.Actor, UpdatedAt = now,
            };
            db.Instances.Add(instance);
            mutation.Audit(ModuleAuditOutcome.Succeeded, instance.Id.ToString(), AuditData(instance));
            var dto = IntegrationMapping.ToDto(instance, plugins, now, detail: true);
            var result = mutation.Remember(StatusCodes.Status201Created, dto, now);
            if (await SaveAsync(mutation, StatusCodes.Status409Conflict, "Integration changed", ct) is { } problem)
            {
                return problem;
            }
            http.Response.Headers.Location = $"{http.Request.Path}/{instance.Id}";
            http.Response.Headers.ETag = IntegrationMapping.Etag(instance);
            return result;
        }

        private static async Task<IResult> UpdateAsync(Guid tenantId, Guid id, IntegrationInstanceRequest request, HttpContext http, IntegrationsDbContext db,
            IIntegrationPluginRegistry plugins, IOptions<IntegrationsOptions> options, TimeProvider clock, Health.IntegrationHealthState runs, CancellationToken ct)
        {
            var (mutation, refused) = await BeginAsync(http, tenantId, "update", id.ToString(), ct);
            if (mutation is null)
            {
                return refused!;
            }
            var instance = await db.Instances.SingleOrDefaultAsync(i => i.TenantId == tenantId && i.Id == id, ct);
            if (instance is null)
            {
                return NotFound(id);
            }
            if (PreconditionFailure(http, instance) is { } precondition)
            {
                return precondition;
            }
            if (!plugins.TryGet(instance.PluginKey, out var descriptor))
            {
                return Problem(StatusCodes.Status409Conflict, "Plugin not installed", $"The plugin '{instance.PluginKey}' is not installed, so its configuration can't be checked.");
            }
            if (request.PluginKey is not null && request.PluginKey != instance.PluginKey)
            {
                return Invalid(new() { ["pluginKey"] = ["can't be changed"] });
            }
            var (normalized, errors) = Normalize(request, descriptor, options.Value);
            if (normalized is null)
            {
                return Invalid(errors);
            }
            var key = normalized.Name.ToLowerInvariant();
            if (await db.Instances.AnyAsync(i => i.TenantId == tenantId && i.NameKey == key && i.Id != id, ct))
            {
                return Problem(StatusCodes.Status409Conflict, "Name taken", "An integration with this name already exists.");
            }
            var definitionChanged = normalized.Config != IntegrationJson.Canonical(instance.Config) || normalized.Scope != IntegrationJson.Canonical(instance.Scope)
                || normalized.Refs != IntegrationJson.Canonical(instance.SecretRefs) || normalized.Interval != instance.IntervalSeconds || descriptor.Config.Version != instance.ConfigVersion;
            var now = clock.GetUtcNow();
            if (!definitionChanged && normalized.Name == instance.Name)
            {
                http.Response.Headers.ETag = IntegrationMapping.Etag(instance);
                return Results.Ok(IntegrationMapping.ToDto(instance, plugins, now, detail: true));
            }
            instance.Name = normalized.Name;
            if (definitionChanged)
            {
                // The change makes whatever was validated stale and stops runs: the version bump drops a run's outcome, the token and schedule go with it.
                instance.Config = normalized.Config;
                instance.ConfigVersion = descriptor.Config.Version;
                instance.Scope = normalized.Scope;
                instance.SecretRefs = normalized.Refs;
                instance.IntervalSeconds = normalized.Interval;
                instance.State = IntegrationState.Configured;
                instance.StateReason = null;
                instance.ValidatedHash = null;
                instance.LastValidation = null;
                instance.RunToken = null;
                instance.NextRunAt = null;
                instance.ConsecutiveFailures = 0;
                instance.LastFailure = null;
                instance.LastFailureDetail = null;
                Touch(instance, mutation.Actor, now);
            }
            else
            {
                // A rename changes nothing a run depends on: the version stays, so a run in flight keeps its outcome. The row version moves, so a second
                // writer holding the old tag loses.
                instance.RowVersion++;
                instance.UpdatedBy = mutation.Actor;
                instance.UpdatedAt = now;
            }
            mutation.Audit(ModuleAuditOutcome.Succeeded, id.ToString(), AuditData(instance));
            if (await SaveAsync(mutation, StatusCodes.Status412PreconditionFailed, "Integration changed", ct) is { } problem)
            {
                return problem;
            }
            if (definitionChanged)
            {
                runs.Cancel(id);
            }
            http.Response.Headers.ETag = IntegrationMapping.Etag(instance);
            return Results.Ok(IntegrationMapping.ToDto(instance, plugins, now, detail: true));
        }

        private static async Task<IResult> DeleteAsync(Guid tenantId, Guid id, HttpContext http, IntegrationsDbContext db, CancellationToken ct)
        {
            var (mutation, refused) = await BeginAsync(http, tenantId, "delete", id.ToString(), ct);
            if (mutation is null)
            {
                return refused!;
            }
            var instance = await db.Instances.SingleOrDefaultAsync(i => i.TenantId == tenantId && i.Id == id, ct);
            if (instance is null)
            {
                return NotFound(id);
            }
            if (PreconditionFailure(http, instance) is { } precondition)
            {
                return precondition;
            }
            if (instance.State is not (IntegrationState.Configured or IntegrationState.Validated or IntegrationState.Disabled))
            {
                return Problem(StatusCodes.Status409Conflict, "Integration is running", "Disable the integration before deleting it.");
            }
            // The checkpoints go with it: the foreign key cascades.
            db.Instances.Remove(instance);
            mutation.Audit(ModuleAuditOutcome.Succeeded, id.ToString(), AuditData(instance));
            if (await SaveAsync(mutation, StatusCodes.Status412PreconditionFailed, "Integration changed", ct) is { } problem)
            {
                return problem;
            }
            return Results.NoContent();
        }

        /// <summary><c>If-Match</c> is required (428) and must be the instance's current version (412).</summary>
        private static IResult? PreconditionFailure(HttpContext http, IntegrationInstance instance) => PreconditionFailure(http, instance.RowVersion);

        internal static IResult? PreconditionFailure(HttpContext http, int rowVersion)
        {
            var match = http.Request.Headers.IfMatch.ToString();
            if (match.Trim().Length == 0)
            {
                return Problem(StatusCodes.Status428PreconditionRequired, "If-Match required", "Send the ETag you read in If-Match.");
            }
            // A list of tags, weak ones (W/"3") and * are all forms of If-Match: any tag that is the current version, or *, satisfies it.
            var current = rowVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var satisfied = match.Split(',').Select(t => t.Trim()).Any(t => t == "*" || (t.StartsWith("W/", StringComparison.Ordinal) ? t[2..] : t).Trim('"') == current && t.Contains('"'));
            return satisfied
                ? null
                : Problem(StatusCodes.Status412PreconditionFailed, "Integration changed", "Someone changed this integration since you read it. Read it again.");
        }

        private static void Touch(IntegrationInstance instance, string actor, DateTimeOffset now)
        {
            instance.Version++;
            instance.RowVersion++;
            instance.UpdatedBy = actor;
            instance.UpdatedAt = now;
        }

        // ── Request checks ─────────────────────────────────────────────────────

        private sealed record Normalized(string Name, string Config, string Scope, string Refs, int Interval);

        /// <summary>The request checked against the plugin: the normalized (canonical) values, or the errors keyed by field for the 400.</summary>
        private static (Normalized? Value, Dictionary<string, List<string>> Errors) Normalize(IntegrationInstanceRequest request, IntegrationDescriptor descriptor, IntegrationsOptions options)
        {
            var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void Add(string key, string message)
            {
                if (!errors.TryGetValue(key, out var list))
                {
                    errors[key] = list = [];
                }
                list.Add(message);
            }

            var name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 64 || name.Any(char.IsControl))
            {
                Add("name", "is required: 1 to 64 characters, no control characters");
            }
            var empty = JsonDocument.Parse("{}").RootElement;
            var config = request.Config is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } c ? c : empty;
            var scope = request.Scope is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } s ? s : empty;
            foreach (var (key, list) in IntegrationConfigValidator.Validate(descriptor.Config, config, "config", IntegrationConfigValidator.MaxConfigBytes))
            {
                list.ForEach(m => Add(key, m));
            }
            foreach (var (key, list) in IntegrationConfigValidator.Validate(descriptor.Scope, scope, "scope", IntegrationConfigValidator.MaxScopeBytes))
            {
                list.ForEach(m => Add(key, m));
            }

            var refs = request.SecretRefs ?? [];
            foreach (var (secret, reference) in refs)
            {
                if (!descriptor.Secrets.Any(d => d.Name == secret))
                {
                    Add($"secretRefs.{secret}", "is not a secret of this plugin");
                }
                else if (SecretReference.Error(reference, options.SecretEnvPrefix, options.SecretDirectory) is { } why)
                {
                    Add($"secretRefs.{secret}", why);
                }
            }
            foreach (var spec in descriptor.Secrets.Where(d => d.Required && !refs.ContainsKey(d.Name)))
            {
                Add($"secretRefs.{spec.Name}", "is required");
            }

            var interval = request.IntervalSeconds ?? (int)descriptor.DefaultInterval.TotalSeconds;
            if (interval < descriptor.MinInterval.TotalSeconds || interval > TimeSpan.FromHours(24).TotalSeconds)
            {
                Add("intervalSeconds", $"must be between {(int)descriptor.MinInterval.TotalSeconds} and {(int)TimeSpan.FromHours(24).TotalSeconds}");
            }
            return errors.Count > 0
                ? (null, errors)
                : (new Normalized(name!, IntegrationJson.Canonical(config), IntegrationJson.Canonical(scope),
                    IntegrationJson.Canonical(JsonSerializer.SerializeToElement(refs.OrderBy(r => r.Key, StringComparer.Ordinal).ToDictionary(r => r.Key, r => r.Value))), interval), errors);
        }
    }
}
