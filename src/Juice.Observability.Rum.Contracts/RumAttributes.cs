namespace Juice.Observability.Rum.Contracts;

/// <summary>
/// Attribute and event names of browser telemetry. The resource attributes are the ones the Gateway stamps (a caller's values are deleted first);
/// the per-item ones are the only ones accepted from the SDK, everything else is dropped.
/// </summary>
public static class RumAttributes
{
    // Resource, stamped by the Gateway.
    public const string ServiceName = "service.name";
    public const string ServiceNamespace = "service.namespace";
    public const string Environment = "deployment.environment.name";
    public const string SourceId = "juice.source.id";
    public const string RetentionDays = "juice.rum.retention_days";
    public const string BrowserFamily = "browser.family";
    public const string BrowserMajor = "browser.version.major";
    public const string OsFamily = "os.family";
    /// <summary><c>desktop</c>, <c>mobile</c>, <c>tablet</c> or <c>other</c>.</summary>
    public const string DeviceType = "device.type";
    /// <summary><c>4g</c>, <c>3g</c>, <c>2g</c>, <c>slow-2g</c> or <c>unknown</c>.</summary>
    public const string Connection = "network.effective_type";

    // Per item, accepted from the SDK.
    public const string Route = "juice.rum.route";
    public const string Session = "juice.rum.session.id";
    public const string PageView = "juice.rum.page_view.id";
    public const string Propagated = "juice.rum.propagated";
    public const string HttpMethod = "http.request.method";
    public const string UrlTemplate = "url.template";
    public const string ServerAddress = "server.address";
    /// <summary>Allowlisted <c>k=v&amp;k2=v2</c> pairs only, on raw rows only (never in a rollup).</summary>
    public const string Query = "url.query";
    public const string Status = "http.response.status_code";
    /// <summary><c>LCP</c>, <c>INP</c>, <c>CLS</c>, <c>FCP</c> or <c>TTFB</c>.</summary>
    public const string VitalName = "juice.rum.vital.name";
    public const string VitalValue = "juice.rum.vital.value";
    /// <summary><c>good</c>, <c>needs-improvement</c> or <c>poor</c>.</summary>
    public const string VitalRating = "juice.rum.vital.rating";
    /// <summary><c>error</c>, <c>unhandledrejection</c> or <c>resource</c>.</summary>
    public const string ErrorKind = "juice.rum.error.kind";
    public const string ExceptionType = "exception.type";
    public const string ExceptionMessage = "exception.message";
    public const string ExceptionStacktrace = "exception.stacktrace";

    // Event names.
    public const string WebVitalEvent = "juice.rum.web_vital";
    public const string ErrorEvent = "juice.rum.error";
}

/// <summary>Bounds the Gateway enforces on what a browser sends.</summary>
public static class RumLimits
{
    public const int MaxBodyBytes = 65536;
    public const int MaxItemsPerRequest = 500;
    public const int MaxAttributesPerItem = 64;
    public const int MaxValueChars = 256;
    public const int MaxMessageChars = 1024;
    public const int MaxStackChars = 8192;
    public const int MaxRouteChars = 256;
    public const int MaxOriginChars = 300;
}

/// <summary>The <c>reason</c> of <c>juice.security.refusals{kind="rum.gateway.ingest"}</c>.</summary>
public static class RumRefusal
{
    public const string UnknownKey = "unknown_key";
    public const string Origin = "origin";
    public const string Rate = "rate";
    public const string Size = "size";
    public const string Schema = "schema";
    public const string Unavailable = "collector_unavailable";
    /// <summary>The Gateway has no readable snapshot, so it refuses everything.</summary>
    public const string NoSnapshot = "no_snapshot";
}
