using Juice.Observability.Api.Sources;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Endpoints
{
    public sealed record SourceTokenDto(Guid Id, string Last4, string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt, string? RevokedBy, bool Active);

    public sealed record TelemetrySourceDto(Guid Id, string Name, string CreatedBy, DateTimeOffset CreatedAt, IReadOnlyList<SourceTokenDto> Tokens);

    /// <summary>The shared tokens of scripts/init.sh still accepted: their count, so what to move before they're turned off is visible.</summary>
    public sealed record LegacyTokensDto(bool Allowed, int Tokens);

    public sealed record TelemetrySourcesDto(bool Enabled, IReadOnlyList<TelemetrySourceDto> Items, LegacyTokensDto Legacy);

    /// <summary>The token itself, in this response only: it is never stored or shown again.</summary>
    public sealed record IssuedSourceTokenDto(Guid Id, Guid SourceId, string Token, string Last4, DateTimeOffset ExpiresAt);

    public sealed record TelemetrySourceRequest(string? Name);

    public sealed record SourceTokenRequest(int? ExpiresInDays);

    /// <summary>
    /// Telemetry sources and their OTLP tokens (ZT-1 G2, W-71), admin only. A token is bound to its source and this tenant when issued, expires
    /// (at most <see cref="SourceTokenOptions.MaxDays"/>), and a source holds at most two active ones, so a rotation overlaps. Issuing and revoking rewrite
    /// the Collector's token file before they commit; its file watch applies the change without a restart.
    /// </summary>
    public static class TelemetrySourceEndpoints
    {
        public const int MaxActive = 2;

        public static RouteGroupBuilder MapTelemetrySourceEndpoints(this RouteGroupBuilder tenant)
        {
            tenant.MapGet("/telemetry/sources", ListAsync);
            tenant.MapPost("/telemetry/sources", CreateAsync);
            tenant.MapPost("/telemetry/sources/{sourceId:guid}/tokens", IssueAsync);
            tenant.MapDelete("/telemetry/sources/{sourceId:guid}/tokens/{tokenId:guid}", RevokeAsync);
            return tenant;
        }

        private static bool Active(SourceToken t, DateTimeOffset now) => t.RevokedAt is null && t.ExpiresAt > now;

        private static IResult Off() => Mutation.Problem(StatusCodes.Status409Conflict, "Source tokens are off",
            "Set Otlp:SourceTokens:File to the Collector's token file (docs/telemetry-sources.md).");

        /// <summary>
        /// The Collector stamps every request with the deployment's tenant (<c>Platform:TenantKey</c>), whatever tenant a token was issued under, so a
        /// token of another tenant would write into this one. Sources belong to the deployment's tenant only, until the tenant is in the token.
        /// </summary>
        internal static IResult? NotTheDeploymentsTenant(HttpContext http, IOptions<Discovery.PlatformOptions> platform) =>
            platform.Value.TenantKey is { Length: > 0 } key && (string?)http.Items[TelemetryEndpoints.TenantKeyItem] == key ? null
                : Mutation.Problem(StatusCodes.Status409Conflict, "Not this deployment",
                    "Telemetry sources belong to this deployment, whose Collector stamps their telemetry.");

        private static async Task<IResult> ListAsync(Guid tenantId, HttpContext http, PlatformDbContext db, SourceTokenFile file, IOptions<SourceTokenOptions> options,
            IOptions<Discovery.PlatformOptions> platform, TimeProvider clock, CancellationToken ct)
        {
            if (!http.User.IsInRole(Roles.Admin))
            {
                return Mutation.Problem(StatusCodes.Status403Forbidden, "Forbidden", $"This needs the {Roles.Admin} role.");
            }
            if (NotTheDeploymentsTenant(http, platform) is { } other) return other;
            var now = clock.GetUtcNow();
            var sources = await db.TelemetrySources.AsNoTracking().Where(s => s.TenantId == tenantId).OrderBy(s => s.Name).ToListAsync(ct);
            var tokens = (await db.SourceTokens.AsNoTracking().Where(t => t.TenantId == tenantId).OrderByDescending(t => t.CreatedAt).ToListAsync(ct)).ToLookup(t => t.SourceId);
            var items = sources.Select(s => new TelemetrySourceDto(s.Id, s.Name, s.CreatedBy, s.CreatedAt,
                tokens[s.Id].Select(t => new SourceTokenDto(t.Id, t.Last4, t.CreatedBy, t.CreatedAt, t.ExpiresAt, t.RevokedAt, t.RevokedBy, Active(t, now))).ToList())).ToList();
            return Results.Ok(new TelemetrySourcesDto(file.Enabled, items, new LegacyTokensDto(options.Value.AllowLegacy, file.Enabled ? file.LegacyCount : 0)));
        }

        private static async Task<IResult> CreateAsync(Guid tenantId, TelemetrySourceRequest? request, HttpContext http, PlatformDbContext db, IOptions<Discovery.PlatformOptions> platform,
            TimeProvider clock, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "telemetry-source.create", "telemetry-source");
            if (await mutation.RequireAsync(null, ct, Roles.Admin) is { } denied) return denied;
            if (NotTheDeploymentsTenant(http, platform) is { } other) return other;
            var name = request?.Name?.Trim() ?? "";
            if (name.Length is 0 or > 100 || name.Any(char.IsControl)) return Mutation.Invalid(["name is 1 to 100 characters, no control characters."]);
            // The rum module names its sources so; taken here first, a name would block a registration or the Gateway's token.
            if (name.Equals("rum-gateway", StringComparison.OrdinalIgnoreCase) || name.StartsWith("browser:", StringComparison.OrdinalIgnoreCase))
            {
                return Mutation.Problem(StatusCodes.Status409Conflict, "Reserved for Browser RUM", "rum-gateway and names starting with browser: are Browser RUM's.");
            }
            if (await db.TelemetrySources.AnyAsync(s => s.TenantId == tenantId && s.Name == name, ct))
            {
                return Mutation.Problem(StatusCodes.Status409Conflict, "Name taken", $"A source named {name} exists.");
            }
            var source = new TelemetrySource { TenantId = tenantId, Name = name, CreatedBy = mutation.Actor, CreatedAt = clock.GetUtcNow() };
            db.TelemetrySources.Add(source);
            mutation.Audit(AuditOutcome.Succeeded, source.Id.ToString(), new() { ["name"] = name });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/v1/tenants/{tenantId}/telemetry/sources/{source.Id}", new TelemetrySourceDto(source.Id, source.Name, source.CreatedBy, source.CreatedAt, []));
        }

        /// <summary>A new token: <c>source-token.issue</c>, or <c>source-token.rotate</c> when the source already has an active one. A third is refused.</summary>
        private static async Task<IResult> IssueAsync(Guid tenantId, Guid sourceId, SourceTokenRequest? request, HttpContext http, PlatformDbContext db, SourceTokenFile file,
            IOptions<SourceTokenOptions> options, IOptions<Discovery.PlatformOptions> platform, TimeProvider clock, CancellationToken ct)
        {
            var denial = new Mutation(http, db, tenantId, "source-token.issue", "source-token");
            if (await denial.RequireAsync(null, ct, Roles.Admin) is { } denied) return denied;
            if (NotTheDeploymentsTenant(http, platform) is { } other) return other;
            if (!file.Enabled) return Off();
            var max = options.Value.MaxDays;
            var days = request?.ExpiresInDays ?? max;
            if (days < 1 || days > max) return Mutation.Invalid([$"expiresInDays is 1 to {max}."]);

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await SourceTokenFile.LockAsync(db, ct);
            var kind = await db.TelemetrySources.Where(s => s.TenantId == tenantId && s.Id == sourceId).Select(s => (TelemetrySourceKind?)s.Kind).SingleOrDefaultAsync(ct);
            if (kind is null)
            {
                return Mutation.Problem(StatusCodes.Status404NotFound, "Source not found", "No such telemetry source.");
            }
            // A browser source has app keys, not tokens; the Gateway's tokens go to the RUM receiver's file, which only the RUM module writes (W-79).
            if (kind != TelemetrySourceKind.Otlp)
            {
                return Mutation.Problem(StatusCodes.Status409Conflict, "Not an OTLP source", "Tokens of this source are issued by Browser RUM, not here.");
            }
            var now = clock.GetUtcNow();
            var active = await db.SourceTokens.CountAsync(t => t.TenantId == tenantId && t.SourceId == sourceId && t.RevokedAt == null && t.ExpiresAt > now, ct);
            if (active >= MaxActive)
            {
                return Mutation.Problem(StatusCodes.Status409Conflict, "Two tokens are active", "Revoke the old token before issuing another.");
            }
            var text = SourceTokenText.New(sourceId);
            var token = new SourceToken
            {
                TenantId = tenantId, SourceId = sourceId, Hash = SourceTokenText.Hash(text), Last4 = text[^4..], CreatedBy = denial.Actor, CreatedAt = now, ExpiresAt = now.AddDays(days),
            };
            db.SourceTokens.Add(token);
            new Mutation(http, db, tenantId, active == 0 ? "source-token.issue" : "source-token.rotate", "source-token")
                .Audit(AuditOutcome.Succeeded, token.Id.ToString(), new() { ["source"] = sourceId.ToString(), ["last4"] = token.Last4 });
            await db.SaveChangesAsync(ct);
            await file.RewriteAsync(db, text, ct);
            await transaction.CommitAsync(ct);
            return Results.Created($"/api/v1/tenants/{tenantId}/telemetry/sources/{sourceId}/tokens/{token.Id}",
                new IssuedSourceTokenDto(token.Id, sourceId, text, token.Last4, token.ExpiresAt));
        }

        /// <summary>Stops the token now: removed from the Collector's file before the revocation commits. Revoking twice changes nothing.</summary>
        private static async Task<IResult> RevokeAsync(Guid tenantId, Guid sourceId, Guid tokenId, HttpContext http, PlatformDbContext db, SourceTokenFile file, TimeProvider clock, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "source-token.revoke", "source-token");
            if (await mutation.RequireAsync(tokenId.ToString(), ct, Roles.Admin) is { } denied) return denied;
            if (!file.Enabled) return Off();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await SourceTokenFile.LockAsync(db, ct);
            var token = await db.SourceTokens.SingleOrDefaultAsync(t => t.TenantId == tenantId && t.SourceId == sourceId && t.Id == tokenId, ct);
            if (token is null)
            {
                return Mutation.Problem(StatusCodes.Status404NotFound, "Token not found", "No such token of this source.");
            }
            if (token.RevokedAt is null)
            {
                token.RevokedAt = clock.GetUtcNow();
                token.RevokedBy = mutation.Actor;
                mutation.Audit(AuditOutcome.Succeeded, tokenId.ToString(), new() { ["source"] = sourceId.ToString(), ["last4"] = token.Last4 });
                await db.SaveChangesAsync(ct);
                await file.RewriteAsync(db, null, ct);
                await transaction.CommitAsync(ct);
            }
            return Results.NoContent();
        }
    }
}
