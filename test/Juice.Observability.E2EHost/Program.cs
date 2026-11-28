using Juice.Observability.Agents;
using Juice.Observability.Api;
using Juice.Observability.Tests.Integrations.Sample;

// TEST ONLY: src/Juice.Observability.Host's composition (keep in step with its Program.cs) plus the test module `sample`, which
// registers the integration plugin `sample.jobs` (console/e2e/integrations.mjs). The release image is built from the Host project alone.
var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJuiceObservabilityFiles();
builder.Services.AddJuiceObservability(builder.Configuration);
builder.AddObservabilityModule<SampleModule>();
builder.WebHost.ConfigureKestrel((context, kestrel) => kestrel.ListenForAgents(context.Configuration));

var app = builder.Build();

app.UseAgentListener();
app.UseCorrelationId();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use((context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.XFrameOptions = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    return next(context);
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

app.MapJuiceObservability();
app.MapFallbackToFile("{*path:nonfile:regex(^(?!(api|health|notifications/api)(/|$)).*$)}", "index.html").AllowAnonymous();
app.MapFallbackToFile("alerts/notifications/{**path}", "index.html").AllowAnonymous();

app.Run();
