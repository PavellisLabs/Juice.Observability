using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Juice.Observability.Extensibility;
using Juice.Observability.Health.Delivery;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Integrations.Outbound
{
    /// <summary>
    /// The only way out of a plugin (W-27). A call goes only to a host and port the admin listed for the instance, checked before any DNS lookup; the
    /// connection is made by <see cref="SafeHttpClient"/>, which resolves once, checks every address with <see cref="DestinationPolicy"/> (loopback,
    /// link-local, metadata and reserved addresses are always refused; private ones unless the entry is internal) and connects to a checked address.
    /// Redirects are followed by hand, each hop checked against the list again, and a hop to another origin carries no credential. The client is made
    /// for one run or validation and reads the list again for every call (a removed host is refused on the next call), and refuses everything once it is closed.
    /// </summary>
    internal sealed class IntegrationHttpClient : IIntegrationHttpClient, IAsyncDisposable
    {
        private static readonly HashSet<string> RefusedHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Authorization", "Cookie", "Cookie2", "Set-Cookie", "Set-Cookie2", "Host", "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Trailer", "Upgrade",
            "Content-Length", "Expect", "Via", "Forwarded", "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto",
        };

        /// <summary>What a redirect to another origin keeps of the plugin's own headers.</summary>
        private static readonly HashSet<string> CrossOriginHeaders = new(StringComparer.OrdinalIgnoreCase) { "Accept", "Accept-Language", "User-Agent", "Content-Type" };

        private static readonly HashSet<string> CopiedContentHeaders = new(StringComparer.OrdinalIgnoreCase) { "Content-Type", "Content-Encoding", "Content-Language" };

        private const int MaxLogged = 253;

        private readonly Guid _instance;
        private readonly string _plugin;
        private readonly Func<CancellationToken, ValueTask<IReadOnlyList<IntegrationDestination>>> _list;
        private readonly IReadOnlySet<string> _declaredSecrets;
        private readonly IIntegrationSecrets _secrets;
        private readonly IntegrationsHttpOptions _options;
        private readonly IntegrationHttpMetrics _metrics;
        private readonly ILogger _logger;
        private readonly HttpClient _http;
        private readonly CancellationTokenSource _closed = new();

        /// <summary>A fixed list (a test's).</summary>
        public IntegrationHttpClient(Guid instance, string plugin, IReadOnlyList<IntegrationDestination> list, IReadOnlySet<string> declaredSecrets, IIntegrationSecrets secrets,
            IntegrationsHttpOptions options, IntegrationHttpMetrics metrics, ILogger logger)
            : this(instance, plugin, _ => ValueTask.FromResult(list), declaredSecrets, secrets, options, metrics, logger)
        {
        }

        /// <summary>
        /// <paramref name="list"/> is the instance's destination list as it is <b>now</b>, read for every call, every redirect hop and every new connection: an
        /// admin's change takes effect on the plugin's next call, however long the run or validation that holds this client lives. A list that can't be read is an
        /// empty one (nothing allowed).
        /// </summary>
        public IntegrationHttpClient(Guid instance, string plugin, Func<CancellationToken, ValueTask<IReadOnlyList<IntegrationDestination>>> list, IReadOnlySet<string> declaredSecrets,
            IIntegrationSecrets secrets, IntegrationsHttpOptions options, IntegrationHttpMetrics metrics, ILogger logger)
        {
            _instance = instance;
            _plugin = plugin;
            _list = list;
            _declaredSecrets = declaredSecrets;
            _secrets = secrets;
            _options = options;
            _metrics = metrics;
            _logger = logger;
            // Only internal entries are allowlisted: a private address is reachable only through one. Plain http is decided per destination by this class.
            _http = SafeHttpClient.Create(TimeSpan.FromSeconds(10), allowHttpToAllowlisted: true, async ct =>
            {
                var allowlist = new List<AllowedDestination>();
                foreach (var d in (await CurrentAsync(ct)).Where(d => d.Internal))
                {
                    allowlist.Add(new AllowedDestination(d.Host, [d.Port]));
                    if (d.Host.Contains(':'))
                    {
                        allowlist.Add(new AllowedDestination($"[{d.Host}]", [d.Port]));
                    }
                }
                return (IReadOnlyList<AllowedDestination>)allowlist;
            });
        }

        private async ValueTask<IReadOnlyList<IntegrationDestination>> CurrentAsync(CancellationToken ct)
        {
            try
            {
                return await _list(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Fail closed: nothing is listed when the list can't be read.
                _logger.LogWarning("Integration {Plugin} {Instance}: the destination list could not be read ({Error})", _plugin, _instance.ToString("N"), e.GetType().Name);
                return [];
            }
        }

        public async Task<IntegrationHttpResponse> SendAsync(IntegrationHttpRequest request, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(request);
            var label = IntegrationHttpMetrics.Unlisted;
            var result = "failed";
            try
            {
                var response = await SendCoreAsync(request, ct, destination => label = destination.Key);
                result = response.StatusCode >= 400 ? "http_error" : "ok";
                return response;
            }
            catch (IntegrationEgressException e)
            {
                result = IntegrationHttpMetrics.Refused(e.Reason);
                throw;
            }
            catch (TimeoutException)
            {
                result = "timeout";
                throw;
            }
            finally
            {
                _metrics.Count(_plugin, _instance, label, result);
            }
        }

        private async Task<IntegrationHttpResponse> SendCoreAsync(IntegrationHttpRequest request, CancellationToken ct, Action<IntegrationDestination> listed)
        {
            var uri = request.Uri ?? throw new ArgumentException("The request needs an absolute URI.", nameof(request));
            if (_closed.IsCancellationRequested)
            {
                throw Refuse(IntegrationEgressRefusal.Closed, uri);
            }
            if (!uri.IsAbsoluteUri)
            {
                throw new ArgumentException("The request needs an absolute URI.", nameof(request));
            }
            if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp || uri.UserInfo.Length > 0)
            {
                throw Refuse(IntegrationEgressRefusal.SchemeRefused, uri);
            }
            // The list is read before anything resolves a name: a host that isn't listed never reaches DNS.
            var destination = await FindAsync(uri, ct);
            if (destination is null)
            {
                throw Refuse(IntegrationEgressRefusal.NotListed, uri);
            }
            listed(destination);
            if (uri.Scheme == Uri.UriSchemeHttp && !destination.AllowHttp)
            {
                throw Refuse(IntegrationEgressRefusal.SchemeRefused, uri);
            }
            var headers = CheckHeaders(request.Headers, uri);
            var timeout = request.Timeout is { } asked && asked > TimeSpan.Zero ? asked : _options.DefaultTimeout;
            if (timeout > _options.MaxTimeout)
            {
                timeout = _options.MaxTimeout;
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _closed.Token);
            linked.CancelAfter(timeout);
            try
            {
                var body = await BufferAsync(request.Content, uri, linked.Token);
                var authorization = await CredentialAsync(request.Credential, uri, linked.Token);
                return await FollowAsync(request.Method, uri, destination, headers, body, authorization, listed, linked.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (_closed.IsCancellationRequested)
                {
                    throw Refuse(IntegrationEgressRefusal.Closed, uri);
                }
                throw new TimeoutException("The request timed out.");
            }
        }

        private async Task<IntegrationHttpResponse> FollowAsync(HttpMethod method, Uri uri, IntegrationDestination destination, IReadOnlyList<KeyValuePair<string, string>> headers,
            (byte[] Bytes, IReadOnlyList<KeyValuePair<string, string>> Headers)? body, KeyValuePair<string, string>? credential, Action<IntegrationDestination> listed, CancellationToken ct)
        {
            var origin = uri;
            for (var hop = 0; ; hop++)
            {
                using var message = new HttpRequestMessage(method, uri);
                foreach (var (name, value) in headers)
                {
                    message.Headers.TryAddWithoutValidation(name, value);
                }
                if (credential is { } c)
                {
                    message.Headers.TryAddWithoutValidation(c.Key, c.Value);
                }
                if (body is { } b)
                {
                    message.Content = new ByteArrayContent(b.Bytes);
                    foreach (var (name, value) in b.Headers)
                    {
                        message.Content.Headers.TryAddWithoutValidation(name, value);
                    }
                }
                HttpResponseMessage response;
                try
                {
                    response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
                }
                catch (HttpRequestException e) when (Blocked(e) is { } refusal)
                {
                    throw Refuse(refusal, uri);
                }
                using (response)
                {
                    var status = (int)response.StatusCode;
                    if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                    {
                        if (hop >= _options.MaxRedirects)
                        {
                            throw Refuse(IntegrationEgressRefusal.RedirectRefused, uri);
                        }
                        var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
                        if (next.Scheme != Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttp || next.UserInfo.Length > 0)
                        {
                            throw Refuse(IntegrationEgressRefusal.RedirectRefused, next);
                        }
                        var target = await FindAsync(next, ct);
                        if (target is null || next.Scheme == Uri.UriSchemeHttp && !target.AllowHttp)
                        {
                            throw Refuse(IntegrationEgressRefusal.RedirectRefused, next);
                        }
                        // The hop that answered with the redirect is counted under the destination it hit; the next hop is counted under its own.
                        _metrics.Count(_plugin, _instance, destination.Key, "ok");
                        listed(target);
                        if (!SameOrigin(origin, next))
                        {
                            // A credential, and any header the plugin set beyond the plain ones, belong to the host they were meant for.
                            credential = null;
                            headers = [.. headers.Where(h => CrossOriginHeaders.Contains(h.Key))];
                            origin = next;
                        }
                        if (status == 303 && method != HttpMethod.Head || status is 301 or 302 && method == HttpMethod.Post)
                        {
                            method = HttpMethod.Get;
                            body = null;
                        }
                        uri = next;
                        destination = target;
                        continue;
                    }
                    return await ReadAsync(response, uri, ct);
                }
            }
        }

        private async Task<IntegrationHttpResponse> ReadAsync(HttpResponseMessage response, Uri uri, CancellationToken ct)
        {
            var cap = _options.MaxResponseBytes;
            if (response.Content.Headers.ContentLength is { } length && length > cap)
            {
                throw Refuse(IntegrationEgressRefusal.ResponseTooLarge, uri);
            }
            using var buffer = new MemoryStream();
            await using (var stream = await response.Content.ReadAsStreamAsync(ct))
            {
                var chunk = new byte[16 * 1024];
                int read;
                while ((read = await stream.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffer.Length + read > cap)
                    {
                        throw Refuse(IntegrationEgressRefusal.ResponseTooLarge, uri);
                    }
                    buffer.Write(chunk, 0, read);
                }
            }
            var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            {
                // A plugin never sees a cookie the remote sets.
                if (!name.StartsWith("Set-Cookie", StringComparison.OrdinalIgnoreCase))
                {
                    headers[name] = [.. values];
                }
            }
            return new IntegrationHttpResponse((int)response.StatusCode, headers, buffer.ToArray());
        }

        /// <summary>The request body, read once (a redirect that keeps the method sends it again), at most the cap.</summary>
        private async Task<(byte[] Bytes, IReadOnlyList<KeyValuePair<string, string>> Headers)?> BufferAsync(HttpContent? content, Uri uri, CancellationToken ct)
        {
            if (content is null)
            {
                return null;
            }
            var cap = _options.MaxRequestBytes;
            if (content.Headers.ContentLength is { } length && length > cap)
            {
                throw Refuse(IntegrationEgressRefusal.RequestTooLarge, uri);
            }
            using var buffer = new CappedStream(cap);
            try
            {
                await content.CopyToAsync(buffer, ct);
            }
            catch (Exception e) when (e is CappedStream.OverCapException || e.InnerException is CappedStream.OverCapException)
            {
                throw Refuse(IntegrationEgressRefusal.RequestTooLarge, uri);
            }
            var headers = new List<KeyValuePair<string, string>>();
            foreach (var (name, values) in content.Headers.Where(h => CopiedContentHeaders.Contains(h.Key)))
            {
                var text = string.Join(", ", values);
                if (HasControl(text))
                {
                    throw Refuse(IntegrationEgressRefusal.HeaderRefused, uri);
                }
                headers.Add(new(name, text));
            }
            return (buffer.ToArray(), headers);
        }

        /// <summary>The plugin's own headers, checked: none of the ones that carry identity, route the call or frame the message.</summary>
        private List<KeyValuePair<string, string>> CheckHeaders(IReadOnlyDictionary<string, string>? headers, Uri uri)
        {
            var list = new List<KeyValuePair<string, string>>();
            foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            {
                if (string.IsNullOrWhiteSpace(name) || RefusedHeaders.Contains(name) || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
                    || !IsToken(name) || value is null || HasControl(value))
                {
                    throw Refuse(IntegrationEgressRefusal.HeaderRefused, uri);
                }
                list.Add(new(name, value));
            }
            return list;
        }

        /// <summary>The header a credential becomes. The secret must be one the plugin declared, and is read now, after the destination passed.</summary>
        private async Task<KeyValuePair<string, string>?> CredentialAsync(IntegrationCredential? credential, Uri uri, CancellationToken ct)
        {
            async Task<string> Secret(string name)
            {
                // The ingest token belongs to the integration receiver: it is never sent to an outbound host.
                if (string.Equals(name, Ingest.IntegrationOtlpToken.SecretName, StringComparison.OrdinalIgnoreCase))
                {
                    throw Refuse(IntegrationEgressRefusal.HeaderRefused, uri);
                }
                if (!_declaredSecrets.Contains(name))
                {
                    throw new IntegrationSecretException(name, "not a declared secret");
                }
                var value = await _secrets.GetAsync(name, ct);
                if (HasControl(value))
                {
                    throw Refuse(IntegrationEgressRefusal.HeaderRefused, uri);
                }
                return value;
            }

            switch (credential)
            {
                case null:
                    return null;
                case IntegrationCredential.Bearer bearer:
                    return new("Authorization", "Bearer " + await Secret(bearer.Secret));
                case IntegrationCredential.Basic basic:
                    var user = await Secret(basic.UserSecret);
                    var password = await Secret(basic.PasswordSecret);
                    return new("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
                case IntegrationCredential.Header header:
                    if (!IsToken(header.Name) || RefusedHeaders.Contains(header.Name) && !header.Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                        || header.Name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase))
                    {
                        throw Refuse(IntegrationEgressRefusal.HeaderRefused, uri);
                    }
                    return new(header.Name, await Secret(header.Secret));
                default:
                    throw Refuse(IntegrationEgressRefusal.HeaderRefused, uri);
            }
        }

        private async ValueTask<IntegrationDestination?> FindAsync(Uri uri, CancellationToken ct)
        {
            var host = CanonicalHost(uri);
            return (await CurrentAsync(ct)).FirstOrDefault(d => d.Port == uri.Port && string.Equals(d.Host, host, StringComparison.Ordinal));
        }

        /// <summary>The host the way the list stores it (see <see cref="IntegrationDestinations.CanonicalHost"/>), without refusing anything.</summary>
        internal static string CanonicalHost(Uri uri)
        {
            var host = uri.IdnHost.Trim('[', ']');
            return IPAddress.TryParse(host, out var address) ? DestinationPolicy.Normalize(address).ToString() : host.TrimEnd('.').ToLowerInvariant();
        }

        private static bool SameOrigin(Uri a, Uri b) => a.Scheme == b.Scheme && a.Port == b.Port && string.Equals(CanonicalHost(a), CanonicalHost(b), StringComparison.Ordinal);

        /// <summary>The refusal <see cref="SafeHttpClient"/>'s connect callback gave (it wraps it in the exception <c>HttpClient</c> throws), or null.</summary>
        private static IntegrationEgressRefusal? Blocked(Exception e)
        {
            for (var inner = e; inner is not null; inner = inner.InnerException)
            {
                if (inner is DestinationBlockedException blocked)
                {
                    return blocked.Reason.StartsWith("private_address", StringComparison.Ordinal) ? IntegrationEgressRefusal.PrivateNotInternal
                        : blocked.Reason == "https_required" ? IntegrationEgressRefusal.SchemeRefused
                        : IntegrationEgressRefusal.BlockedAddress;
                }
            }
            return null;
        }

        private IntegrationEgressException Refuse(IntegrationEgressRefusal reason, Uri uri)
        {
            var host = Printable(uri.IsAbsoluteUri ? $"{uri.IdnHost}:{uri.Port}" : "");
            _logger.LogWarning("Integration {Plugin} {Instance}: an outbound call was refused ({Reason}) to {Host}", _plugin, _instance.ToString("N"), reason, host);
            return new IntegrationEgressException(reason, host);
        }

        /// <summary>Text from a request, safe to log or show: no control characters, at most 253.</summary>
        private static string Printable(string text)
        {
            var clean = new string([.. text.Where(c => !char.IsControl(c))]);
            return clean.Length > MaxLogged ? clean[..MaxLogged] : clean;
        }

        private static bool HasControl(string text) => text.Any(c => char.IsControl(c) && c != '\t');

        private static bool IsToken(string name) => name.Length is > 0 and <= 128 && name.All(c => c is > ' ' and < (char)127 && !"()<>@,;:\\\"/[]?={}".Contains(c));

        public ValueTask DisposeAsync()
        {
            // A call in flight is cancelled and reports Closed; a later one is refused. The cancellation source is not disposed: a call may still read its token.
            _closed.Cancel();
            _http.Dispose();
            return ValueTask.CompletedTask;
        }

        /// <summary>A memory stream that refuses to grow past a cap.</summary>
        private sealed class CappedStream(int cap) : MemoryStream
        {
            internal sealed class OverCapException : Exception;

            public override void Write(byte[] buffer, int offset, int count)
            {
                Check(count);
                base.Write(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                Check(buffer.Length);
                base.Write(buffer);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Check(count);
                return base.WriteAsync(buffer, offset, count, cancellationToken);
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Check(buffer.Length);
                return base.WriteAsync(buffer, cancellationToken);
            }

            public override void WriteByte(byte value)
            {
                Check(1);
                base.WriteByte(value);
            }

            private void Check(int count)
            {
                if (Length + count > cap)
                {
                    throw new OverCapException();
                }
            }
        }
    }
}
