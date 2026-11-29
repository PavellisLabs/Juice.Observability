using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Notifications;
using Juice.Notifications.Embedded;
using Juice.Notifications.Inbox;
using Juice.Notifications.Types;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Notifications
{
    /// <summary>The moved channels (<see cref="CoreMovedChannels"/>) a module claimed.</summary>
    internal sealed record ModuleMovedChannels(string Module, IReadOnlyList<string> Channels);

    /// <summary>Chat templates a module added to the alert types, by type key.</summary>
    internal sealed record ModuleChannelTemplates(string Module, string Channel, IReadOnlyDictionary<string, string> ByType);

    /// <summary>The module that decides inbox items of its own types.</summary>
    internal sealed record ModuleInboxDecisionsRegistration(string Module);

    /// <summary>
    /// Channels that moved out of the core and the templates that go with them (core 2.0 M5, W-29). <c>slack</c> and <c>teams</c> are claimed by exactly one
    /// module, which then registers their providers; the core never has them while its own chat is on. A module adds chat templates only to the alert types.
    /// </summary>
    public static class MovedChannelExtensions
    {
        /// <summary>The longest template body a module adds.</summary>
        public const int MaxTemplate = 16_384;

        // The alert types as the core declared them, to put back what a refused module added: what a type's templates were before any module's.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NotificationsEmbeddedOptions, Dictionary<string, TypeDeclaration>> Originals = new();

        /// <summary>
        /// Claims moved channels (<see cref="CoreMovedChannels"/>: <c>slack</c> and <c>teams</c>) for the module: the chat providers, which <paramref name="register"/>
        /// adds to a scratch collection first, as <see cref="NotificationModuleExtensions.AddNotificationChannels"/> does. Refused when:
        /// <list type="bullet">
        /// <item>a channel isn't a moved one, or is named twice;</item>
        /// <item>another module holds it, or the core still provides chat (<c>Modules:escalation:Internal</c> is true);</item>
        /// <item>the call adds a channel that isn't one of <paramref name="channels"/>, or a provider that serves another one.</item>
        /// </list>
        /// Then the descriptors are copied over. The providers are the module's own trusted code and keep their own destination checks.
        /// </summary>
        public static IModuleServicesBuilder AddMovedChannels(this IModuleServicesBuilder b, Action<IServiceCollection> register, params string[] channels)
        {
            ArgumentNullException.ThrowIfNull(b);
            ArgumentNullException.ThrowIfNull(register);
            ArgumentNullException.ThrowIfNull(channels);
            NotificationModuleExtensions.RequireHost(b);
            var module = b.Module.Name;
            string Refused(string why) => $"Module '{module}' moved channels are refused: {why}";
            if (channels.Length == 0 || channels.Any(c => c is null || !CoreMovedChannels.All.Contains(c)) || channels.Distinct(StringComparer.Ordinal).Count() != channels.Length)
            {
                throw new ModuleCompositionException(Refused($"name each of {string.Join(" and ", CoreMovedChannels.All.Order(StringComparer.Ordinal))} at most once."));
            }
            if (b.Configuration.GetValue(CoreMovedFeatures.SwitchKey(CoreMovedFeatures.Escalation), true))
            {
                throw new ModuleCompositionException(Refused($"the core still provides them ({CoreMovedFeatures.SwitchKey(CoreMovedFeatures.Escalation)} is true)."));
            }
            var claims = Claims(b.Services);
            if (claims.FirstOrDefault(c => c.Channels.Intersect(channels, StringComparer.Ordinal).Any()) is { } held)
            {
                throw new ModuleCompositionException(Refused($"'{string.Join("', '", held.Channels.Intersect(channels, StringComparer.Ordinal))}' is already claimed by module '{held.Module}'."));
            }

            var scratch = new ServiceCollection();
            register(scratch);
            var already = NotificationModuleExtensions.RegisteredChannels(b.Services);
            var added = new List<string>();
            var providers = 0;
            foreach (var descriptor in scratch)
            {
                if (descriptor.ServiceType.IsGenericType && descriptor.ServiceType.GetGenericArguments().Contains(typeof(INotificationProvider))
                    || descriptor.ServiceType == typeof(INotificationProvider) && descriptor.IsKeyedService)
                {
                    throw new ModuleCompositionException(Refused("register each INotificationProvider on its own (not a list of them, not keyed)."));
                }
                var instance = descriptor.IsKeyedService ? descriptor.KeyedImplementationInstance : descriptor.ImplementationInstance;
                if (descriptor.ServiceType == typeof(ChannelDefinition) || instance is ChannelDefinition)
                {
                    if (descriptor.IsKeyedService || descriptor.ServiceType != typeof(ChannelDefinition) || instance is not ChannelDefinition definition)
                    {
                        throw new ModuleCompositionException(Refused("a ChannelDefinition must be registered as an instance, not by a factory, a type or a key."));
                    }
                    if (!channels.Contains(definition.Key, StringComparer.Ordinal))
                    {
                        throw new ModuleCompositionException(Refused($"it adds channel '{definition.Key}', which isn't one of those it claimed."));
                    }
                    if (already.Contains(definition.Key) || added.Contains(definition.Key))
                    {
                        throw new ModuleCompositionException(Refused($"a channel '{definition.Key}' is already registered."));
                    }
                    added.Add(definition.Key);
                }
                if (descriptor.ServiceType == typeof(INotificationProvider))
                {
                    providers++;
                    if (descriptor.ImplementationInstance is INotificationProvider provider && !channels.Contains(provider.Channel, StringComparer.Ordinal))
                    {
                        throw new ModuleCompositionException(Refused($"a provider for channel '{provider.Channel}' serves a channel the module didn't claim."));
                    }
                }
            }

            var index = b.Services.Count(d => d.ServiceType == typeof(INotificationProvider) && !d.IsKeyedService);
            foreach (var descriptor in scratch)
            {
                b.Services.Add(descriptor);
                if (descriptor.ServiceType == typeof(INotificationProvider))
                {
                    b.Services.AddSingleton(new ModuleProviderRegistration(module, index++, descriptor));
                }
            }
            b.Services.AddSingleton(new ModuleMovedChannels(module, channels));
            // The module's own channels for the start-time check of its providers: a provider serves what its module claimed.
            b.Services.AddSingleton(new ModuleNotificationChannels(module, channels));
            if (providers > 0 && !b.Services.Any(d => d.ServiceType == typeof(IValidateOptions<ModuleProvidersCheck>)))
            {
                b.Services.AddOptions<ModuleProvidersCheck>().ValidateOnStart();
                b.Services.AddSingleton<IValidateOptions<ModuleProvidersCheck>, ModuleProviderValidation>();
            }
            return b;
        }

        /// <summary>
        /// Adds a chat channel's templates to the alert types (<c>observability.alert.firing</c> and <c>observability.alert.resolved</c>): <paramref name="byType"/> maps
        /// a type key to a template body. The channel is one the module claimed (<see cref="AddMovedChannels"/>), and a key is an alert type of the core; a template for
        /// another type, or for a channel the module doesn't hold, refuses the call and changes nothing. A body is at most <see cref="MaxTemplate"/> characters; the pipeline
        /// checks it when the host starts, as it does a type's own templates.
        /// </summary>
        public static IModuleServicesBuilder AddAlertChannelTemplates(this IModuleServicesBuilder b, string channel, IReadOnlyDictionary<string, string> byType)
        {
            ArgumentNullException.ThrowIfNull(b);
            ArgumentNullException.ThrowIfNull(channel);
            ArgumentNullException.ThrowIfNull(byType);
            NotificationModuleExtensions.RequireHost(b);
            var module = b.Module.Name;
            string Refused(string why) => $"Module '{module}' templates for channel '{channel}' are refused: {why}";
            if (!Claims(b.Services).Any(c => c.Module == module && c.Channels.Contains(channel, StringComparer.Ordinal)))
            {
                throw new ModuleCompositionException(Refused("the module didn't claim the channel (AddMovedChannels)."));
            }
            if (byType.Count == 0)
            {
                throw new ModuleCompositionException(Refused("there is no template."));
            }
            var alertTypes = new[] { ObservabilityTypes.AlertFiring, ObservabilityTypes.AlertResolved };
            foreach (var (key, body) in byType)
            {
                if (key is null || !alertTypes.Contains(key, StringComparer.Ordinal))
                {
                    throw new ModuleCompositionException(Refused($"'{key}' isn't an alert type of the core ({string.Join(", ", alertTypes)})."));
                }
                if (string.IsNullOrWhiteSpace(body) || body.Length > MaxTemplate)
                {
                    throw new ModuleCompositionException(Refused($"the template for '{key}' is 1 to {MaxTemplate} characters."));
                }
            }
            var options = NotificationModuleExtensions.Options(b);
            if (b.Services.Any(d => d.ServiceType == typeof(ModuleChannelTemplates) && d.ImplementationInstance is ModuleChannelTemplates t && t.Channel == channel))
            {
                throw new ModuleCompositionException(Refused("the channel's templates are already added."));
            }
            b.Services.AddSingleton(new ModuleChannelTemplates(module, channel, new Dictionary<string, string>(byType, StringComparer.Ordinal)));
            Rebuild(options, b.Services);
            return b;
        }

        private static List<ModuleMovedChannels> Claims(IServiceCollection services)
            => [.. services.Where(d => d.ServiceType == typeof(ModuleMovedChannels)).Select(d => d.ImplementationInstance).OfType<ModuleMovedChannels>()];

        /// <summary>
        /// Puts the alert types' templates together again from what the core declared and the modules still composed added: after a module adds some, and after
        /// a refused module's are taken back (the composer puts the services back; the options are the host's own object and need this).
        /// </summary>
        internal static void Rebuild(NotificationsEmbeddedOptions options, IServiceCollection services)
        {
            var originals = Originals.GetOrCreateValue(options);
            var records = services.Where(d => d.ServiceType == typeof(ModuleChannelTemplates)).Select(d => d.ImplementationInstance).OfType<ModuleChannelTemplates>().ToList();
            foreach (var key in originals.Keys.Concat(records.SelectMany(r => r.ByType.Keys)).Distinct(StringComparer.Ordinal).ToList())
            {
                var at = options.Types.FindIndex(t => t.Key == key);
                if (at < 0)
                {
                    continue;
                }
                if (!originals.TryGetValue(key, out var original))
                {
                    original = originals[key] = options.Types[at];
                }
                var templates = original.Templates is { } json && json.ValueKind == JsonValueKind.Object ? JsonNode.Parse(json.GetRawText())!.AsObject() : new JsonObject();
                foreach (var record in records.Where(r => r.ByType.ContainsKey(key)))
                {
                    templates[record.Channel] = record.ByType[key];
                }
                options.Types[at] = original with { Templates = JsonSerializer.SerializeToElement(templates) };
            }
        }
    }

    /// <summary>
    /// What a module sends through the pipeline (core 2.0 M5, W-29): a notification request of a type it declared or claimed, queued with
    /// <see cref="Enqueue"/> and sent when <see cref="IModuleSystemWrites.SaveAsync"/> (or <see cref="IModuleMutation.SaveAsync"/>) saves the module's own rows, in the
    /// same transaction: committed with them, or rolled back with them. Scoped; resolved only with the module's name as the key
    /// (<c>[FromKeyedServices("agents")]</c>); there is no unkeyed form.
    /// </summary>
    public interface IModuleNotifications
    {
        /// <summary>
        /// Queues the request. <see cref="InvalidOperationException"/> for a type the module didn't declare or claim (<c>AddNotificationTypes</c>), and past 100 requests in
        /// one scope. The pipeline checks the request itself when it is sent; a refusal there rolls the save back.
        /// </summary>
        void Enqueue(NotificationToSend notification);

        /// <summary>
        /// Queues the request as optional (core 2.0 M5, A6): as <see cref="Enqueue"/>, except that when the pipeline refuses its recipients (<see cref="ErrorCodes.RecipientNotAllowed"/>:
        /// the inbox is off, or the <c>signed-in</c> resolver is disabled, on this replica) the send is dropped, logged and counted
        /// (<c>juice.observability.notifications.refused{call=send,code=inbox_off}</c>, as the core's approval item was) and the save goes on with the module's other sends and its own rows.
        /// Any other refusal still fails the save. Added after 2.0.0-alpha.317, with a default body that throws <see cref="NotSupportedException"/> for anything else that implements the interface.
        /// </summary>
        void EnqueueOptional(NotificationToSend notification)
            => throw new NotSupportedException("This IModuleNotifications does not queue optional sends.");

        /// <summary>
        /// Queues the resolve of a correlation the module's own notifications made: the approval item and the <c>action:{id}</c> correlation of an action request are both closed this way,
        /// as the core's producer closes them (what <paramref name="outcome"/> says is shown on every recipient's item; null for a cancel). Sent in the save's transaction, in the order
        /// queued with the sends: a resolve after a send of the same save closes what it made. A correlation with no item, or closed already, is no failure.
        /// <para>
        /// Scoped to the module's own types: <see cref="InvalidOperationException"/> unless every request the pipeline holds under <paramref name="correlationKey"/> is of a type the module
        /// declared or claimed (<c>AddNotificationTypes</c>), so a module can't close the core's alerts, another module's items, or a correlation it shares with one. The check reads the
        /// pipeline's own records for this deployment's tenant when called; the module never names a type. Past 100 queued calls in one scope the call is refused too.
        /// Added after 2.0.0-alpha.306, with a default body that throws <see cref="NotSupportedException"/> for anything else that implements the interface.
        /// </para>
        /// </summary>
        Task ResolveAsync(string correlationKey, string? outcome, CancellationToken ct)
            => throw new NotSupportedException("This IModuleNotifications does not resolve.");
    }

    /// <summary>A resolve a module queued (see <see cref="IModuleNotifications.ResolveAsync"/>).</summary>
    internal sealed record ModuleResolve(string CorrelationKey, string? Outcome);

    /// <summary>A send a module queued as optional (see <see cref="IModuleNotifications.EnqueueOptional"/>): dropped, not failed, when its recipients are refused.</summary>
    internal sealed record ModuleOptionalSend(NotificationToSend Request);

    /// <summary>The module's queued requests and resolves of one scope, in the order queued, until a save sends them.</summary>
    internal sealed class ModuleNotificationQueue
    {
        internal const int MaxQueued = 100;

        private readonly List<(string Module, object Call)> _queued = [];
        private readonly Lock _lock = new();

        public void Add(string module, NotificationToSend request) => Add(module, (object)request);

        public void Add(string module, ModuleResolve resolve) => Add(module, (object)resolve);

        public void Add(string module, ModuleOptionalSend send) => Add(module, (object)send);

        private void Add(string module, object call)
        {
            lock (_lock)
            {
                if (_queued.Count(q => q.Module == module) >= MaxQueued)
                {
                    throw new InvalidOperationException($"Module '{module}' queued {MaxQueued} notification calls in one save: send them in smaller saves.");
                }
                _queued.Add((module, call));
            }
        }

        public bool Pending(string module)
        {
            lock (_lock)
            {
                return _queued.Any(q => q.Module == module);
            }
        }

        /// <summary>The module's queued calls, <see cref="NotificationToSend"/> or <see cref="ModuleResolve"/>, in order.</summary>
        public List<object> Take(string module)
        {
            lock (_lock)
            {
                var taken = _queued.Where(q => q.Module == module).Select(q => q.Call).ToList();
                _queued.RemoveAll(q => q.Module == module);
                return taken;
            }
        }
    }

    internal sealed class ModuleNotificationSender(string module, ModuleNotificationQueue queue, Func<IReadOnlySet<string>> types, IServiceProvider? services = null) : IModuleNotifications
    {
        private const int MaxKey = 256;

        public async Task ResolveAsync(string correlationKey, string? outcome, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(correlationKey);
            if (correlationKey.Length is 0 or > MaxKey || outcome is { Length: > 200 })
            {
                throw new ArgumentException($"A correlation key is 1 to {MaxKey} characters and an outcome up to 200.");
            }
            await CheckScopeAsync(services, module, types(), correlationKey, ct);
            queue.Add(module, new ModuleResolve(correlationKey, outcome));
        }

        /// <summary>
        /// Refuses a correlation that any request of another type holds. Run when the module asks and again when the save sends the resolve, since the correlation may have
        /// gained a request of another type in between.
        /// </summary>
        internal static async Task CheckScopeAsync(IServiceProvider? services, string module, IReadOnlySet<string> own, string correlationKey, CancellationToken ct)
        {
            var db = services?.GetService<Juice.Notifications.Data.NotificationsDbContext>()
                ?? throw new InvalidOperationException("The notification pipeline is not available to check the correlation against.");
            var tenant = Juice.Observability.Discovery.PlatformOptions.TenantId(services!.GetRequiredService<IOptions<Juice.Observability.Discovery.PlatformOptions>>().Value.TenantKey);
            var found = await db.Requests.AsNoTracking().IgnoreQueryFilters().Where(r => r.TenantId == tenant && r.CorrelationKey == correlationKey)
                .Select(r => r.TypeKey).Distinct().ToListAsync(ct);
            if (found.Any(t => !own.Contains(t)))
            {
                throw new InvalidOperationException($"Module '{module}' can resolve only a correlation made of the notification types it declared or claimed; '{correlationKey}' holds others.");
            }
        }

        public void Enqueue(NotificationToSend notification)
        {
            Check(notification);
            queue.Add(module, notification);
        }

        public void EnqueueOptional(NotificationToSend notification)
        {
            Check(notification);
            queue.Add(module, new ModuleOptionalSend(notification));
        }

        private void Check(NotificationToSend notification)
        {
            ArgumentNullException.ThrowIfNull(notification);
            if (notification.Type is null || !types().Contains(notification.Type))
            {
                throw new InvalidOperationException($"Module '{module}' can send only the notification types it declared or claimed (AddNotificationTypes); '{notification.Type}' isn't one.");
            }
        }

        /// <summary>The module's sender: the types it declared are read when it sends, from the host's records.</summary>
        public static ModuleNotificationSender For(IServiceProvider services, string module)
            => new(module, services.GetRequiredService<ModuleNotificationQueue>(),
                () => services.GetServices<ModuleNotificationTypes>().Where(t => t.Module == module).SelectMany(t => t.Types).Select(t => t.Key).OfType<string>().ToHashSet(StringComparer.Ordinal),
                services);
    }

    /// <summary>What a save of a module does with its queued notifications.</summary>
    internal static class ModuleNotificationFlush
    {
        private static readonly System.Diagnostics.Metrics.Meter Meter = new("Juice.Observability");
        private static readonly System.Diagnostics.Metrics.Counter<long> Refused = Meter.CreateCounter<long>("juice.observability.notifications.refused", "{request}",
            "Requests the notification pipeline refused, by call and code");

        /// <summary>Whether every field the refusal names is a role recipient of the request (as the core's own producer and incident notices check it).</summary>
        private static bool OnlyRoles(NotificationToSend request, NotificationRefusedException refused)
        {
            if (request.Recipients is not { } recipients || refused.Errors is not { Count: > 0 } errors)
            {
                return false;
            }
            return errors.All(e => e.Pointer.StartsWith("/recipients/", StringComparison.Ordinal)
                && int.TryParse(e.Pointer.AsSpan("/recipients/".Length).ToString().Split('/')[0], out var at)
                && at >= 0 && at < recipients.Count && recipients[at].Kind == RecipientKinds.Role);
        }

        public static bool HasPending(IServiceProvider services, string module) => services.GetService<ModuleNotificationQueue>()?.Pending(module) == true;

        /// <summary>Sends the module's queued requests, in the open transaction of the platform's context (the client refuses a send outside one).</summary>
        public static async Task FlushAsync(IServiceProvider services, string module, CancellationToken ct)
        {
            var queue = services.GetService<ModuleNotificationQueue>();
            if (queue is null || !queue.Pending(module))
            {
                return;
            }
            var client = services.GetRequiredService<INotificationClient>();
            foreach (var call in queue.Take(module))
            {
                switch (call)
                {
                    case NotificationToSend request:
                        await client.SendAsync(request, ct);
                        break;
                    case ModuleOptionalSend optional:
                        try
                        {
                            await client.SendAsync(optional.Request, ct);
                        }
                        catch (NotificationRefusedException refused) when (refused.Code is ErrorCodes.RecipientNotAllowed && OnlyRoles(optional.Request, refused))
                        {
                            // The recipients can't be served here (inbox off, resolver disabled): dropped and counted as the core's approval item was; the save goes on.
                            Refused.Add(1, new KeyValuePair<string, object?>("call", "send"), new KeyValuePair<string, object?>("code", "inbox_off"));
                            services.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("Juice.Observability.Notifications.ModuleNotifications")
                                .LogWarning("Optional notification {Key} of module {Module} is dropped: the pipeline refused its recipients ({Code})", optional.Request.IdempotencyKey, module, refused.Code);
                        }
                        break;
                    case ModuleResolve resolve:
                        // Checked again now: what the correlation holds may have changed since the module asked.
                        await ModuleNotificationSender.CheckScopeAsync(services, module,
                            services.GetServices<ModuleNotificationTypes>().Where(t => t.Module == module).SelectMany(t => t.Types).Select(t => t.Key).OfType<string>().ToHashSet(StringComparer.Ordinal),
                            resolve.CorrelationKey, ct);
                        try
                        {
                            await client.ResolveAsync(resolve.CorrelationKey, resolve.Outcome, null, ct);
                        }
                        catch (NotificationRefusedException refused) when (refused.Code is ErrorCodes.NotFound or ErrorCodes.CorrelationClosed)
                        {
                            // None to resolve (the inbox was never on) or closed already: as the core's own producer takes it.
                        }
                        break;
                }
            }
        }
    }

    /// <summary>
    /// A module's say over the inbox items of its own types (core 2.0 M5, W-29). The core keeps the one inbox handler: it checks the caller's token and the tenant
    /// (<c>403</c> before any module is called) and then passes the decision to the module that claimed the type. Scoped; keyed by the module's name.
    /// </summary>
    public interface IModuleInboxDecisions
    {
        /// <summary>The exact type keys the module decides. Only types the module declared or claimed count; the core's own are never a module's.</summary>
        IReadOnlyCollection<string> Types { get; }

        /// <summary>
        /// As the inbox handler's <c>DecideAsync</c>: null accepts, a result refuses. <paramref name="tenantId"/> is the platform tenant's row id, judged
        /// against the caller's token already. Authority is the current token's (<c>http.User</c>), never what was recorded when the item was made.
        /// </summary>
        Task<IResult?> DecideAsync(Guid tenantId, InboxInteraction interaction, HttpContext http, CancellationToken ct);
    }

    public static class ModuleInboxExtensions
    {
        /// <summary>The module's decisions of its inbox types (<see cref="IModuleInboxDecisions"/>), built from the container. One per module.</summary>
        public static IModuleServicesBuilder AddInboxDecisions<T>(this IModuleServicesBuilder b) where T : class, IModuleInboxDecisions
        {
            ArgumentNullException.ThrowIfNull(b);
            NotificationModuleExtensions.RequireHost(b);
            var module = b.Module.Name;
            if (b.Services.Any(d => d.ServiceType == typeof(ModuleInboxDecisionsRegistration) && d.ImplementationInstance is ModuleInboxDecisionsRegistration r && r.Module == module))
            {
                throw new ModuleCompositionException($"Module '{module}' inbox decisions are refused: the module has them already.");
            }
            b.Services.AddKeyedScoped<IModuleInboxDecisions, T>(module);
            b.Services.AddSingleton(new ModuleInboxDecisionsRegistration(module));
            return b;
        }
    }
}
