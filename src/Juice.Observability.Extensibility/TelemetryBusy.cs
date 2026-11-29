using Microsoft.AspNetCore.Http;

namespace Juice.Observability.Extensibility;

/// <summary>
/// A module's interactive telemetry read (<see cref="TelemetryScope.QueryInteractiveAsync{T}"/>) was refused for load: the core's API query slots stayed taken for
/// as long as a query may wait, ClickHouse refused or cut it under load (busy codes 159, 202 and 241), or the client's own timeout ran out. The core answers its
/// own endpoints the same way: 503 "Busy, try again" with <c>Retry-After</c>. A module maps it with <see cref="ToResult"/>; one it lets through, the host maps.
/// </summary>
public sealed class ScopedQueryBusyException(string message, Exception? inner = null, int retryAfterSeconds = ScopedQueryBusyException.DefaultRetryAfterSeconds)
    : Exception(message, inner)
{
    /// <summary>The core's own retry hint for a busy answer, in seconds.</summary>
    public const int DefaultRetryAfterSeconds = 5;

    /// <summary>The problem's title, as the core's telemetry endpoints answer it.</summary>
    public const string Title = "Busy, try again";

    /// <summary>The problem's detail, as the core's telemetry endpoints answer it.</summary>
    public const string Detail = "The telemetry store is answering as many queries as it allows. Try again in a few seconds, or narrow the time range.";

    /// <summary>How long a caller should wait before it tries again.</summary>
    public TimeSpan RetryAfter { get; } = TimeSpan.FromSeconds(retryAfterSeconds);

    /// <summary>The 503 the core's own endpoints answer: a problem body with the core's title and detail, and <c>Retry-After</c>.</summary>
    public IResult ToResult() => new BusyResult((int)RetryAfter.TotalSeconds);

    private sealed class BusyResult(int retryAfterSeconds) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: Title, detail: Detail).ExecuteAsync(httpContext);
        }
    }
}
