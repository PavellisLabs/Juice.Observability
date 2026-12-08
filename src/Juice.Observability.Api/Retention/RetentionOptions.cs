using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Retention
{
    /// <summary>
    /// Configuration <c>Retention:*</c> (hardening H1, W-30): how finished silences, resolved incidents and decided notification rows are
    /// purged. Off until enabled (the owner has not decided the default); the engine's own deliveries keep <c>Notifications:Retention</c>.
    /// </summary>
    public sealed class RetentionOptions
    {
        public const string Section = "Retention";

        /// <summary>Whether the retention worker deletes anything. Off by default.</summary>
        public bool Enabled { get; set; }

        /// <summary>Between passes: 5 minutes to 24 hours.</summary>
        public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

        /// <summary>Rows deleted per transaction (and per audit record): 50 to 5000.</summary>
        public int Batch { get; set; } = 500;

        /// <summary>Batches per kind and tenant in one pass: 1 to 10000. The rest waits for the next pass.</summary>
        public int MaxBatchesPerPass { get; set; } = 200;

        /// <summary>Days a silence is kept after it ends or is cancelled: 7 to 3650.</summary>
        public int SilencesDays { get; set; } = 90;

        /// <summary>Days an incident is kept after it is resolved: 30 to 3650.</summary>
        public int IncidentsDays { get; set; } = 365;

        /// <summary>Days a decided hold or a replayed parked call is kept: 7 to 3650.</summary>
        public int NotificationHoldsDays { get; set; } = 30;

        /// <summary>Days an assessment is kept after its <c>at</c>: 30 to 3650.</summary>
        public int AssessmentsDays { get; set; } = 180;

        /// <summary>Days a refusal (an audit record with the outcome Denied, W-72) is kept: 7 to 3650. They hold the caller's address.</summary>
        public int SecurityEventsDays { get; set; } = 90;
    }

    /// <summary>Refuses an out-of-range setting at startup, naming the key and its range.</summary>
    internal sealed class RetentionOptionsValidator : IValidateOptions<RetentionOptions>
    {
        public ValidateOptionsResult Validate(string? name, RetentionOptions o)
        {
            var errors = new List<string>();
            if (o.Interval < TimeSpan.FromMinutes(5) || o.Interval > TimeSpan.FromHours(24))
                errors.Add($"{RetentionOptions.Section}:Interval is {o.Interval}: between 00:05:00 and 1.00:00:00.");
            Range(errors, nameof(RetentionOptions.Batch), o.Batch, 50, 5000);
            Range(errors, nameof(RetentionOptions.MaxBatchesPerPass), o.MaxBatchesPerPass, 1, 10000);
            Range(errors, nameof(RetentionOptions.SilencesDays), o.SilencesDays, 7, 3650);
            Range(errors, nameof(RetentionOptions.IncidentsDays), o.IncidentsDays, 30, 3650);
            Range(errors, nameof(RetentionOptions.NotificationHoldsDays), o.NotificationHoldsDays, 7, 3650);
            Range(errors, nameof(RetentionOptions.AssessmentsDays), o.AssessmentsDays, 30, 3650);
            Range(errors, nameof(RetentionOptions.SecurityEventsDays), o.SecurityEventsDays, 7, 3650);
            return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
        }

        private static void Range(List<string> errors, string key, int value, int min, int max)
        {
            if (value < min || value > max) errors.Add($"{RetentionOptions.Section}:{key} is {value}: between {min} and {max}.");
        }
    }
}
