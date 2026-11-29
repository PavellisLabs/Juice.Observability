using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>A change that passed the sink's checks, sanitized as <c>POST /changes</c> does, waiting for the run's commit. The subject is still a natural key.</summary>
    internal sealed record BufferedChange(ChangeKind Kind, string ExternalKey, string Summary, DateTimeOffset OccurredAt, CoreEntityRef? Subject, string? Environment,
        string? FromVersion, string? ToVersion, IReadOnlyDictionary<string, string> Attributes);

    /// <summary>
    /// The checks of <see cref="IChangeSink.Record"/> (decision 4): the ones of <c>POST /changes</c> (key pattern, time window, a Version change's target, the
    /// same text sanitizing) plus the sinks' own (no control or bidirectional characters, a subject that is a Service or Resource). Plugin text is untrusted.
    /// </summary>
    internal static class ChangeChecks
    {
        /// <summary>The change as it will be stored, or null when it isn't allowed. <paramref name="attributes"/> is the plugin's dictionary, read once.</summary>
        public static BufferedChange? Normalize(IntegrationChange? change, DateTimeOffset now, IReadOnlyDictionary<string, string>? attributes)
        {
            if (change is null || !Enum.IsDefined(change.Kind) || change.ExternalKey is null || !ChangeRecorder.IsExternalKey(change.ExternalKey))
            {
                return null;
            }
            if (!ChangeRecorder.IsAcceptableTime(change.OccurredAt, now))
            {
                return null;
            }
            // Text first: what is refused as unreadable is refused before it is masked into something that looks fine.
            if (!Plain(change.Summary) || !Plain(change.Environment) || !Plain(change.FromVersion) || !Plain(change.ToVersion))
            {
                return null;
            }
            var summary = ChangeSanitizer.Text(change.Summary, ChangeSanitizer.MaxSummary);
            if (summary.Length == 0)
            {
                return null;
            }
            var kind = Enum.Parse<ChangeKind>(change.Kind.ToString());
            var toVersion = ChangeRecorder.Version(change.ToVersion);
            if (kind == ChangeKind.Version && toVersion is null)
            {
                return null;
            }
            if (change.Subject is { } subject && (subject.Kind is not (CoreEntityKind.Service or CoreEntityKind.Resource) || !SinkChecks.Entity(subject)))
            {
                return null;
            }
            var kept = new Dictionary<string, string>();
            if (attributes is { Count: > 0 })
            {
                if (attributes.Count > SinkChecks.MaxAttributes || attributes.Any(a => a.Key is null || a.Value is null || !Plain(a.Key) || !Plain(a.Value)))
                {
                    return null;
                }
                kept = ChangeSanitizer.Attributes(attributes.ToDictionary(a => a.Key, a => (string?)a.Value), out _);
            }
            // The sanitized text is what is stored: it must still be well-formed (a cut or a mask must not leave a broken character, which the INSERT would refuse
            // and take the run's whole outcome with it).
            var environment = ChangeRecorder.Environment(change.Environment);
            var fromVersion = ChangeRecorder.Version(change.FromVersion);
            if (!SinkChecks.Clean(summary) || !Plain(environment) || !Plain(fromVersion) || !Plain(toVersion) || kept.Any(a => !SinkChecks.Clean(a.Value)))
            {
                return null;
            }
            return new BufferedChange(kind, change.ExternalKey, summary, change.OccurredAt, change.Subject, environment, fromVersion, toVersion, kept);
        }

        /// <summary>Null is fine (an optional field); text must have no control or bidirectional character and be well-formed UTF-16.</summary>
        private static bool Plain(string? value) => value is null || SinkChecks.Clean(value);
    }
}
