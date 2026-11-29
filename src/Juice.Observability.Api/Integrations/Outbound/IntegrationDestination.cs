using System.Globalization;
using System.Net;
using System.Text.Json;
using Juice.Observability.Health.Delivery;

namespace Juice.Observability.Api.Integrations.Outbound
{
    /// <summary>
    /// One place an instance's plugin may call (W-27): a host and port an admin listed. <see cref="Internal"/> allows private addresses, and
    /// <see cref="AllowHttp"/> (only with <see cref="Internal"/>) plain <c>http</c>. Loopback, link-local, metadata and reserved addresses are never allowed.
    /// </summary>
    internal sealed record IntegrationDestination(string Host, int Port, bool Internal, bool AllowHttp)
    {
        /// <summary>The <c>host:port</c> the metrics, the audit record and the refusals use (an IPv6 literal is bracketed).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string Key => IntegrationDestinations.KeyOf(Host, Port);
    }

    /// <summary>The body of a destination in the API: the port is 443 when left out.</summary>
    internal sealed record DestinationRequestItem(string? Host, int? Port, bool? Internal, bool? AllowHttp);

    internal sealed record DestinationsRequest(List<DestinationRequestItem>? Destinations);

    internal sealed record DestinationDto(string Host, int Port, bool Internal, bool AllowHttp);

    /// <summary>The list and the tag to send back in <c>If-Match</c>.</summary>
    internal sealed record DestinationsDto(IReadOnlyList<DestinationDto> Destinations, string Etag);

    internal static class IntegrationDestinations
    {
        public const int MaxPerInstance = 20;
        public const int DefaultPort = 443;

        public static string KeyOf(string host, int port)
            => string.Create(CultureInfo.InvariantCulture, $"{(host.Contains(':') ? $"[{host}]" : host)}:{port}");

        /// <summary>
        /// The host as the list and a request compare it: an IP literal in its canonical form (IPv4-mapped IPv6 as the IPv4 it carries), a name in lowercase
        /// punycode without a trailing dot. Null with the reason when it is neither (wildcards, CIDRs, user-info, paths and the like are not hosts).
        /// </summary>
        public static string? CanonicalHost(string? input, out string? error)
        {
            error = null;
            var text = input?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length > 255)
            {
                error = "is required: a host name or an IP address, at most 253 characters";
                return null;
            }
            if (text.Contains('*'))
            {
                error = "wildcards are not allowed: list each host";
                return null;
            }
            if (text.Contains('/'))
            {
                error = "CIDR ranges and URLs are not allowed: list each host";
                return null;
            }
            if (text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || text.IndexOfAny(['@', '?', '#', '\\', '%']) >= 0)
            {
                error = "is not a host name or an IP address";
                return null;
            }
            var bare = text.StartsWith('[') && text.EndsWith(']') ? text[1..^1] : text;
            if (IPAddress.TryParse(bare, out var address))
            {
                if (DestinationPolicy.Classify(address) == DestinationClass.Blocked)
                {
                    error = "loopback, link-local, metadata and reserved addresses are never reachable";
                    return null;
                }
                return DestinationPolicy.Normalize(address).ToString();
            }
            if (bare.Contains(':'))
            {
                error = "is not an IP address (the port goes in its own field)";
                return null;
            }
            string ascii;
            try
            {
                ascii = new IdnMapping().GetAscii(bare.TrimEnd('.')).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                error = "is not a host name or an IP address";
                return null;
            }
            if (ascii.Length is 0 or > 253 || Uri.CheckHostName(ascii) != UriHostNameType.Dns)
            {
                error = "is not a host name or an IP address";
                return null;
            }
            if (ascii == "localhost" || ascii.EndsWith(".localhost", StringComparison.Ordinal))
            {
                error = "loopback, link-local, metadata and reserved addresses are never reachable";
                return null;
            }
            return ascii;
        }

        /// <summary>The list as an admin sent it, checked: the normalized entries, or the errors keyed <c>destinations[i].field</c>.</summary>
        public static (List<IntegrationDestination>? Value, Dictionary<string, List<string>> Errors) Validate(IReadOnlyList<DestinationRequestItem>? items)
        {
            var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void Add(string key, string message)
            {
                if (!errors.TryGetValue(key, out var list))
                {
                    errors[key] = list = [];
                }
                list.Add(message);
            }

            if (items is null)
            {
                Add("destinations", "is required (an empty list refuses every call)");
                return (null, errors);
            }
            if (items.Count > MaxPerInstance)
            {
                Add("destinations", $"at most {MaxPerInstance} destinations per integration");
            }
            var result = new List<IntegrationDestination>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < items.Count && i < 200; i++)
            {
                var item = items[i];
                var prefix = $"destinations[{i}]";
                if (item is null)
                {
                    Add(prefix, "is required");
                    continue;
                }
                var host = CanonicalHost(item.Host, out var hostError);
                if (host is null)
                {
                    Add($"{prefix}.host", hostError!);
                }
                var port = item.Port ?? DefaultPort;
                if (port is < 1 or > 65535)
                {
                    Add($"{prefix}.port", "is 1 to 65535");
                }
                var isInternal = item.Internal ?? false;
                var allowHttp = item.AllowHttp ?? false;
                if (allowHttp && !isInternal)
                {
                    Add($"{prefix}.allowHttp", "plain http needs the destination to be internal");
                }
                if (host is not null && port is >= 1 and <= 65535)
                {
                    if (!seen.Add(KeyOf(host, port)))
                    {
                        Add($"{prefix}.host", "is listed twice with this port");
                    }
                    else
                    {
                        result.Add(new IntegrationDestination(host, port, isInternal, allowHttp));
                    }
                }
            }
            return errors.Count > 0 ? (null, errors) : (result, errors);
        }

        public static string Serialize(IEnumerable<IntegrationDestination> list)
            => JsonSerializer.Serialize(list.Select(d => new DestinationDto(d.Host, d.Port, d.Internal, d.AllowHttp)), JsonSerializerOptions.Web);

        /// <summary>The stored list; a damaged value reads as empty, which refuses every call.</summary>
        public static IReadOnlyList<IntegrationDestination> Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }
            try
            {
                var items = JsonSerializer.Deserialize<List<DestinationDto>>(json, JsonSerializerOptions.Web) ?? [];
                return [.. items.Select(d => new IntegrationDestination(d.Host, d.Port, d.Internal, d.AllowHttp))];
            }
            catch (JsonException)
            {
                return [];
            }
        }

        public static IReadOnlyList<DestinationDto> ToDtos(string? json) => [.. Parse(json).Select(d => new DestinationDto(d.Host, d.Port, d.Internal, d.AllowHttp))];

        /// <summary>The list as the audit record shows it: <c>host:port</c>, with <c>(internal)</c> for an internal one.</summary>
        public static string Describe(IEnumerable<IntegrationDestination> list)
            => string.Join(',', list.Select(d => d.Key + (d.Internal ? "(internal" + (d.AllowHttp ? ",http" : "") + ")" : "")));
    }
}
