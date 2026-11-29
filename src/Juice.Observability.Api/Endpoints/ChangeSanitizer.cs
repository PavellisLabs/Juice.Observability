using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Endpoints
{
    /// <summary>
    /// What a caller reports about a change is untrusted text that may hold secrets, such as a deploy command pasted into a summary.
    /// Attributes are deny by default: only <see cref="AllowedAttributes"/> are kept. Free text keeps its meaning with secrets masked,
    /// by <see cref="TextMasking"/>, the one masking the core and the modules share.
    /// This catches common shapes, not every secret, so a summary should still be written as a summary.
    /// </summary>
    public static class ChangeSanitizer
    {
        public const string Mask = TextMasking.Mask;
        public const int MaxSummary = 500;
        public const int MaxValue = 256;
        public const int MaxAttributes = 16;

        public static readonly IReadOnlySet<string> AllowedAttributes = new HashSet<string>(StringComparer.Ordinal)
        {
            "commit", "branch", "tag", "pipeline", "build", "image", "ticket", "url", "reason",
        };

        /// <summary>Masks secrets in text and bounds its length; empty text stays empty.</summary>
        public static string Text(string? value, int maxLength) => TextMasking.Text(value, maxLength);

        /// <summary>The allowed attributes with their values masked. <paramref name="dropped"/> counts the rest, whose names aren't kept either.</summary>
        public static Dictionary<string, string> Attributes(IReadOnlyDictionary<string, string?>? attributes, out int dropped)
        {
            var kept = new Dictionary<string, string>();
            dropped = 0;
            foreach (var (key, value) in attributes ?? new Dictionary<string, string?>())
            {
                var text = Text(value, MaxValue);
                if (AllowedAttributes.Contains(key) && kept.Count < MaxAttributes && text.Length > 0) kept[key] = text;
                else dropped++;
            }
            return kept;
        }
    }
}
