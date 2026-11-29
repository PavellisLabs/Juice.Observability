namespace Juice.Observability.Extensibility;

// The only way an integration plugin calls out (integration I3). Calls go to the host:port pairs an admin listed for the instance, and nowhere else; the
// analyzer shipped in this package (JOI0001) fails the build of a plugin that uses raw HTTP or sockets instead. Grows additively.

/// <summary>
/// The outbound client of one run or validation. Every call is checked against the instance's destination list, the resolved addresses are checked and
/// pinned, and credentials are added by the core from the descriptor's declared secrets. A call that is refused throws <see cref="IntegrationEgressException"/>.
/// Closed (every call refused with <see cref="IntegrationEgressRefusal.Closed"/>) once the run or validation returns.
/// </summary>
public interface IIntegrationHttpClient
{
    Task<IntegrationHttpResponse> SendAsync(IntegrationHttpRequest request, CancellationToken ct);
}

/// <summary>
/// One request. <see cref="Uri"/> is absolute and has no user-info. <see cref="Headers"/> may not hold <c>Authorization</c>, <c>Proxy-*</c>, <c>Cookie</c>, <c>Host</c>
/// or hop-by-hop headers: a credential is named in <see cref="Credential"/> by a declared secret, never given as text.
/// </summary>
public sealed record IntegrationHttpRequest(HttpMethod Method, Uri Uri)
{
    public HttpContent? Content { get; init; }

    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    public IntegrationCredential? Credential { get; init; }

    /// <summary>Default 30 seconds, at most the host's maximum, never beyond the run.</summary>
    public TimeSpan? Timeout { get; init; }
}

/// <summary>A credential the core adds to the request from the instance's secrets. Each name must be a secret the plugin's descriptor declares. It is dropped when a redirect changes the host.</summary>
public abstract record IntegrationCredential
{
    public sealed record Bearer(string Secret) : IntegrationCredential;

    public sealed record Basic(string UserSecret, string PasswordSecret) : IntegrationCredential;

    public sealed record Header(string Name, string Secret) : IntegrationCredential;
}

/// <summary>The whole response, buffered (up to the host's cap). <c>Set-Cookie</c> is removed from <see cref="Headers"/>.</summary>
public sealed record IntegrationHttpResponse(int StatusCode, IReadOnlyDictionary<string, IReadOnlyList<string>> Headers, ReadOnlyMemory<byte> Body);

public enum IntegrationEgressRefusal { NotListed, BlockedAddress, PrivateNotInternal, SchemeRefused, RedirectRefused, HeaderRefused, ResponseTooLarge, RequestTooLarge, Closed }

/// <summary>A call the core refused. Says why and which destination (<c>host:port</c> of the request, capped); it never holds a credential or the request's text.</summary>
public sealed class IntegrationEgressException(IntegrationEgressRefusal reason, string destination)
    : Exception($"The outbound call was refused ({reason}) for {(destination.Length > 253 ? destination[..253] : destination)}.")
{
    public IntegrationEgressRefusal Reason { get; } = reason;

    public string Destination { get; } = destination;
}
