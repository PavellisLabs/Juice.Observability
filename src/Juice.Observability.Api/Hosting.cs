using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api
{
    /// <summary>Configuration section <c>Auth</c>: the deployment's OIDC provider (requirements §6.1).</summary>
    public sealed class AuthOptions
    {
        public const string Section = "Auth";

        /// <summary>The issuer, for example <c>http://localhost:8080/realms/juice</c>.</summary>
        public string Authority { get; set; } = "";

        public string Audience { get; set; } = "juice-platform";

        /// <summary>Only for a local identity provider over plain HTTP.</summary>
        public bool RequireHttpsMetadata { get; set; } = true;

        /// <summary>
        /// A PEM file of the CA that signed the provider's certificate, trusted for its metadata and keys only (2.2, G1, #319). Empty: the system's
        /// trust store.
        /// </summary>
        public string CaFile { get; set; } = "";

        /// <summary>The claim naming the platform tenant the caller belongs to.</summary>
        public string TenantClaim { get; set; } = "platform_tenant";

        /// <summary>
        /// The claim carrying the caller's platform roles (<c>viewer</c>, <c>operator</c>, <c>admin</c>), a string or an array of strings, matched
        /// case-insensitively on the value. A provider that names its groups differently maps them on its side: there is no mapping table here.
        /// </summary>
        public string RoleClaim { get; set; } = DefaultRoleClaim;

        /// <summary>The claim carrying the caller's user name, the actor recorded in the audit trail.</summary>
        public string NameClaim { get; set; } = DefaultNameClaim;

        /// <summary>
        /// What makes a token a program's (a service principal: client credentials, app-only) and not a person's: it is never named as an assignee, never
        /// becomes an inbox subscriber. A list of rules (<c>Auth:MachineClaims:0:Claim</c> ...); a token is a machine's when ANY rule matches.
        /// Unset or empty: <see cref="MachineClaimRule.Defaults"/>. Setting it replaces the defaults, it doesn't add to them.
        /// </summary>
        public List<MachineClaimRule>? MachineClaims { get; set; }

        /// <summary>The configured rules, or the defaults when none are set.</summary>
        public IReadOnlyList<MachineClaimRule> EffectiveMachineClaims => ValidMachineClaims is { Count: > 0 } rules ? rules : MachineClaimRule.Defaults;

        /// <summary>The configured rules that are valid (see <see cref="MachineClaimRule.IsValid"/>); an invalid one is dropped, never a rule that matches too much or nothing.</summary>
        public List<MachineClaimRule>? ValidMachineClaims => MachineClaims?.Where(r => r.IsValid).ToList();

        /// <summary>How many configured rules are dropped as invalid.</summary>
        public int DroppedMachineClaims => MachineClaims?.Count(r => !r.IsValid) ?? 0;

        /// <summary>The one place that decides person or program: whether any rule matches this token.</summary>
        public bool IsMachine(ClaimsPrincipal user) => EffectiveMachineClaims.Any(rule => rule.Matches(user));

        public const string DefaultRoleClaim = "roles";
        public const string DefaultNameClaim = "preferred_username";

        /// <summary>The configured role claim, or the default when the setting is blank.</summary>
        public string EffectiveRoleClaim => string.IsNullOrWhiteSpace(RoleClaim) ? DefaultRoleClaim : RoleClaim.Trim();

        /// <summary>The configured name claim, or the default when the setting is blank.</summary>
        public string EffectiveNameClaim => string.IsNullOrWhiteSpace(NameClaim) ? DefaultNameClaim : NameClaim.Trim();
    }

    /// <summary>
    /// One rule of <c>Auth:MachineClaims</c>; every condition it names must hold. <see cref="Claim"/> is present, or has <see cref="Value"/> when that is set,
    /// or equals the value of the claim <see cref="SameAs"/> names; every claim of <see cref="Require"/> is present and none of <see cref="Forbid"/> is.
    /// Values compare exactly (ordinal). A rule with no <see cref="Claim"/> never matches.
    /// </summary>
    public sealed class MachineClaimRule
    {
        public string Claim { get; set; } = "";

        public string? Value { get; set; }

        public string? SameAs { get; set; }

        public string[]? Require { get; set; }

        public string[]? Forbid { get; set; }

        /// <summary>
        /// Chosen so that no provider's user token matches (the client claims alone, such as <c>azp</c> or Okta's <c>cid</c>, are on user tokens too).
        /// Keycloak service account: <c>client_id</c> equals <c>azp</c>. Entra app-only: <c>idtyp=app</c> (v2 optional claim), or <c>azp</c>/<c>appid</c>
        /// with <c>tid</c> and <c>oid</c> and no <c>scp</c> (a delegated token always has scopes). Okta client credentials: <c>cid</c> equals <c>sub</c>
        /// (a user's <c>sub</c> is their login). Auth0 machine to machine: <c>gty=client-credentials</c>.
        /// </summary>
        public static readonly IReadOnlyList<MachineClaimRule> Defaults =
        [
            new() { Claim = "client_id", SameAs = "azp" },
            new() { Claim = "idtyp", Value = "app" },
            new() { Claim = "azp", Require = ["tid", "oid"], Forbid = ["scp"] },
            new() { Claim = "appid", Require = ["tid", "oid"], Forbid = ["scp"] },
            new() { Claim = "cid", SameAs = "sub" },
            new() { Claim = "gty", Value = "client-credentials" },
        ];

        /// <summary>
        /// A rule needs a <see cref="Claim"/>; an optional setting is omitted or non-blank (an empty <see cref="Value"/> or <see cref="SameAs"/> would turn a
        /// comparison into a presence check, so it is refused: to test presence, omit <see cref="Value"/>), and so is each name in the lists.
        /// </summary>
        public bool IsValid => !string.IsNullOrWhiteSpace(Claim) && (Value is null || !string.IsNullOrWhiteSpace(Value)) && (SameAs is null || !string.IsNullOrWhiteSpace(SameAs))
            && (Require?.All(c => !string.IsNullOrWhiteSpace(c)) ?? true) && (Forbid?.All(c => !string.IsNullOrWhiteSpace(c)) ?? true);

        public bool Matches(ClaimsPrincipal user)
        {
            if (!IsValid) return false;
            var values = Values(user, Claim);
            if (values.Count == 0) return false;
            if (Value is { Length: > 0 } value && !values.Contains(value, StringComparer.Ordinal)) return false;
            if (SameAs is { Length: > 0 } other && !Values(user, other).Any(o => values.Contains(o, StringComparer.Ordinal))) return false;
            if (Require?.Any(c => Values(user, c).Count == 0) == true) return false;
            return Forbid?.All(c => Values(user, c).Count == 0) != false;
        }

        private static List<string> Values(ClaimsPrincipal user, string type)
            => user.FindAll(type.Trim()).Select(c => c.Value).Where(v => v.Length > 0).ToList();
    }

    public static class Roles
    {
        public const string Viewer = Extensibility.CoreRoles.Viewer;
        public const string Operator = Extensibility.CoreRoles.Operator;
        public const string Admin = Extensibility.CoreRoles.Admin;
    }

    public static class Policies
    {
        /// <summary>Read inventory, health and alerts: any platform role.</summary>
        public const string Read = Extensibility.CorePolicies.Read;

        /// <summary>Run the platform: operators and admins (the platform's own status, Phase 11 R7).</summary>
        public const string Operate = Extensibility.CorePolicies.Operate;
    }

    public static class HostingExtensions
    {
        public static IServiceCollection AddPlatformAuthentication(this IServiceCollection services, IConfiguration configuration)
        {
            var auth = configuration.GetSection(AuthOptions.Section).Get<AuthOptions>() ?? new AuthOptions();
            services.Configure<AuthOptions>(configuration.GetSection(AuthOptions.Section));
            if (auth.DroppedMachineClaims > 0)
            {
                services.AddSingleton<IHostedService>(sp => new MachineClaimsWarning(sp.GetRequiredService<ILogger<MachineClaimsWarning>>(), auth.DroppedMachineClaims));
            }
            var inbox = NotificationsInboxExtensions.IsEnabled(configuration);
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton<SecurityEvents>();
            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    options.Authority = auth.Authority;
                    options.Audience = auth.Audience;
                    options.RequireHttpsMetadata = auth.RequireHttpsMetadata;
                    if (auth.CaFile.Length > 0)
                    {
                        var handler = new SocketsHttpHandler();
                        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
                        {
                            TrustMode = X509ChainTrustMode.CustomRootTrust,
                            // A private CA publishes no revocation list.
                            RevocationMode = X509RevocationMode.NoCheck,
                        };
                        handler.SslOptions.CertificateChainPolicy.CustomTrustStore.ImportFromPemFile(auth.CaFile);
                        options.BackchannelHttpHandler = handler;
                    }
                    options.MapInboundClaims = false;
                    options.TokenValidationParameters.NameClaimType = auth.EffectiveNameClaim;
                    options.TokenValidationParameters.RoleClaimType = auth.EffectiveRoleClaim;
                    options.TokenValidationParameters.ValidateIssuer = true;
                    options.TokenValidationParameters.ValidateAudience = true;
                    options.TokenValidationParameters.ValidateLifetime = true;
                    // The inbox's hub (M54): a browser can't set a header on a WebSocket, so its token is read from the query, on the hub's path only.
                    options.Events = new JwtBearerEvents
                    {
                        OnMessageReceived = inbox ? NotificationsInboxExtensions.ReadHubToken : _ => Task.CompletedTask,
                        OnTokenValidated = context => { LowerCaseRoles(context.Principal, auth.EffectiveRoleClaim); return Task.CompletedTask; },
                        // Refusals are security events (ZT-1 G5). A request with no token is not one: it is challenged, not refused.
                        OnAuthenticationFailed = context => SecurityEvents.RecordAsync(context.HttpContext, SecurityEvents.Authenticate,
                            SecurityEvents.Reason(context.Exception), "anonymous"),
                        OnForbidden = context => SecurityEvents.RecordAsync(context.HttpContext, SecurityEvents.Authorize, "role", context.HttpContext.User.Actor()),
                    };
                });
            services.AddAuthorizationBuilder()
                .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
                .AddPolicy(Policies.Read, p => p.RequireRole(Roles.Viewer, Roles.Operator, Roles.Admin))
                .AddPolicy(Policies.Operate, p => p.RequireRole(Roles.Operator, Roles.Admin));
            return services;
        }

        /// <summary>
        /// Roles match case-insensitively on the value (<c>Admin</c> is <c>admin</c>), but <c>IsInRole</c> is exact: so each role value of the
        /// configured claim also gets its lower-case form. Only that claim's own values are touched, so no other claim can become a role.
        /// </summary>
        internal static void LowerCaseRoles(ClaimsPrincipal? principal, string roleClaim)
        {
            foreach (var identity in principal?.Identities ?? [])
            {
                foreach (var claim in identity.FindAll(roleClaim).ToList())
                {
                    var lower = claim.Value.ToLowerInvariant();
                    if (lower != claim.Value && !identity.HasClaim(roleClaim, lower))
                    {
                        identity.AddClaim(new Claim(roleClaim, lower));
                    }
                }
            }
        }

        /// <summary>RFC 9457 problem details on every error, carrying the correlation id and trace id.</summary>
        public static IServiceCollection AddPlatformProblemDetails(this IServiceCollection services)
            => services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
            {
                context.ProblemDetails.Extensions["correlationId"] = CorrelationId.Get(context.HttpContext);
                context.ProblemDetails.Extensions["traceId"] = System.Diagnostics.Activity.Current?.TraceId.ToString()
                    ?? context.HttpContext.TraceIdentifier;
            });

        public static IApplicationBuilder UseCorrelationId(this IApplicationBuilder app) => app.Use(async (context, next) =>
        {
            var id = CorrelationId.FromRequest(context.Request.Headers[CorrelationId.Header]);
            context.Items[CorrelationId.Header] = id;
            context.Response.Headers[CorrelationId.Header] = id;
            await next(context);
        });
    }

    public static partial class CorrelationId
    {
        public const string Header = "X-Correlation-Id";

        /// <summary>The caller's id when it is safe to echo (1–128 of <c>[A-Za-z0-9._-]</c>); otherwise a new one.</summary>
        public static string FromRequest(string? value)
            => value is { Length: > 0 and <= 128 } && Safe().IsMatch(value) ? value : Guid.CreateVersion7().ToString("N");

        public static string Get(HttpContext context)
            => context.Items.TryGetValue(Header, out var id) && id is string s ? s : context.TraceIdentifier;

        [GeneratedRegex("^[A-Za-z0-9._-]+$")]
        private static partial Regex Safe();
    }

    /// <summary>
    /// Ensures the one tenant of this deployment exists (requirements §4 step 6): creates it on first start, and stops the
    /// host when the database already holds a different tenant, so a mis-set <c>Platform:TenantKey</c> cannot attach
    /// telemetry of one tenant to another's records. Applies migrations first when <c>Database:Migrate</c> is true.
    /// </summary>
    public sealed partial class TenantProvisioner(IServiceScopeFactory scopes, IOptions<PlatformOptions> platform,
        IConfiguration configuration, ILogger<TenantProvisioner> logger) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            var key = platform.Value.TenantKey;
            // The tenant's Id (the tenant pattern, juice-docs decision record): a GUID in its standard form, never a name.
            PlatformOptions.TenantId(key);
            var previous = platform.Value.PreviousTenantKey is { Length: > 0 } old ? old : null;
            if (previous is not null && !TenantKey().IsMatch(previous))
            {
                throw new InvalidOperationException($"Platform:PreviousTenantKey '{previous}' must match {TenantKey()}");
            }
            // The platform's own telemetry is stamped with this name: no tenant had it, so none moves from it.
            if (string.Equals(previous, ReservedTenant.Key, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Platform:PreviousTenantKey '{previous}' is reserved for the platform's own telemetry (docs/platform-metrics.md)");
            }
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            if (configuration.GetValue("Database:Migrate", false))
            {
                await db.Database.MigrateAsync(cancellationToken);
            }
            else
            {
                await RequireMigratedAsync(db, cancellationToken);
            }
            var tenants = await db.Tenants.AsNoTracking().ToListAsync(cancellationToken);
            if (tenants.SingleOrDefault(t => t.Key == key) is not null)
            {
                // The warning for agents that haven't adopted the new tenant name is the agents module's now (core 2.0 M5 D2): the core doesn't read their table.
                return;
            }
            // The deployment moves from its old name to its Id: the one tenant is renamed, recorded, and kept (every row refers to it by its own id).
            // Only if it still has the old name, in one transaction with its audit record, so two replicas starting together rename it once.
            if (previous is not null && tenants.Count == 1 && tenants[0].Key == previous)
            {
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var renamed = await db.Tenants.Where(t => t.Id == tenants[0].Id && t.Key == previous)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.Key, key), cancellationToken);
                if (renamed == 1)
                {
                    db.AuditRecords.Add(new AuditRecord
                    {
                        TenantId = tenants[0].Id, Actor = "system", Operation = "tenant.rekey", TargetType = "tenant",
                        TargetId = tenants[0].Id.ToString(), Outcome = AuditOutcome.Succeeded,
                        Metadata = new() { ["from"] = previous, ["to"] = key },
                    });
                    await db.SaveChangesAsync(cancellationToken);
                }
                await transaction.CommitAsync(cancellationToken);
                if (renamed == 1)
                {
                    logger.LogWarning("Platform tenant {From} is now {To}: rewrite the telemetry stamped with the old name now (scripts/rekey-tenant.sh)", previous, key);
                }
                return;
            }
            if (tenants.Count > 0)
            {
                throw new InvalidOperationException(
                    $"The database belongs to tenant '{tenants[0].Key}', not the configured '{key}'. A single-tenant deployment holds one tenant. If '{tenants[0].Key}' is this deployment's old name, set it as Platform:PreviousTenantKey.");
            }
            var tenant = new PlatformTenant
            {
                Key = key,
                DisplayName = platform.Value.TenantDisplayName is { Length: > 0 } name ? name : key,
            };
            db.Tenants.Add(tenant);
            db.AuditRecords.Add(new AuditRecord
            {
                TenantId = tenant.Id, Actor = "system", Operation = "tenant.provision", TargetType = "tenant",
                TargetId = tenant.Id.ToString(), Outcome = AuditOutcome.Succeeded,
                Metadata = new() { ["key"] = key },
            });
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException) when (!cancellationToken.IsCancellationRequested)
            {
                // A replica starting at the same moment created it first (the key is unique): this one starts on that row.
                if (await db.Tenants.AsNoTracking().AnyAsync(t => t.Key == key, cancellationToken)) return;
                throw;
            }
            logger.LogInformation("Provisioned platform tenant {TenantKey} ({TenantId})", key, tenant.Id);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>
        /// Without <c>Database:Migrate</c> the API runs as a role that can't change the schema (G3): a database the migrator hasn't migrated, or
        /// hasn't granted this role, stops it with what to run rather than a bare permission error.
        /// </summary>
        private static async Task RequireMigratedAsync(PlatformDbContext db, CancellationToken ct)
        {
            try
            {
                if ((await db.Database.GetPendingMigrationsAsync(ct)).FirstOrDefault() is { } pending)
                {
                    throw new InvalidOperationException($"The platform schema has a migration that is not applied ({pending}) and Database:Migrate is false: " +
                        "run the migrator first (the host with Database:MigrateOnly=true, as the schema's owner), or start once with Database:Migrate=true.");
                }
                await db.Tenants.AnyAsync(ct);
            }
            catch (Npgsql.PostgresException e) when (e.SqlState == Npgsql.PostgresErrorCodes.InsufficientPrivilege)
            {
                throw new InvalidOperationException($"The database role this API connects as can't use the platform's tables ({e.MessageText}): " +
                    "run postgres/runtime-role.sh as the schema's owner after migrating (deploy/local's postgres-access does).", e);
            }
        }

        [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,62}$")]
        private static partial Regex TenantKey();
    }

    internal sealed class DatabaseHealthCheck(IServiceScopeFactory scopes) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            return await db.Database.CanConnectAsync(cancellationToken)
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("PostgreSQL is unreachable");
        }
    }

    internal static class ClaimsPrincipalExtensions
    {
        public static string Actor(this ClaimsPrincipal user) => user.Identity?.Name ?? user.FindFirstValue("sub") ?? "unknown";
    }
}

namespace Juice.Observability.Api
{
    /// <summary>Says once at startup that <c>Auth:MachineClaims</c> rules were dropped as invalid (no claim name, or an empty Value or SameAs).</summary>
    internal sealed class MachineClaimsWarning(ILogger<MachineClaimsWarning> logger, int dropped) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            logger.LogWarning("{Count} Auth:MachineClaims rule(s) ignored: a rule needs a Claim, and Value/SameAs/Require/Forbid entries must not be empty (omit Value to test presence).", dropped);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
