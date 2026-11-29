using System.Text.RegularExpressions;
using Juice.Observability.Api.Modules.ModuleData;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Notifications;
using Juice.Observability.Rules;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Juice.Observability.Api.Modules.CoreServices
{
    /// <summary>
    /// <see cref="IModuleSystemWrites"/>: audit records and change events of the platform tenant, actor <c>platform</c>, written in the transaction of the
    /// module's own contexts (W-28). Nothing is staged on the core's context until <see cref="SaveAsync"/>, which saves every module context of the scope and
    /// the core's records together or not at all. <c>module</c> is the module the service is for (the operation's prefix, and the module its change events name).
    /// </summary>
    internal sealed partial class ModuleSystemWrites(PlatformDbContext db, PlatformTenantCache tenant, SystemWriteScope scope, TimeProvider clock,
        IServiceProvider services, string module) : IModuleSystemWrites
    {
        private const int MaxMetadata = 20;

        /// <summary>The attribute of a change event that names the module that wrote it.</summary>
        internal const string ModuleAttribute = "module";

        private readonly List<Func<Guid, object>> _staged = [];

        [GeneratedRegex(@"^([a-z][a-z0-9-]{0,30}[a-z0-9])\.[a-z0-9][a-z0-9._-]{0,60}\z", RegexOptions.CultureInvariant)]
        private static partial Regex OperationPattern();

        [GeneratedRegex(@"^[a-z][a-z0-9_-]{0,60}\z", RegexOptions.CultureInvariant)]
        private static partial Regex TargetTypePattern();

        private static void CheckMap(IReadOnlyDictionary<string, string>? map, string what)
        {
            if (map is null)
            {
                return;
            }
            if (map.Count > MaxMetadata || map.Any(p => p.Key is not { Length: > 0 and <= 64 } || p.Value is null || p.Value.Length > 512))
            {
                throw new ArgumentException($"{what}: at most {MaxMetadata} entries, keys of 1 to 64 and values of up to 512 characters.", nameof(map));
            }
        }

        public void Audit(string operation, string targetType, string? targetId, IReadOnlyDictionary<string, string>? metadata = null)
        {
            ArgumentNullException.ThrowIfNull(operation);
            var match = OperationPattern().Match(operation);
            if (!match.Success)
            {
                throw new InvalidOperationException($"Operation '{operation}' must be '<module>.<x>'.");
            }
            var prefix = match.Groups[1].Value;
            if (prefix != module)
            {
                throw new InvalidOperationException($"Operation '{operation}' must start with '{module}.'.");
            }
            if (targetType is null || !TargetTypePattern().IsMatch(targetType) || targetId is { Length: > 256 })
            {
                throw new ArgumentException("A target type is a short lower case name, and a target id up to 256 characters.", nameof(targetType));
            }
            CheckMap(metadata, "metadata");
            var now = clock.GetUtcNow();
            var copy = metadata is null ? [] : new Dictionary<string, string>(metadata);
            _staged.Add(tenantId => new AuditRecord
            {
                TenantId = tenantId, Actor = "platform", Operation = operation, TargetType = targetType, TargetId = targetId, Outcome = AuditOutcome.Succeeded,
                Metadata = copy, OccurredAt = now,
            });
        }

        public void Change(string summary, IReadOnlyDictionary<string, string> attributes)
        {
            if (string.IsNullOrWhiteSpace(summary) || summary.Length > 500)
            {
                throw new ArgumentException("A summary is 1 to 500 characters.", nameof(summary));
            }
            ArgumentNullException.ThrowIfNull(attributes);
            CheckMap(attributes, "attributes");
            var now = clock.GetUtcNow();
            // Which module wrote it, so its events are told from the core's (the module's own attribute of the same name is replaced).
            var copy = new Dictionary<string, string>(attributes) { [ModuleAttribute] = module };
            _staged.Add(tenantId => new ChangeEvent
            {
                TenantId = tenantId, Kind = ChangeKind.Configuration, Source = ChangeEvent.PlatformSource, Actor = "platform", Summary = summary, Attributes = copy,
                OccurredAt = now, RecordedAt = now,
            });
        }

        public async Task SaveAsync(CancellationToken ct)
        {
            var tenantId = await tenant.GetAsync(db, ct);
            var modules = services.GetService(typeof(ModuleDataSession)) as ModuleDataSession;
            // The transaction a managed-rules call began on the scope, one begun here, or none: another's (a request's mutation) is joined and left to its owner.
            var own = scope.Own;
            if (own is null && db.Database.CurrentTransaction is null)
            {
                own = scope.Own = await db.Database.BeginTransactionAsync(ct);
                if (modules is not null)
                {
                    await modules.EnlistAsync(own.GetDbTransaction(), ct);
                }
            }
            try
            {
                if (modules is not null)
                {
                    await modules.SaveAsync(ct);
                }
                foreach (var make in _staged)
                {
                    var entity = make(tenantId);
                    if (entity is AuditRecord audit)
                    {
                        db.AuditRecords.Add(audit);
                    }
                    else
                    {
                        db.ChangeEvents.Add((ChangeEvent)entity);
                    }
                }
                _staged.Clear();
                await db.SaveChangesAsync(ct);
                // The notifications the module queued, sent in this transaction: they commit with its rows and the audit records, or none of it does.
                await ModuleNotificationFlush.FlushAsync(services, module, ct);
                if (own is not null)
                {
                    await own.CommitAsync(ct);
                }
            }
            catch
            {
                if (own is not null)
                {
                    try
                    {
                        await own.RollbackAsync(CancellationToken.None);
                    }
                    catch (Exception)
                    {
                        // The save's own failure is the one to report; a connection that can't roll back has dropped the transaction anyway.
                    }
                }
                throw;
            }
            finally
            {
                if (own is not null)
                {
                    scope.Own = null;
                    await own.DisposeAsync();
                    if (modules is not null)
                    {
                        // A context left holding a finished transaction couldn't run another command.
                        await modules.ReleaseAsync(CancellationToken.None);
                    }
                }
            }
        }
    }
}
