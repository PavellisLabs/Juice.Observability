using System.Text.RegularExpressions;

namespace Juice.Observability.Rum.Contracts;

/// <summary>A browser app key: <c>jrk_</c> and 32 lower-case hex digits. A public identifier, not a secret.</summary>
public static partial class RumAppKey
{
    // \z, not $: $ also matches before a final newline.
    [GeneratedRegex(@"^jrk_[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    public static partial Regex Format();
}
