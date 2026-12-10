using System.Net;

namespace Juice.Observability.RumGateway;

/// <summary><c>RumGateway:*</c>.</summary>
public sealed class GatewayOptions
{
    public const string Section = "RumGateway";

    /// <summary>The registrations, written by the API alone (<c>Rum:SnapshotPath</c> there).</summary>
    public string SnapshotPath { get; set; } = "/rum/snapshot.json";

    /// <summary>The Gateway's own source token, issued by the API (<c>Rum:GatewayTokenFile</c> there); re-read when it changes.</summary>
    public string TokenFile { get; set; } = "/rum/gateway-token";

    public string CollectorEndpoint { get; set; } = "https://rum-collector:4321";

    /// <summary>The CA (PEM) the RUM Collector's certificate chains to; empty: the system's trust.</summary>
    public string CaFile { get; set; } = "";

    /// <summary>
    /// Proxies whose <c>X-Forwarded-For</c> is believed (IPs or CIDRs, comma or space separated). Empty: the client is the socket peer, so a
    /// caller can't pick its own rate-limit bucket (W-84).
    /// </summary>
    public string KnownProxies { get; set; } = "";

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary><see cref="KnownProxies"/> parsed; a bad entry stops the start.</summary>
    internal IReadOnlyList<IPNetwork> Proxies() => [.. KnownProxies.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(Network)];

    private static IPNetwork Network(string entry)
    {
        if (entry.Contains('/')) return IPNetwork.Parse(entry);
        var ip = IPAddress.Parse(entry);
        return new IPNetwork(ip, ip.GetAddressBytes().Length * 8);
    }
}
