using Juice.Observability.Agents;
using Juice.Observability.Api;
using Juice.Observability.Api.Modules.Listeners;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Integrations.Sample;

// TEST ONLY: src/Juice.Observability.Host's composition (keep in step with its Program.cs) plus the test module `sample`, which
// registers the integration plugin `sample.jobs` (console/e2e/integrations.mjs). The release image is built from the Host project alone.
var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJuiceObservabilityFiles();
builder.Services.AddJuiceObservability(builder.Configuration);
builder.AddObservabilityModule<SampleModule>();
// Only while the core carries the agents itself (Modules:agents:Internal, default true): the module that takes them over has a listener of its own.
builder.WebHost.ConfigureKestrel((context, kestrel) =>
{
    if (context.Configuration.GetValue(Juice.Observability.Data.CoreMovedFeatures.SwitchKey("agents"), true))
    {
        kestrel.ListenForAgents(context.Configuration);
    }
});

var app = builder.Build();

// The e2e fixture (console/e2e/integration-refs.mjs): with SampleJobs:E2eFixture=true every run of sample.jobs reports one reference, maps it to the demo shop's
// checkout service (Identifier) and reports one relationship between the demo shop's services. Off by default; this host is never the release image.
if (app.Configuration.GetValue<bool>("SampleJobs:E2eFixture"))
{
    app.Services.GetRequiredService<SampleJobsControl>().OnCollect = (_, sinks, _) =>
    {
        var checkout = CoreEntityRef.Service("demo-shop", "checkout");
        sinks.ExternalRefs.Upsert(new("sample.job", "job-e2e-1", "Nightly orders job", new Dictionary<string, string> { ["team"] = "payments" }));
        sinks.Mappings.Map("sample.job", "job-e2e-1", checkout, MappingBasis.Identifier, "the job is labelled with the service name");
        sinks.Relationships.Report(checkout, IntegrationRelation.Calls, CoreEntityRef.Service("demo-shop", "payments"), "the job calls payments in its steps", "production");
        return Task.CompletedTask;
    };
}

app.UseAgentListener();
app.UseObservabilityModuleListeners();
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
