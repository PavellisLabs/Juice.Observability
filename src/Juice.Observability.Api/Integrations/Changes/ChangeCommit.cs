using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>What the commit did with a run's changes, for the metrics (the sink label <c>changes</c>).</summary>
    internal readonly record struct ChangeCommitCounts(int Committed, int Duplicate, int Unresolved)
    {
        public static ChangeCommitCounts None => default;
    }

    /// <summary>
    /// Saves a run's changes (decision 4) in the transaction that writes the run's outcome, so the changes, their events and the outcome commit together or not at
    /// all. A change whose subject doesn't exist in the instance's tenant is dropped (<c>unresolved</c>); one whose key the instance saved before is kept as it was
    /// (<c>duplicate</c>). Every row is the instance's tenant, source <c>integration:&lt;instance&gt;</c> and no actor.
    /// </summary>
    internal static class ChangeCommit
    {
        public static async Task<ChangeCommitCounts> WriteAsync(PlatformDbContext platform, IPlatformEventPublisher events, IntegrationInstance instance, SinkBatch batch,
            ResolvedEntities resolved, DateTimeOffset now, CancellationToken ct)
        {
            if (batch.Changes.Count == 0)
            {
                return ChangeCommitCounts.None;
            }
            var source = ChangeRecorder.IntegrationSource(instance.Id);
            int committed = 0, duplicate = 0, unresolved = 0;
            // A key may have several candidates (the sink keeps a repeat that names another subject): the first one that can be saved is the change, so an
            // unresolved first report doesn't hide a later valid one. A key none of whose candidates resolves is one unresolved change.
            foreach (var group in batch.Changes.GroupBy(c => c.ExternalKey, StringComparer.Ordinal))
            {
                Guid? serviceId = null, resourceId = null;
                BufferedChange? change = null;
                foreach (var candidate in group)
                {
                    if (candidate.Subject is not { } subject)
                    {
                        change = candidate;
                        break;
                    }
                    if (resolved.TryGet(subject, out var id))
                    {
                        change = candidate;
                        if (subject.Kind == CoreEntityKind.Service)
                        {
                            serviceId = id;
                        }
                        else
                        {
                            resourceId = id;
                        }
                        break;
                    }
                }
                if (change is null)
                {
                    unresolved++;
                    continue;
                }
                var row = ChangeRecorder.Create(instance.TenantId, change.Kind, source, null, change.Summary, serviceId, resourceId, change.Environment, change.FromVersion,
                    change.ToVersion, new Dictionary<string, string>(change.Attributes), change.OccurredAt, now, change.ExternalKey);
                if (await ChangeRecorder.InsertIfNewAsync(platform, events, row, now, ct))
                {
                    committed++;
                }
                else
                {
                    duplicate++;
                }
            }
            return new ChangeCommitCounts(committed, duplicate, unresolved);
        }
    }
}
