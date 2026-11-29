using System.Net;
using System.Net.Sockets;

namespace Juice.Observability.Health.Delivery
{
    public enum DestinationClass
    {
        /// <summary>Reachable without an allowlist entry.</summary>
        Public,
        /// <summary>Private or internal: only with an allowlist entry.</summary>
        Private,
        /// <summary>Never reachable, allowlisted or not: loopback, link-local (cloud metadata), unspecified, multicast, reserved.</summary>
        Blocked,
    }

    /// <summary>An allowlist entry: a CIDR, or an exact host name, with its ports.</summary>
    public sealed record AllowedDestination(string Destination, IReadOnlyList<int> Ports)
    {
        public bool IsCidr => Destination.Contains('/');

        public bool Covers(string host, IPAddress address, int port)
        {
            if (!(Ports.Count == 0 ? port == 443 : Ports.Contains(port)))
            {
                return false;
            }
            return IsCidr
                ? IPNetwork.TryParse(Destination, out var network) && network.Contains(DestinationPolicy.Normalize(address))
                : string.Equals(Destination, host, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// SSRF rules for webhook destinations (requirements §8). Every address a host resolves to is checked on every new
    /// connection; one blocked address rejects the destination, so DNS that mixes public and internal answers cannot
    /// be used to reach inside. Loopback, link-local and cloud metadata stay blocked even when an allowlist entry
    /// covers them.
    /// </summary>
    public static class DestinationPolicy
    {
        private static readonly IPNetwork[] Blocked =
        [
            IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"),
            IPNetwork.Parse("192.0.2.0/24"), IPNetwork.Parse("198.51.100.0/24"), IPNetwork.Parse("203.0.113.0/24"),
            IPNetwork.Parse("224.0.0.0/4"), IPNetwork.Parse("240.0.0.0/4"),
            IPNetwork.Parse("::/128"), IPNetwork.Parse("::1/128"), IPNetwork.Parse("fe80::/10"), IPNetwork.Parse("ff00::/8"),
            IPNetwork.Parse("fd00:ec2::254/128"), IPNetwork.Parse("2001:db8::/32"),
            // Metadata endpoints that aren't link-local: Azure's WireServer and Alibaba Cloud's.
            IPNetwork.Parse("168.63.129.16/32"), IPNetwork.Parse("100.100.100.200/32"),
        ];

        private static readonly IPNetwork[] Private =
        [
            IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"),
            IPNetwork.Parse("100.64.0.0/10"), IPNetwork.Parse("198.18.0.0/15"), IPNetwork.Parse("192.0.0.0/24"),
            IPNetwork.Parse("fc00::/7"), IPNetwork.Parse("64:ff9b:1::/48"),
        ];

        /// <summary>
        /// An IPv6 address that carries an IPv4 address is judged as the IPv4 address it carries, so a name can't reach 169.254.169.254 or 127.0.0.1 through an AAAA
        /// record: IPv4-mapped (<c>::ffff:a.b.c.d</c>), NAT64 (<c>64:ff9b::/96</c>, RFC 6052) and its local-use prefix (<c>64:ff9b:1::/48</c>, RFC 8215, the address in
        /// bytes 6, 7, 9 and 10), 6to4 (<c>2002::/16</c>), IPv4-compatible (<c>::a.b.c.d</c>) and Teredo (<c>2001::/32</c>, the client's address, bits flipped).
        /// </summary>
        public static IPAddress Normalize(IPAddress address)
        {
            // An embedded address may itself be wrapped (a mapped address inside a prefix): a few rounds reach the bottom.
            for (var round = 0; round < 3; round++)
            {
                var embedded = Embedded(address);
                if (embedded is null)
                {
                    return address;
                }
                address = embedded;
            }
            return address;
        }

        private static IPAddress? Embedded(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                return address.MapToIPv4();
            }
            if (address.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return null;
            }
            Span<byte> b = stackalloc byte[16];
            address.TryWriteBytes(b, out _);
            static bool Zero(ReadOnlySpan<byte> s) => !s.ContainsAnyExcept((byte)0);
            // 64:ff9b::/96 (NAT64) and ::/96 (IPv4-compatible, and the unspecified and loopback addresses, which then read as 0.0.0.0 and 0.0.0.1: blocked).
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && Zero(b[4..12]))
            {
                return new IPAddress(b[12..16]);
            }
            if (Zero(b[0..12]))
            {
                return new IPAddress(b[12..16]);
            }
            // 64:ff9b:1::/48 (RFC 8215): the IPv4 address is in bytes 6, 7, 9 and 10, around the reserved byte 8.
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4] == 0x00 && b[5] == 0x01)
            {
                return new IPAddress(new[] { b[6], b[7], b[9], b[10] });
            }
            // 2002::/16 (6to4).
            if (b[0] == 0x20 && b[1] == 0x02)
            {
                return new IPAddress(b[2..6]);
            }
            // 2001:0::/32 (Teredo): the client's IPv4 address is the last four bytes, inverted.
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
            {
                return new IPAddress(new[] { (byte)~b[12], (byte)~b[13], (byte)~b[14], (byte)~b[15] });
            }
            return null;
        }

        public static DestinationClass Classify(IPAddress address)
        {
            var ip = Normalize(address);
            if (ip.Equals(IPAddress.Broadcast) || Blocked.Any(n => n.Contains(ip)))
            {
                return DestinationClass.Blocked;
            }
            return Private.Any(n => n.Contains(ip)) ? DestinationClass.Private : DestinationClass.Public;
        }

        /// <summary>Null when the connection may proceed; otherwise why it may not.</summary>
        public static string? Check(string scheme, string host, int port, IReadOnlyList<IPAddress> addresses,
            IReadOnlyList<AllowedDestination> allowlist, bool allowHttpToAllowlisted)
        {
            if (addresses.Count == 0)
            {
                return "no_address";
            }
            foreach (var address in addresses)
            {
                var entry = allowlist.FirstOrDefault(a => a.Covers(host, address, port));
                switch (Classify(address))
                {
                    case DestinationClass.Blocked:
                        return $"blocked_address:{Normalize(address)}";
                    case DestinationClass.Private when entry is null:
                        return $"private_address_not_allowlisted:{Normalize(address)}";
                }
                if (scheme != Uri.UriSchemeHttps && !(allowHttpToAllowlisted && entry is not null))
                {
                    return "https_required";
                }
            }
            return null;
        }

        /// <summary>Configuration check: an allowlist entry that only covers never-reachable addresses is a mistake.</summary>
        public static string? ValidateEntry(AllowedDestination entry)
        {
            if (entry.Ports.Any(p => p is < 1 or > 65535))
            {
                return $"allowlist '{entry.Destination}': ports are 1 to 65535";
            }
            if (!entry.IsCidr)
            {
                return Uri.CheckHostName(entry.Destination) == UriHostNameType.Dns ? null : $"allowlist '{entry.Destination}': not a CIDR or host name";
            }
            if (!IPNetwork.TryParse(entry.Destination, out var network))
            {
                return $"allowlist '{entry.Destination}': not a valid CIDR";
            }
            return Classify(network.BaseAddress) == DestinationClass.Blocked
                ? $"allowlist '{entry.Destination}': loopback, link-local, metadata and reserved addresses are never reachable"
                : null;
        }

        /// <summary>A socket to the first address of <paramref name="addresses"/> that accepts, after they all passed <see cref="Check"/>.</summary>
        internal static async Task<Socket> ConnectAsync(IReadOnlyList<IPAddress> addresses, int port, CancellationToken cancellationToken)
        {
            Exception? last = null;
            foreach (var address in addresses)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
                    return socket;
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                {
                    socket.Dispose();
                    last = ex;
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            throw last ?? new SocketException((int)SocketError.HostNotFound);
        }
    }

    /// <summary>The destination failed <see cref="DestinationPolicy.Check"/>; never retried.</summary>
    public sealed class DestinationBlockedException(string reason) : Exception($"Webhook destination blocked: {reason}")
    {
        public string Reason { get; } = reason;
    }
}
