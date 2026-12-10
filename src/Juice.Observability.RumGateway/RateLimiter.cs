using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace Juice.Observability.RumGateway;

/// <summary>
/// The Gateway's rate limits, in memory (W-79): a token bucket per app key (its rate per second, a burst of twice that), and a count per client
/// and key per clock minute. The client map holds at most <see cref="MaxClients"/> entries: when it is full a new client is refused until the
/// next minute, so a flood of addresses can't grow it. An address is only a map key here; it is never logged or exported.
/// </summary>
internal sealed class RateLimiter(TimeProvider clock)
{
    public const int MaxClients = 100_000;

    private readonly ConcurrentDictionary<string, Bucket> _keys = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();
    private ConcurrentDictionary<(string Client, string Key), StrongBox<int>> _clients = new();
    private int _clientCount;
    private long _minute = long.MinValue;

    /// <summary>One request for <paramref name="key"/>; false with the whole seconds until a token is back.</summary>
    public bool TryKey(string key, int perSecond, out int retryAfter)
    {
        var now = clock.GetUtcNow();
        var bucket = _keys.GetOrAdd(key, _ => new Bucket { Tokens = perSecond * 2.0, At = now });
        lock (bucket)
        {
            bucket.Tokens = Math.Min(perSecond * 2.0, bucket.Tokens + (now - bucket.At).TotalSeconds * perSecond);
            bucket.At = now;
            if (bucket.Tokens >= 1)
            {
                bucket.Tokens -= 1;
                retryAfter = 0;
                return true;
            }
            retryAfter = Math.Max(1, (int)Math.Ceiling((1 - bucket.Tokens) / perSecond));
            return false;
        }
    }

    /// <summary>One request from <paramref name="client"/> for <paramref name="key"/> this minute; false with the seconds left in it.</summary>
    public bool TryClient(string client, string key, int perMinute, out int retryAfter)
    {
        var now = clock.GetUtcNow();
        var minute = now.ToUnixTimeSeconds() / 60;
        retryAfter = (int)(60 - now.ToUnixTimeSeconds() % 60);
        if (minute != Volatile.Read(ref _minute))
        {
            lock (_sync)
            {
                if (minute != _minute)
                {
                    _clients = new();
                    _clientCount = 0;
                    Volatile.Write(ref _minute, minute);
                }
            }
        }
        var clients = _clients;
        if (!clients.TryGetValue((client, key), out var count))
        {
            // Counted before it is added, so the map can't pass the cap; a lost race only counts one entry twice.
            if (Interlocked.Increment(ref _clientCount) > MaxClients)
            {
                Interlocked.Decrement(ref _clientCount);
                return false;
            }
            count = clients.GetOrAdd((client, key), _ => new StrongBox<int>());
        }
        return Interlocked.Increment(ref count.Value) <= perMinute;
    }

    /// <summary>
    /// The client of a request: the socket peer, or, when the peer is a known proxy, the nearest address in <c>X-Forwarded-For</c> that isn't one.
    /// Anything unparsable there stops the walk at the last trusted hop's word. An IPv6 client is its /64.
    /// </summary>
    public static string ClientOf(HttpContext context, IReadOnlyList<IPNetwork> proxies)
    {
        var ip = Plain(context.Connection.RemoteIpAddress);
        if (ip is null) return "";
        var forwarded = context.Request.Headers["X-Forwarded-For"].SelectMany(v => (v ?? "").Split(',')).Reverse();
        using var hops = forwarded.GetEnumerator();
        while (proxies.Any(p => p.Contains(ip)) && hops.MoveNext() && IPAddress.TryParse(hops.Current.Trim(), out var hop))
        {
            ip = Plain(hop)!;
        }
        if (ip.AddressFamily != AddressFamily.InterNetworkV6) return ip.ToString();
        // One IPv6 host usually holds a whole /64: counted per address, it could rotate into a fresh bucket each request.
        var bytes = ip.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes) + "/64";
    }

    private static IPAddress? Plain(IPAddress? ip) => ip is { IsIPv4MappedToIPv6: true } ? ip.MapToIPv4() : ip;

    private sealed class Bucket
    {
        public double Tokens;
        public DateTimeOffset At;
    }
}
