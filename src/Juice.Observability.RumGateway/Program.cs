// The RUM Gateway skeleton (RUM-0): alive, and refusing every ingest until RUM-1a adds the policy enforcement.
var builder = WebApplication.CreateSlimBuilder(args);
// The hosting log's "Request starting" lines carry the path, and the path carries the app key.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

var app = builder.Build();
app.MapGet("/healthz", () => Results.Ok());
app.Map("/v1/rum/{**rest}", () => Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
app.Run();

public partial class Program;
