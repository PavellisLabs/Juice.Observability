using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;

namespace Juice.Observability.Discovery
{
    /// <summary>
    /// The HTTP clients for a ClickHouse whose certificate comes from a private CA (<see cref="ClickHouseOptions.CaFile"/>): that CA is the only
    /// root they trust, the host name is checked as usual, and nothing else in the process trusts it. One handler per CA file, read once.
    /// </summary>
    internal sealed class ClickHouseCa : IHttpClientFactory
    {
        public const string ClientName = "clickhouse";

        private static readonly ConcurrentDictionary<string, ClickHouseCa> Factories = new();

        private readonly SocketsHttpHandler handler;

        private ClickHouseCa(string caFile)
        {
            var policy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                // A private CA publishes no revocation list.
                RevocationMode = X509RevocationMode.NoCheck,
            };
            policy.CustomTrustStore.ImportFromPemFile(caFile);
            // The driver's own handler sets only this: connections idle longer than ClickHouse keeps them are not reused.
            handler = new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromSeconds(5) };
            handler.SslOptions.CertificateChainPolicy = policy;
        }

        public static ClickHouseCa For(string caFile) => Factories.GetOrAdd(caFile, file => new ClickHouseCa(file));

        // The driver's default request timeout, which it applies only to clients it creates itself.
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(2) };
    }
}
