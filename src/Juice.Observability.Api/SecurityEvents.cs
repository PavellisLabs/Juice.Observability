using System.Collections.Concurrent;
using Juice.Observability.Data;
using Juice.Observability.Rules;
using Microsoft.IdentityModel.Tokens;

namespace Juice.Observability.Api
{
    /// <summary>
    /// Refusals at the API's own enforcement points as security events (ZT-1 G5, W-70): a token that failed validation, a role the endpoint's policy
    /// doesn't grant, and a tenant the caller isn't authorized for. Each is an audit record with the outcome Denied, which the database counts as
    /// <c>juice.security.refusals</c>. Never the token or anything read from it: a token that failed validation names nobody, so its actor is
    /// <c>anonymous</c>. The target is the endpoint's route pattern, never the caller's path. Singleton.
    /// </summary>
    internal sealed class SecurityEvents(TimeProvider clock, ILogger<SecurityEvents> logger)
    {
        public const string Authenticate = "auth.authenticate", Authorize = "auth.authorize";

        private static readonly TimeSpan Repeat = TimeSpan.FromMinutes(1);
        private const int MaxCallers = 10_000;
        private readonly ConcurrentDictionary<(string, string, string, string), DateTimeOffset> _recorded = new();

        /// <summary>Why a token failed, as a fixed name; never the exception's message.</summary>
        public static string Reason(Exception failure) => failure switch
        {
            SecurityTokenExpiredException => "expired",
            SecurityTokenNotYetValidException => "not_yet_valid",
            SecurityTokenInvalidAudienceException => "audience",
            SecurityTokenInvalidIssuerException => "issuer",
            SecurityTokenInvalidSignatureException => "signature",
            SecurityTokenMalformedException => "malformed",
            _ => "invalid",
        };

        public static Task RecordAsync(HttpContext http, string operation, string reason, string actor)
            => http.RequestServices.GetRequiredService<SecurityEvents>().RecordAsync(http, operation, reason, actor, http.Connection.RemoteIpAddress?.ToString() ?? "unknown");

        /// <summary>
        /// One record a minute for each caller (actor and address), operation and reason, so a flood of bad tokens can't grow the audit table without
        /// bound (retention doesn't purge it); the repeats are only counted. A failure to record is logged and never changes the response, which is a
        /// refusal either way.
        /// </summary>
        private async Task RecordAsync(HttpContext http, string operation, string reason, string actor, string address)
        {
            var now = clock.GetUtcNow();
            var key = (operation, reason, actor, address);
            if (_recorded.TryGetValue(key, out var last) && now - last < Repeat)
            {
                PlatformDbContext.CountRefusal(operation, reason);
                return;
            }
            if (_recorded.Count >= MaxCallers)
            {
                _recorded.Clear();   // the bound on memory; at worst a caller seen before is recorded once more
            }
            _recorded[key] = now;
            try
            {
                var db = http.RequestServices.GetRequiredService<PlatformDbContext>();
                var route = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
                var target = $"{http.Request.Method} {route}";
                db.AuditRecords.Add(new AuditRecord
                {
                    TenantId = await http.RequestServices.GetRequiredService<PlatformTenantCache>().GetAsync(db, http.RequestAborted),
                    Actor = actor, Operation = operation, TargetType = "endpoint", TargetId = target.Length <= 256 ? target : target[..256],
                    Outcome = AuditOutcome.Denied, CorrelationId = CorrelationId.Get(http), OccurredAt = now,
                    Metadata = new() { ["reason"] = reason, ["address"] = address },
                });
                await db.SaveChangesAsync(http.RequestAborted);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                PlatformDbContext.CountRefusal(operation, reason);
                logger.LogWarning(e, "A refused request ({Operation}, {Reason}) was not recorded", operation, reason);
            }
        }
    }
}
