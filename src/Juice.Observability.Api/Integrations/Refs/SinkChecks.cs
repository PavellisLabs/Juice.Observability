using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>
    /// The syntax checks every sink write passes before it is buffered (decision 4). Plugin text is untrusted: bounded, free of control and bidirectional
    /// characters (and of broken UTF-16, which the database would refuse at the commit) before it is stored, and shown as text only.
    /// </summary>
    internal static partial class SinkChecks
    {
        public const int MaxText = 256, MaxAttributes = 32, MaxAttributeBytes = 4096;

        [GeneratedRegex("^[a-z][a-z0-9-]{0,30}$", RegexOptions.CultureInvariant)]
        private static partial Regex KindName();

        [GeneratedRegex("^[a-z][a-z0-9_.]{0,63}$", RegexOptions.CultureInvariant)]
        private static partial Regex AttributeKey();

        /// <summary>Text of 1 to <see cref="MaxText"/> characters with nothing a reader couldn't see or that reorders what is around it.</summary>
        public static bool Text(string? value, bool allowEmpty = false)
            => value is not null && (allowEmpty ? value.Length <= MaxText : value.Length is >= 1 and <= MaxText) && Clean(value);

        /// <summary>No control character, no bidirectional control or isolate, and well-formed UTF-16.</summary>
        public static bool Clean(string value)
        {
            var span = value.AsSpan();
            while (!span.IsEmpty)
            {
                if (Rune.DecodeFromUtf16(span, out var rune, out var consumed) != OperationStatus.Done)
                {
                    return false;
                }
                if (Rune.IsControl(rune) || IsBidi(rune.Value))
                {
                    return false;
                }
                span = span[consumed..];
            }
            return true;
        }

        private static bool IsBidi(int c) => c is 0x061C or 0x200E or 0x200F or (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069);

        /// <summary><c>&lt;module&gt;.&lt;name&gt;</c> of the plugin's module (name <c>^[a-z][a-z0-9-]{0,30}$</c>).</summary>
        public static bool Kind(string? kind, string module)
            => kind is not null && kind.Length <= 64 && kind.StartsWith(module + ".", StringComparison.Ordinal) && KindName().IsMatch(kind[(module.Length + 1)..]);

        /// <summary>
        /// One read of a plugin's attributes (a plugin may change its dictionary from another thread): an own copy to validate and then store. At most
        /// <see cref="MaxAttributes"/> + 1 entries are taken, which is enough to see it is too many; a null key makes the copy refuse (it returns false).
        /// </summary>
        public static bool TrySnapshot(IReadOnlyDictionary<string, string>? attributes, out Dictionary<string, string> copy)
        {
            copy = new Dictionary<string, string>(StringComparer.Ordinal);
            if (attributes is null)
            {
                return true;
            }
            foreach (var (key, value) in attributes)
            {
                if (key is null)
                {
                    return false;
                }
                copy[key] = value;
                if (copy.Count > MaxAttributes)
                {
                    break;
                }
            }
            return true;
        }

        public static bool Attributes(IReadOnlyDictionary<string, string>? attributes)
        {
            if (attributes is null)
            {
                return true;
            }
            if (attributes.Count > MaxAttributes)
            {
                return false;
            }
            var bytes = 0;
            foreach (var (key, value) in attributes)
            {
                if (key is null || !AttributeKey().IsMatch(key) || !Text(value, allowEmpty: true))
                {
                    return false;
                }
                bytes += Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value);
            }
            return bytes <= MaxAttributeBytes;
        }

        /// <summary>A natural key: every part is text (a service's namespace may be empty), and a Resource's type is a known one.</summary>
        public static bool Entity(CoreEntityRef? entity)
        {
            if (entity is null || !Enum.IsDefined(entity.Kind))
            {
                return false;
            }
            return entity.Kind switch
            {
                CoreEntityKind.Service => Text(entity.ServiceNamespace, allowEmpty: true) && Text(entity.Name),
                CoreEntityKind.ServiceInstance => Text(entity.ServiceNamespace, allowEmpty: true) && Text(entity.Name) && Text(entity.EnvironmentKey) && Text(entity.InstanceKey),
                CoreEntityKind.Resource => entity.ResourceType is { } type && Enum.IsDefined(type) && Text(entity.Key),
                _ => Text(entity.Key),
            };
        }

        /// <summary>The confidence a mapping is stored with, or null when it isn't allowed: Inferred is above 0 and below 1 (two places), any other basis is 1.</summary>
        public static float? Confidence(MappingBasis basis, double confidence)
        {
            if (double.IsNaN(confidence) || double.IsInfinity(confidence))
            {
                return null;
            }
            if (basis != MappingBasis.Inferred)
            {
                return confidence == 1.0 ? 1f : null;
            }
            var rounded = Math.Round(confidence, 2, MidpointRounding.AwayFromZero);
            return confidence > 0 && confidence < 1 && rounded > 0 && rounded < 1 ? (float)rounded : null;
        }
    }
}
