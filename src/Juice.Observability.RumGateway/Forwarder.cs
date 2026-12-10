using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Microsoft.Extensions.Options;

namespace Juice.Observability.RumGateway;

/// <summary>
/// The Gateway's own source token (W-84): the API writes it, by rename. Read on every use (one short line), so a rotated token is used at once;
/// a rotation keeps the length, so a cache keyed on the file's time and size could miss one. Never logged.
/// </summary>
internal sealed partial class GatewayToken(IOptions<GatewayOptions> options)
{
    /// <summary>The token, or null while the file is missing, unreadable or not a token.</summary>
    public string? Current()
    {
        try
        {
            var line = File.ReadLines(options.Value.TokenFile).FirstOrDefault()?.Trim();
            return line is not null && Shape().IsMatch(line) ? line : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The Gateway's source id, from the token text (<c>jot_&lt;source&gt;_&lt;secret&gt;</c>).</summary>
    public static string SourceIdOf(string token) => token[4..36];

    [GeneratedRegex(@"^jot_[0-9a-f]{32}_[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}

/// <summary>
/// Sends a normalized request to the RUM Collector as OTLP protobuf under the Gateway's token, at most <see cref="MaxConcurrent"/> at once.
/// No buffer and no retry (W-84): a failure, a timeout or a full gate is the caller's 503.
/// </summary>
internal sealed class Forwarder(IHttpClientFactory clients, GatewayToken token, IOptions<GatewayOptions> options)
{
    public const string ClientName = "rum-collector";
    public const int MaxConcurrent = 64;

    private readonly SemaphoreSlim _gate = new(MaxConcurrent);

    public async Task<bool> SendAsync(string signal, IMessage message, CancellationToken ct)
    {
        if (token.Current() is not { } bearer || !_gate.Wait(0)) return false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{options.Value.CollectorEndpoint.TrimEnd('/')}/v1/{signal}")
            {
                Content = new ByteArrayContent(message.ToByteArray()) { Headers = { ContentType = new("application/x-protobuf") } },
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await clients.CreateClient(ClientName).SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The handler for the Collector's TLS: chained to <see cref="GatewayOptions.CaFile"/> when one is set, else the system's trust.</summary>
    public static SocketsHttpHandler Handler(GatewayOptions options)
    {
        var handler = new SocketsHttpHandler();
        if (options.CaFile.Length > 0)
        {
            handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                CustomTrustStore = { X509CertificateLoader.LoadCertificateFromFile(options.CaFile) },
                RevocationMode = X509RevocationMode.NoCheck,
            };
        }
        return handler;
    }
}
