// The Browser RUM Gateway (W-79, W-83, W-84): the public ingest point for browser telemetry. Kestrel's endpoints (HTTPS on 4330, /healthz on
// http://127.0.0.1:4331) are configuration: the image sets them.
using Juice.Observability.Rum.Contracts;
using Juice.Observability.RumGateway;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseKestrelHttpsConfiguration();
// One byte over the limit is enough for Ingest to tell 413; Kestrel ends a body past it without waiting for the rest.
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = RumLimits.MaxBodyBytes + 1);
// The hosting log's "Request starting" lines carry the path, and the path carries the app key.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection(GatewayOptions.Section));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<SnapshotStore>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SnapshotStore>());
builder.Services.AddSingleton<RateLimiter>();
builder.Services.AddSingleton<GatewayToken>();
builder.Services.AddSingleton<Forwarder>();
builder.Services.AddSingleton<Ingest>();
builder.Services.AddHostedService<MetricsExport>();
builder.Services.AddHttpClient(Forwarder.ClientName, c => c.Timeout = TimeSpan.FromSeconds(5))
    .ConfigurePrimaryHttpMessageHandler(sp => Forwarder.Handler(sp.GetRequiredService<IOptions<GatewayOptions>>().Value));

var app = builder.Build();
app.MapGet("/healthz", () => Results.Ok());
app.Map("/v1/rum/{appKey}/{signal}", (HttpContext context, string appKey, string signal, Ingest ingest) => ingest.HandleAsync(context, appKey, signal));
app.Run();

public partial class Program;
