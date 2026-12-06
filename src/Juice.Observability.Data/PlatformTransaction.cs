using Juice.MediatR;
using Juice.MediatR.Behaviors;
using Juice.Messaging;
using Juice.Messaging.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Juice.Observability.Data
{
    /// <summary>
    /// Every command's transaction: the handler changes entities and raises domain events, and this saves them, dispatches the events, saves the
    /// outbox and commits, in that order (Juice <see cref="TransactionBehavior{TRequest, TResponse, TContext}"/>). Handlers never save or commit;
    /// one that must lock before it reads may begin the transaction, which this then reuses and commits.
    /// </summary>
    public sealed class PlatformTransactionBehavior<TRequest, TResponse>(PlatformDbContext db, IOutboxService<PlatformDbContext> outbox, IMediator mediator,
        ILogger<PlatformTransactionBehavior<TRequest, TResponse>> logger, IPostCommitActions? postCommitActions = null)
        : TransactionBehavior<TRequest, TResponse, PlatformDbContext>(db, outbox, mediator, logger, postCommitActions)
        where TRequest : IRequest<TResponse>;

    /// <summary>
    /// The platform's transaction around the platform's commands only (registered as the platform's pipeline behavior in its messaging). A host
    /// that embeds another product with a mediator of its own (the notification pipeline, phase 5) sends that product's commands through the same
    /// mediator: they run in their own product's transaction, never in an empty platform one (M45 coexistence decision, phase-5 waves §5.2).
    /// </summary>
    public sealed class PlatformCommandsTransaction<TRequest, TResponse>(IServiceProvider services, IEnumerable<IEmbeddedCommands> embedded)
        : IPipelineBehavior<TRequest, TResponse>
        where TRequest : IRequest<TResponse>
    {
        public int Order => int.MaxValue - 20;

        public async ValueTask<TResponse> Handle(TRequest request, RequestHandlerDelegate<TRequest, TResponse> next, CancellationToken cancellationToken)
        {
            if (embedded.Any(e => e.Owns(typeof(TRequest))))
            {
                return await next.Invoke(request, cancellationToken);
            }
            var db = services.GetRequiredService<PlatformDbContext>();
            var outermost = db.Database.CurrentTransaction is null;
            try
            {
                return await services.GetRequiredService<PlatformTransactionBehavior<TRequest, TResponse>>().Handle(request, next, cancellationToken);
            }
            catch when (outermost && db.Database.CurrentTransaction is not null)
            {
                // Juice's behavior doesn't roll back a transaction its handler began (PavellisLabs/Juice#147): left open, the scope's next command never commits.
                var transaction = db.Database.CurrentTransaction!;
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (Exception e)
                {
                    services.GetService<ILogger<PlatformCommandsTransaction<TRequest, TResponse>>>()?.LogWarning(e, "Rolling back {Request}'s transaction failed", typeof(TRequest).Name);
                }
                await transaction.DisposeAsync();
                throw;
            }
        }
    }

    /// <summary>
    /// The commands of a product embedded in the platform's host, which has a transaction of its own: the platform's doesn't wrap them. Each
    /// embedded product registers one, from its own list of what it owns (the notification pipeline's <c>NotificationsCommands</c>).
    /// </summary>
    public interface IEmbeddedCommands
    {
        bool Owns(Type request);
    }

    /// <summary>
    /// The ambient <see cref="MessageContext"/> every entry point needs before sending a command that may publish (a worker's pass, a request).
    /// Starts one when none is active and clears it after; inside an active one it does nothing, so nested sends keep the caller's correlation.
    /// </summary>
    public readonly struct PlatformMessageContext : IDisposable
    {
        private readonly bool _started;

        private PlatformMessageContext(bool started) => _started = started;

        /// <param name="source">What started the work: a worker's name, or <c>api</c>.</param>
        /// <param name="correlationId">The request's correlation id, so the outbox carries it on; null for a new one.</param>
        public static PlatformMessageContext Begin(string source, string? correlationId = null)
        {
            if (MessageContext.IsInitialized)
            {
                return new PlatformMessageContext(false);
            }
            MessageContext.Initialize(correlationId ?? Guid.NewGuid().ToString(), causationId: null, executionId: Guid.NewGuid().ToString(), source: source);
            return new PlatformMessageContext(true);
        }

        public void Dispose()
        {
            if (_started)
            {
                MessageContext.Clear();
            }
        }
    }
}
