using Juice.Observability.Api;
using Juice.Observability.Api.Modules.Listeners;

// The reference host: the platform packages plus the Console served from wwwroot on the same origin. A customer's own
// host makes the same three calls.
// `notifications migrate` was removed in 2.0 (the legacy webhooks it migrated are gone): it says so and exits 2.
if (RemovedCommands.IsRemoved(args))
{
    Environment.ExitCode = await RemovedCommands.RunAsync(args, Console.Error);
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJuiceObservabilityFiles();
builder.Services.AddJuiceObservability(builder.Configuration);

var app = builder.Build();
// The migrator's run (Database:MigrateOnly): every migration, then exit, before any worker starts.
if (await app.MigrateOnlyAsync())
{
    return;
}

// A module's own listener (the agents module's agent port, say): its port answers only its prefix, and the main port 404s the prefix.
app.UseObservabilityModuleListeners();
app.UseCorrelationId();
app.UseExceptionHandler();
app.UseStatusCodePages();
// The Console (wwwroot, when the image includes it): static files on the API's own origin, never framed.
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
// Any other path outside /api, /health and the notifications admin API is a Console route. API paths keep routing's own answers (404, 405).
app.MapFallbackToFile("{*path:nonfile:regex(^(?!(api|health|notifications/api)(/|$)).*$)}", "index.html").AllowAnonymous();
// The notification pages' links end in keys with dots (types/observability.alert.firing), which `nonfile` takes for files: under their mount
// every path is a Console route (their chunks load from the root).
app.MapFallbackToFile("alerts/notifications/{**path}", "index.html").AllowAnonymous();

app.Run();

/// <summary>Exposed for <c>WebApplicationFactory</c> in tests.</summary>
public partial class Program;
