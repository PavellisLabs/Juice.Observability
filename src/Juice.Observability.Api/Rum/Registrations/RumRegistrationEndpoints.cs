using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Api.Rum.Gateway;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Rum.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Rum.Registrations
{
    /// <summary>Unset limits take the profile's defaults (architecture O-1).</summary>
    public sealed record RumRegistrationRequest(string ServiceNamespace, string ServiceName, string Environment, string Profile,
        IReadOnlyList<string> AllowedOrigins, IReadOnlyList<string>? PropagationOrigins, IReadOnlyList<string>? QueryAllowlist,
        double? SampleRate, int? RetentionDays, int? RatePerKeyPerSecond, int? RatePerClientPerMinute);

    public sealed record RumRegistrationUpdate(IReadOnlyList<string> AllowedOrigins, IReadOnlyList<string> PropagationOrigins,
        IReadOnlyList<string> QueryAllowlist, string Profile, double SampleRate, int RetentionDays, int RatePerKeyPerSecond,
        int RatePerClientPerMinute, bool Disabled);

    public sealed record RumRegistrationDto(Guid SourceId, Guid ServiceId, string ServiceNamespace, string ServiceName, string Environment,
        string Profile, IReadOnlyList<string> AllowedOrigins, IReadOnlyList<string> PropagationOrigins, IReadOnlyList<string> QueryAllowlist,
        double SampleRate, int RetentionDays, int RatePerKeyPerSecond, int RatePerClientPerMinute, bool Disabled, int Version, IReadOnlyList<RumAppKeyDto> Keys);

    /// <summary>The key is an identifier the page carries, not a secret (W-79), so it is listed in full.</summary>
    public sealed record RumAppKeyDto(Guid Id, string Key, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);

    /// <summary>
    /// Browser applications and their app keys (RUM-1c, W-79), admin only and in the deployment's tenant only. A registration is a <c>Browser</c> service,
    /// a <c>Browser</c> source and its settings; it is disabled, never deleted. Every write takes the snapshot lock, then writes the Gateway's snapshot
    /// before it commits.
    /// </summary>
    internal static partial class RumRegistrationEndpoints
    {
        public const int MaxActiveKeys = 2;
        private const int MaxOrigins = 20;
        private const int MaxQueryNames = 10;

        public static RouteGroupBuilder MapRumRegistrationEndpoints(this RouteGroupBuilder tenant)
        {
            tenant.MapGet("/rum/registrations", ListAsync);
            tenant.MapPost("/rum/registrations", CreateAsync);
            tenant.MapPut("/rum/registrations/{sourceId:guid}", UpdateAsync);
            tenant.MapPost("/rum/registrations/{sourceId:guid}/keys", IssueKeyAsync);
            tenant.MapDelete("/rum/registrations/{sourceId:guid}/keys/{keyId:guid}", RevokeKeyAsync);
            return tenant;
        }

        [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,62}\z", RegexOptions.CultureInvariant)]
        private static partial Regex ServiceName();

        [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,64}\z", RegexOptions.CultureInvariant)]
        private static partial Regex QueryName();

        [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant)]
        private static partial Regex EnvironmentName();

        private sealed record Settings(List<string> AllowedOrigins, List<string> PropagationOrigins, List<string> QueryAllowlist, string Profile,
            double SampleRate, int RetentionDays, int RatePerKeyPerSecond, int RatePerClientPerMinute);

        /// <summary>Canonical (<see cref="RumOrigin"/>) and de-duplicated, <paramref name="min"/> to 20 of them.</summary>
        internal static List<string> Origins(IReadOnlyList<string>? raw, string field, int min, List<string> errors)
        {
            var origins = new List<string>();
            foreach (var value in raw ?? [])
            {
                if (!RumOrigin.TryNormalize(value, out var origin))
                {
                    errors.Add($"{field} holds something that is not an origin: scheme://host[:port], no path, no wildcard.");
                    return [];
                }
                if (!origins.Contains(origin)) origins.Add(origin);
            }
            if (origins.Count < min || origins.Count > MaxOrigins) errors.Add($"{field} holds {min} to {MaxOrigins} origins.");
            return origins;
        }

        private static Settings Check(IReadOnlyList<string>? allowed, IReadOnlyList<string>? propagation, IReadOnlyList<string>? query, string? profile,
            double sample, int retention, int perKey, int perClient, List<string> errors)
        {
            if (profile is not ("internal" or "public")) errors.Add("profile is internal or public.");
            var names = (query ?? []).Distinct().ToList();
            if (names.Count > MaxQueryNames || names.Any(n => n is null || !QueryName().IsMatch(n))) errors.Add($"queryAllowlist holds at most {MaxQueryNames} names of letters, digits, '_', '.' and '-'.");
            if (!(sample is >= 0 and <= 1)) errors.Add("sampleRate is 0 to 1.");
            if (retention is < 1 or > 90) errors.Add("retentionDays is 1 to 90.");
            if (perKey is < 1 or > 10000) errors.Add("ratePerKeyPerSecond is 1 to 10000.");
            if (perClient is < 1 or > 6000) errors.Add("ratePerClientPerMinute is 1 to 6000.");
            return new(Origins(allowed, "allowedOrigins", 1, errors), Origins(propagation, "propagationOrigins", 0, errors), names, profile ?? "", sample, retention, perKey, perClient);
        }

        private static void Apply(RumRegistration registration, Settings settings)
        {
            registration.AllowedOrigins = settings.AllowedOrigins;
            registration.PropagationOrigins = settings.PropagationOrigins;
            registration.QueryAllowlist = settings.QueryAllowlist;
            registration.Profile = settings.Profile;
            registration.SampleRate = (float)settings.SampleRate;
            registration.RetentionDays = (short)settings.RetentionDays;
            registration.RatePerKeyPerSecond = settings.RatePerKeyPerSecond;
            registration.RatePerClientPerMinute = settings.RatePerClientPerMinute;
        }

        private static RumAppKeyDto ToDto(RumAppKeyRow key) => new(key.Id, key.Key, key.CreatedAt, key.RevokedAt);

        private static RumRegistrationDto ToDto(RumRegistration r, Service service, IEnumerable<RumAppKeyRow> keys) => new(r.SourceId, service.Id, service.Namespace, service.Name,
            r.Environment, r.Profile, r.AllowedOrigins, r.PropagationOrigins, r.QueryAllowlist, RumSnapshotFile.SampleRate(r), r.RetentionDays, r.RatePerKeyPerSecond,
            r.RatePerClientPerMinute, r.DisabledAt is not null, r.Version, [.. keys.Select(ToDto)]);

        private static Dictionary<string, string> KeyAudit(RumAppKeyRow key) => new() { ["source"] = key.SourceId.ToString(), ["last4"] = key.Key[^4..] };

        private static RumAppKeyRow NewKey(HttpContext http, PlatformDbContext db, RumDbContext rum, Guid tenantId, Guid sourceId, string actor, DateTimeOffset now)
        {
            var key = new RumAppKeyRow
            {
                TenantId = tenantId, SourceId = sourceId, Key = "jrk_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), CreatedBy = actor, CreatedAt = now,
            };
            rum.AppKeys.Add(key);
            new Mutation(http, db, tenantId, "rum-app-key.issue", "rum-app-key").Audit(AuditOutcome.Succeeded, key.Id.ToString(), KeyAudit(key));
            return key;
        }

        /// <summary>The core's transaction, the rum context in it, and the snapshot lock: writes and key counts run one at a time.</summary>
        private static async Task<IDbContextTransaction> BeginAsync(PlatformDbContext db, RumDbContext rum, CancellationToken ct)
        {
            var transaction = await db.Database.BeginTransactionAsync(ct);
            await rum.Database.UseTransactionAsync(transaction.GetDbTransaction(), ct);
            await RumSnapshotFile.LockAsync(db, ct);
            return transaction;
        }

        /// <summary>The snapshot before the commit: if it can't be written, nothing commits and the Gateway keeps the old file.</summary>
        private static async Task CommitAsync(PlatformDbContext db, RumDbContext rum, RumSnapshotFile snapshot, IDbContextTransaction transaction, CancellationToken ct)
        {
            await db.SaveChangesAsync(ct);
            await rum.SaveChangesAsync(ct);
            await snapshot.WriteAsync(db, rum, ct);
            await transaction.CommitAsync(ct);
        }

        private static async Task<IResult> ListAsync(Guid tenantId, HttpContext http, PlatformDbContext db, RumDbContext rum, IOptions<PlatformOptions> platform, CancellationToken ct)
        {
            if (!http.User.IsInRole(Roles.Admin))
            {
                return Mutation.Problem(StatusCodes.Status403Forbidden, "Forbidden", $"This needs the {Roles.Admin} role.");
            }
            if (TelemetrySourceEndpoints.NotTheDeploymentsTenant(http, platform) is { } other) return other;
            var registrations = await rum.Registrations.AsNoTracking().Where(r => r.TenantId == tenantId).ToListAsync(ct);
            var keys = (await rum.AppKeys.AsNoTracking().Where(k => k.TenantId == tenantId).OrderBy(k => k.CreatedAt).ToListAsync(ct)).ToLookup(k => k.SourceId);
            var services = await db.Services.AsNoTracking().Where(s => s.TenantId == tenantId && s.Kind == ServiceKind.Browser).ToDictionaryAsync(s => s.Id, ct);
            return Results.Ok(registrations.Select(r => ToDto(r, services[r.ServiceId], keys[r.SourceId]))
                .OrderBy(d => d.ServiceNamespace, StringComparer.Ordinal).ThenBy(d => d.ServiceName, StringComparer.Ordinal).ThenBy(d => d.Environment, StringComparer.Ordinal).ToList());
        }

        private static async Task<IResult> CreateAsync(Guid tenantId, RumRegistrationRequest? request, HttpContext http, PlatformDbContext db, RumDbContext rum,
            RumSnapshotFile snapshot, IOptions<PlatformOptions> platform, TimeProvider clock, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "rum-registration.create", "rum-registration");
            if (await mutation.RequireAsync(null, ct, Roles.Admin) is { } denied) return denied;
            if (TelemetrySourceEndpoints.NotTheDeploymentsTenant(http, platform) is { } other) return other;
            if (request is null) return Mutation.Invalid(["A registration is required."]);
            var (ns, name, environment) = (request.ServiceNamespace ?? "", request.ServiceName ?? "", request.Environment ?? "");
            var errors = new List<string>();
            if (!ServiceName().IsMatch(ns) || !ServiceName().IsMatch(name)) errors.Add("serviceNamespace and serviceName are 1 to 63 of a-z, 0-9, '.', '_' and '-', starting with a letter or digit.");
            if (!EnvironmentName().IsMatch(environment)) errors.Add("environment is 1 to 64 of letters, digits, '.', '_' and '-'.");
            // The source is named after the registration, and a source name is at most 100 characters.
            var sourceName = $"browser:{ns}/{name}/{environment}";
            if (sourceName.Length > 100) errors.Add("browser:<serviceNamespace>/<serviceName>/<environment> is at most 100 characters.");
            var (sample, retention, perKey, perClient) = request.Profile == "public" ? (0.1, 7, 500, 120) : (1.0, 30, 100, 600);
            var settings = Check(request.AllowedOrigins, request.PropagationOrigins, request.QueryAllowlist, request.Profile, request.SampleRate ?? sample,
                request.RetentionDays ?? retention, request.RatePerKeyPerSecond ?? perKey, request.RatePerClientPerMinute ?? perClient, errors);
            if (errors.Count > 0) return Mutation.Invalid(errors);

            await using var transaction = await BeginAsync(db, rum, ct);
            var service = await db.Services.SingleOrDefaultAsync(s => s.TenantId == tenantId && s.Namespace == ns && s.Name == name, ct);
            if (service is { Kind: not ServiceKind.Browser })
            {
                return Mutation.Problem(StatusCodes.Status409Conflict, "A backend service has this name", $"{ns}/{name} is a backend service. A browser application needs a name of its own.");
            }
            if (await db.TelemetrySources.AnyAsync(s => s.TenantId == tenantId && s.Name == sourceName, ct))
            {
                return Mutation.Problem(StatusCodes.Status409Conflict, "Registered already", $"{ns}/{name} has a registration in {environment}.");
            }
            var now = clock.GetUtcNow();
            if (service is null)
            {
                service = new Service { TenantId = tenantId, Namespace = ns, Name = name, Kind = ServiceKind.Browser, FirstSeen = now, LastSeen = now };
                db.Services.Add(service);
            }
            var source = new TelemetrySource { TenantId = tenantId, Name = sourceName, Kind = TelemetrySourceKind.Browser, CreatedBy = mutation.Actor, CreatedAt = now };
            db.TelemetrySources.Add(source);
            var registration = new RumRegistration
            {
                SourceId = source.Id, TenantId = tenantId, ServiceId = service.Id, Environment = environment, Profile = settings.Profile, CreatedBy = mutation.Actor,
                CreatedAt = now, UpdatedAt = now, Version = 1,
            };
            Apply(registration, settings);
            rum.Registrations.Add(registration);
            mutation.Audit(AuditOutcome.Succeeded, source.Id.ToString(), new() { ["service"] = $"{ns}/{name}", ["environment"] = environment });
            var key = NewKey(http, db, rum, tenantId, source.Id, mutation.Actor, now);
            await CommitAsync(db, rum, snapshot, transaction, ct);
            return Results.Created($"/api/v1/tenants/{tenantId}/rum/registrations/{source.Id}", ToDto(registration, service, [key]));
        }

        /// <summary>The whole settings, over the version read (<c>If-Match</c>). <c>disabled</c> takes it out of the snapshot; its keys and rows stay.</summary>
        private static async Task<IResult> UpdateAsync(Guid tenantId, Guid sourceId, RumRegistrationUpdate? request, HttpContext http, PlatformDbContext db, RumDbContext rum,
            RumSnapshotFile snapshot, IOptions<PlatformOptions> platform, TimeProvider clock, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "rum-registration.update", "rum-registration");
            if (await mutation.RequireAsync(sourceId.ToString(), ct, Roles.Admin) is { } denied) return denied;
            if (TelemetrySourceEndpoints.NotTheDeploymentsTenant(http, platform) is { } other) return other;
            var match = http.Request.Headers.IfMatch.ToString().Trim();
            if (match.Length == 0)
            {
                return Mutation.Problem(StatusCodes.Status428PreconditionRequired, "If-Match required", "Send the version you read in If-Match, such as \"3\".");
            }
            if (request is null) return Mutation.Invalid(["A registration is required."]);
            var errors = new List<string>();
            var settings = Check(request.AllowedOrigins, request.PropagationOrigins, request.QueryAllowlist, request.Profile, request.SampleRate, request.RetentionDays,
                request.RatePerKeyPerSecond, request.RatePerClientPerMinute, errors);
            if (errors.Count > 0) return Mutation.Invalid(errors);

            await using var transaction = await BeginAsync(db, rum, ct);
            var registration = await rum.Registrations.SingleOrDefaultAsync(r => r.TenantId == tenantId && r.SourceId == sourceId, ct);
            if (registration is null)
            {
                return Mutation.Problem(StatusCodes.Status404NotFound, "Registration not found", "No such browser registration.");
            }
            if (match.Trim('"') != registration.Version.ToString(CultureInfo.InvariantCulture))
            {
                return Mutation.Problem(StatusCodes.Status412PreconditionFailed, "Registration changed", "Someone changed this registration since you read it. Read it again.");
            }
            var now = clock.GetUtcNow();
            var disabling = request.Disabled && registration.DisabledAt is null;
            Apply(registration, settings);
            registration.DisabledAt = request.Disabled ? registration.DisabledAt ?? now : null;
            registration.Version++;
            registration.UpdatedAt = now;
            new Mutation(http, db, tenantId, disabling ? "rum-registration.disable" : "rum-registration.update", "rum-registration")
                .Audit(AuditOutcome.Succeeded, sourceId.ToString(), new()
                {
                    ["version"] = registration.Version.ToString(CultureInfo.InvariantCulture), ["allowedOrigins"] = string.Join(',', registration.AllowedOrigins),
                    ["disabled"] = request.Disabled ? "true" : "false",
                });
            var service = await db.Services.AsNoTracking().SingleAsync(s => s.Id == registration.ServiceId, ct);
            var keys = await rum.AppKeys.AsNoTracking().Where(k => k.SourceId == sourceId).OrderBy(k => k.CreatedAt).ToListAsync(ct);
            await CommitAsync(db, rum, snapshot, transaction, ct);
            return Results.Ok(ToDto(registration, service, keys));
        }

        /// <summary>A second key, for a rotation: a third is refused until one is revoked.</summary>
        private static async Task<IResult> IssueKeyAsync(Guid tenantId, Guid sourceId, HttpContext http, PlatformDbContext db, RumDbContext rum, RumSnapshotFile snapshot,
            IOptions<PlatformOptions> platform, TimeProvider clock, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "rum-app-key.issue", "rum-app-key");
            if (await mutation.RequireAsync(null, ct, Roles.Admin) is { } denied) return denied;
            if (TelemetrySourceEndpoints.NotTheDeploymentsTenant(http, platform) is { } other) return other;

            await using var transaction = await BeginAsync(db, rum, ct);
            if (!await rum.Registrations.AnyAsync(r => r.TenantId == tenantId && r.SourceId == sourceId, ct))
            {
                return Mutation.Problem(StatusCodes.Status404NotFound, "Registration not found", "No such browser registration.");
            }
            if (await rum.AppKeys.CountAsync(k => k.SourceId == sourceId && k.RevokedAt == null, ct) >= MaxActiveKeys)
            {
                return Mutation.Problem(StatusCodes.Status409Conflict, "Two keys are active", "Revoke the old key before issuing another.");
            }
            var key = NewKey(http, db, rum, tenantId, sourceId, mutation.Actor, clock.GetUtcNow());
            await CommitAsync(db, rum, snapshot, transaction, ct);
            return Results.Created($"/api/v1/tenants/{tenantId}/rum/registrations/{sourceId}/keys/{key.Id}", ToDto(key));
        }

        /// <summary>Out of the snapshot before the revocation commits, so the Gateway refuses the key on its next read. Revoking twice changes nothing.</summary>
        private static async Task<IResult> RevokeKeyAsync(Guid tenantId, Guid sourceId, Guid keyId, HttpContext http, PlatformDbContext db, RumDbContext rum,
            RumSnapshotFile snapshot, IOptions<PlatformOptions> platform, TimeProvider clock, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "rum-app-key.revoke", "rum-app-key");
            if (await mutation.RequireAsync(keyId.ToString(), ct, Roles.Admin) is { } denied) return denied;
            if (TelemetrySourceEndpoints.NotTheDeploymentsTenant(http, platform) is { } other) return other;

            await using var transaction = await BeginAsync(db, rum, ct);
            var key = await rum.AppKeys.SingleOrDefaultAsync(k => k.TenantId == tenantId && k.SourceId == sourceId && k.Id == keyId, ct);
            if (key is null)
            {
                return Mutation.Problem(StatusCodes.Status404NotFound, "Key not found", "No such key of this registration.");
            }
            if (key.RevokedAt is null)
            {
                key.RevokedAt = clock.GetUtcNow();
                key.RevokedBy = mutation.Actor;
                mutation.Audit(AuditOutcome.Succeeded, keyId.ToString(), KeyAudit(key));
                await CommitAsync(db, rum, snapshot, transaction, ct);
            }
            return Results.NoContent();
        }
    }
}
