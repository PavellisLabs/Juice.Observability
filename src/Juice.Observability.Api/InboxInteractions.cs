using Microsoft.EntityFrameworkCore;
using Juice.Notifications.Inbox;
using Juice.MediatR;
using Juice.Observability.Agents;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Notifications;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api
{
    /// <summary>
    /// What the bell's Approve, Reject and Acknowledge do (M56): the same methods the Approvals and Alert pages call
    /// (<see cref="ActionRequestEndpoints.ApproveCoreAsync"/>, <see cref="ActionRequestEndpoints.RejectCoreAsync"/> and
    /// <see cref="AlertEndpoints.AcknowledgeCoreAsync"/>), so the role, the tenant, the second person, the expiry, the row lock, the evidence and the
    /// audit are the page's own, with <c>via=inbox</c> added to each audit record.
    /// <para>
    /// Authority is the <b>current token's</b> (<c>IsInRole</c>, and the tenant claim judged by <see cref="TenantScope"/> against an Active tenant row):
    /// never the roles recorded when the item was made, and never the item's existence. A demoted admin's old item is refused (403) like any other
    /// request. Nothing here logs a token or a header.
    /// </para>
    /// </summary>
    internal sealed class ObservabilityInboxInteractions(PlatformDbContext db, IServiceProvider services, IOptions<PlatformOptions> platform,
        IOptions<ActionApprovalOptions> approval, TimeProvider clock, IMediator mediator) : IInboxInteractionHandler
    {
        /// <summary>What the bell records when it rejects: the page requires a comment, and the item has no field for one.</summary>
        internal const string RejectComment = "Rejected from the inbox.";

        /// <summary>The marker of the audit records the bell writes.</summary>
        internal const string Via = "inbox";

        private const string ApprovalPrefix = "approval:";
        private const string AlertPrefix = "alert:";

        private readonly (Dictionary<string, IModuleInboxDecisions> Map, Dictionary<string, string> ModuleOf) _decided = ModuleDecisions(services);

        private Dictionary<string, IModuleInboxDecisions> _modules => _decided.Map;

        // The module each decided type belongs to: the core vouches for a request to that module only.
        private Dictionary<string, string> _moduleOf => _decided.ModuleOf;

        // The alert acknowledgement is always the core's. The approval is the agents module's: the core's while it carries agents itself, otherwise a module's own
        // claim, and with none the inbox answers interaction_unhandled, as for any type no handler decides (core 2.0 M5, W-29).
        public IReadOnlyCollection<string> Types => [ObservabilityTypes.AlertFiring, .. services.GetRequiredService<Modules.ModuleRegistry>().On(CoreMovedFeatures.Agents)
            ? [ObservabilityTypes.ActionApproval] : Array.Empty<string>(), .. _modules.Keys];

        /// <summary>
        /// The types each module decides: what its <see cref="IModuleInboxDecisions.Types"/> names that the module itself declared or claimed and the core doesn't
        /// decide, and no more. A type of the core, or of another module, in a module's list is ignored.
        /// </summary>
        private static (Dictionary<string, IModuleInboxDecisions> Map, Dictionary<string, string> ModuleOf) ModuleDecisions(IServiceProvider services)
        {
            var map = new Dictionary<string, IModuleInboxDecisions>(StringComparer.Ordinal);
            var moduleOf = new Dictionary<string, string>(StringComparer.Ordinal);
            var declared = services.GetServices<ModuleNotificationTypes>().ToList();
            foreach (var registration in services.GetServices<ModuleInboxDecisionsRegistration>())
            {
                var decisions = services.GetRequiredKeyedService<IModuleInboxDecisions>(registration.Module);
                var own = declared.Where(d => d.Module == registration.Module).SelectMany(d => d.Types).Select(t => t.Key).OfType<string>().ToHashSet(StringComparer.Ordinal);
                foreach (var type in decisions.Types.Where(own.Contains))
                {
                    if (map.TryAdd(type, decisions))
                    {
                        moduleOf[type] = registration.Module;
                    }
                }
            }
            return (map, moduleOf);
        }

        public async Task<IResult?> DecideAsync(InboxInteraction interaction, HttpContext http, CancellationToken ct)
        {
            // Named as the other entry points name theirs (a fixed set: never a value of the request).
            PlatformCaller.Set(interaction.Kind == InteractionKinds.Acknowledged ? "inbox:/acknowledge" : "inbox:/actions", ct);
            using var context = PlatformMessageContext.Begin("inbox", CorrelationId.Get(http));

            // The interaction's tenant is the pipeline's (this deployment's key as an Id), and the platform's rows are under the tenant row's own id:
            // the one is this deployment's row, and the token's claim is judged against that Active row as every tenant route judges it.
            // Anything else is no tenant of this deployment: Guid.Empty is no row, and gets the same 403.
            var tenant = interaction.TenantId == PlatformOptions.TenantId(platform.Value.TenantKey)
                ? await db.Tenants.AsNoTracking().Where(t => t.Key == platform.Value.TenantKey).Select(t => t.Id).SingleOrDefaultAsync(ct) : Guid.Empty;
            if (await TenantScope.AuthorizeAsync(http, tenant) is { } denied)
            {
                return denied;
            }
            // A module's own type: decided by that module, after the core judged the token and the tenant above (never before: a 403 reaches no module).
            if (_modules.TryGetValue(interaction.TypeKey, out var module))
            {
                // The core vouches for this request's token: the module can write audit and change records as its caller, and only as that (IModuleSystemWrites.ForRequest).
                services.GetRequiredService<Modules.CoreServices.VerifiedRequests>().Vouch(http, _moduleOf[interaction.TypeKey], Via);
                return await module.DecideAsync(tenant, interaction, http, ct);
            }
            // The approval is decided only where the core carries agents itself (or by a module that claimed it, above): otherwise nothing here decides it.
            if (!TryParse(interaction.TypeKey, interaction.CorrelationKey, out var id)
                || (interaction.TypeKey == ObservabilityTypes.ActionApproval && !services.GetRequiredService<Modules.ModuleRegistry>().On(CoreMovedFeatures.Agents)))
            {
                return Unhandled();
            }
            IResult result;
            if (interaction.TypeKey == ObservabilityTypes.ActionApproval && interaction.Kind == InteractionKinds.Action
                && interaction.ActionId == ObservabilityTypes.ApproveAction)
            {
                result = await ActionRequestEndpoints.ApproveCoreAsync(tenant, id, null, Via, http, db, services, platform, approval, clock, ct);
            }
            else if (interaction.TypeKey == ObservabilityTypes.ActionApproval && interaction.Kind == InteractionKinds.Action
                && interaction.ActionId == ObservabilityTypes.RejectAction)
            {
                result = await ActionRequestEndpoints.RejectCoreAsync(tenant, id, RejectComment, Via, http, db, services, clock, ct);
            }
            else if (interaction.TypeKey == ObservabilityTypes.AlertFiring && interaction.Kind == InteractionKinds.Acknowledged)
            {
                result = await AlertEndpoints.AcknowledgeCoreAsync(tenant, id, null, Via, "", http, db, mediator, ct);
            }
            else
            {
                return Unhandled();
            }
            // A success is accepted (the inbox records it); anything else goes back to the person as the page would have answered it.
            return result is IStatusCodeHttpResult { StatusCode: null or (>= 200 and < 300) } ? null : result;
        }

        /// <summary>As the inbox answers a type no handler decides (<c>interaction_unhandled</c>).</summary>
        private static IResult Unhandled() => Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: "Nothing here decides this item.",
            extensions: new Dictionary<string, object?> { ["code"] = Juice.Notifications.ErrorCodes.InteractionUnhandled });

        /// <summary>
        /// The id in the item's correlation key, only in the one form the producer writes: the prefix of the item's type, then a lowercase
        /// <c>D</c>-format guid and nothing else (no case, space, line break or other format).
        /// </summary>
        internal static bool TryParse(string typeKey, string? correlationKey, out Guid id)
        {
            id = Guid.Empty;
            var prefix = typeKey == ObservabilityTypes.ActionApproval ? ApprovalPrefix : typeKey == ObservabilityTypes.AlertFiring ? AlertPrefix : null;
            if (prefix is null || correlationKey is null || !correlationKey.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }
            var text = correlationKey[prefix.Length..];
            return text.Length == 36 && Guid.TryParseExact(text, "D", out id) && string.Equals(text, id.ToString("D"), StringComparison.Ordinal);
        }
    }
}
