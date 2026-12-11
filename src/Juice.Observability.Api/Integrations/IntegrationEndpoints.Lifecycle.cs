using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Integrations
{
    internal static partial class IntegrationEndpoints
    {
        // ── Lifecycle ──────────────────────────────────────────────────────────

        private static async Task<IResult> ValidateAsync(Guid tenantId, Guid id, HttpContext http, IntegrationsDbContext db, IIntegrationPluginRegistry plugins,
            IOptions<IntegrationsOptions> options, TimeProvider clock, Health.IntegrationHealthState runs, CancellationToken ct)
        {
            var (mutation, refused) = await BeginAsync(http, tenantId, "validate", id.ToString(), ct);
            if (mutation is null)
            {
                return refused!;
            }
            var instance = await db.Instances.SingleOrDefaultAsync(i => i.TenantId == tenantId && i.Id == id, ct);
            if (instance is null)
            {
                return NotFound(id);
            }
            if (instance.State is not (IntegrationState.Configured or IntegrationState.Validated or IntegrationState.Disabled or IntegrationState.Failed))
            {
                return Problem(StatusCodes.Status409Conflict, "Wrong state", $"A {instance.State} integration can't be validated; disable it first.");
            }
            if (!plugins.TryGet(instance.PluginKey, out var descriptor))
            {
                return Problem(StatusCodes.Status409Conflict, "Plugin not installed", $"The plugin '{instance.PluginKey}' is not installed.");
            }
            if (await FailOnVersionMismatchAsync(instance, descriptor, mutation, clock, ct) is { } mismatch)
            {
                return mismatch;
            }

            // What this validation vouches for, taken before the plugin runs; no transaction is open while it does.
            var hash = IntegrationHash.Of(instance);
            var report = await RunValidationAsync(instance, descriptor, http, options.Value, ct);
            var now = clock.GetUtcNow();
            var validation = new ValidationDto(report.Passed, report.Checks, now);

            instance.LastValidation = JsonSerializer.Serialize(validation, JsonSerializerOptions.Web);
            instance.State = report.Passed ? IntegrationState.Validated : IntegrationState.Configured;
            instance.StateReason = report.Passed ? null : "Validation failed";
            instance.ValidatedHash = report.Passed ? hash : null;
            instance.RunToken = null;
            instance.NextRunAt = null;
            if (report.Passed)
            {
                instance.ConsecutiveFailures = 0;
                instance.LastFailure = null;
                instance.LastFailureDetail = null;
            }
            Touch(instance, mutation.Actor, now);
            mutation.Audit(ModuleAuditOutcome.Succeeded, id.ToString(), AuditData(instance));
            // A racing update moved the version: this validated what is no longer there, and saves nothing.
            if (await SaveAsync(mutation, StatusCodes.Status409Conflict, "Integration changed", ct) is { } problem)
            {
                return problem;
            }
            runs.Cancel(id);
            http.Response.Headers.ETag = IntegrationMapping.Etag(instance);
            return Results.Ok(new IntegrationValidateResponse(IntegrationMapping.ToDto(instance, plugins, now, detail: true), validation));
        }

        private static async Task<ValidationReport> RunValidationAsync(IntegrationInstance instance, IntegrationDescriptor descriptor, HttpContext http,
            IntegrationsOptions options, CancellationToken ct)
        {
            IntegrationRunContext? context = null;
            ValidationReport? report = null;
            ValidationCheck? failure = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.ValidateTimeout);
            // The plugin gets a scope, and so a database context, of its own: one that ignores cancellation and runs on after the request moved on
            // never shares the request's context (EF allows one operation at a time on it).
            var scope = http.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            Task<ValidationReport>? call = null;
            try
            {
                var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
                var checkpoints = new RunCheckpoints(async (stream, token) =>
                {
                    var row = await db.Checkpoints.AsNoTracking().SingleOrDefaultAsync(c => c.InstanceId == instance.Id && c.Stream == stream, token);
                    return row is null ? null : new IntegrationCheckpoint(row.Stream, row.Watermark, row.Cursor);
                }, readOnly: true);
                context = IntegrationContextFactory.Create(instance, scope.ServiceProvider, checkpoints);
                var plugin = scope.ServiceProvider.GetRequiredService<IIntegrationPluginRegistry>().Resolve(scope.ServiceProvider, descriptor.Key);
                call = plugin.ValidateAsync(context, timeout.Token);
                // A plugin that ignores its token is stopped waiting for all the same.
                report = await call.WaitAsync(options.ValidateTimeout, ct);
            }
            catch (Exception e) when ((e is OperationCanceledException && !ct.IsCancellationRequested) || e is TimeoutException)
            {
                failure = new ValidationCheck("timeout", false, $"The plugin did not answer within {options.ValidateTimeout.TotalSeconds:0} seconds.");
            }
            catch (IntegrationSecretException e)
            {
                failure = new ValidationCheck("secrets", false, e.Message);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failure = new ValidationCheck("plugin", false, $"The plugin failed: {e.GetType().Name}: {e.Message}");
            }
            finally
            {
                // The scope lives as long as the plugin's call does, which may be past this request.
                if (call is { IsCompleted: false })
                {
                    // A call we stopped waiting for is cancelled and its run objects closed now (its outbound client refuses from here on), as a run's are when it ends;
                    // only the scope (the plugin's database context) outlives it.
                    // A callback the plugin registered on its token may throw when it is cancelled (an AggregateException from Cancel): that never turns the timeout
                    // into a 500, and the run objects and the scope are released all the same.
                    await IntegrationRunServices.AbandonAsync(timeout, scope.ServiceProvider.GetRequiredService<RunResources>(),
                        () => _ = call.ContinueWith(_ => scope.DisposeAsync().AsTask(), TaskScheduler.Default));
                }
                else
                {
                    await scope.DisposeAsync();
                }
            }
            // Whatever the plugin said, and whatever it failed with, is cleaned of the secrets it resolved and capped.
            var values = context is null ? [] : IntegrationContextFactory.ResolvedValues(context);
            var checks = (report?.Checks ?? []).Concat(failure is null ? [] : [failure]).Take(20)
                .Select(c => new ValidationCheck(IntegrationScrubber.Clean(c?.Name, values, 64) ?? "check", c?.Passed ?? false, IntegrationScrubber.Clean(c?.Detail, values))).ToList();
            var passed = failure is null && report is { Passed: true } && checks.All(c => c.Passed);
            return new ValidationReport(passed, checks);
        }

        private static async Task<IResult?> FailOnVersionMismatchAsync(IntegrationInstance instance, IntegrationDescriptor descriptor, IModuleMutation mutation, TimeProvider clock,
            CancellationToken ct)
        {
            if (instance.ConfigVersion == descriptor.Config.Version)
            {
                return null;
            }
            var reason = $"config version {instance.ConfigVersion}, plugin expects {descriptor.Config.Version}";
            // A Disabled instance stays Disabled: Failed would put it back on the worker's schedule (and raise an alert) for something an admin switched off.
            // Its validation is forgotten either way, so it can't be enabled before it is saved and validated again.
            if (instance.State != IntegrationState.Disabled)
            {
                instance.State = IntegrationState.Failed;
            }
            instance.StateReason = reason;
            instance.ValidatedHash = null;
            instance.RunToken = null;
            Touch(instance, mutation.Actor, clock.GetUtcNow());
            mutation.Audit(ModuleAuditOutcome.Failed, instance.Id.ToString(), AuditData(instance));
            await SaveAsync(mutation, StatusCodes.Status409Conflict, "Integration changed", ct);
            return Problem(StatusCodes.Status409Conflict, "Config version mismatch", reason + ". Edit and save the configuration, then validate it again.");
        }

        private static async Task<IResult> EnableAsync(Guid tenantId, Guid id, HttpContext http, IntegrationsDbContext db, IIntegrationPluginRegistry plugins, TimeProvider clock,
            CancellationToken ct)
        {
            var (mutation, refused) = await BeginAsync(http, tenantId, "enable", id.ToString(), ct);
            if (mutation is null)
            {
                return refused!;
            }
            var instance = await db.Instances.SingleOrDefaultAsync(i => i.TenantId == tenantId && i.Id == id, ct);
            if (instance is null)
            {
                return NotFound(id);
            }
            if (!plugins.TryGet(instance.PluginKey, out var descriptor))
            {
                return Problem(StatusCodes.Status409Conflict, "Plugin not installed", $"The plugin '{instance.PluginKey}' is not installed.");
            }
            if (await FailOnVersionMismatchAsync(instance, descriptor, mutation, clock, ct) is { } mismatch)
            {
                return mismatch;
            }
            // Validated, or Disabled after a validation of exactly what is stored now: anything edited since has no hash to match.
            if (instance.State is not (IntegrationState.Validated or IntegrationState.Disabled) || instance.ValidatedHash is null || instance.ValidatedHash != IntegrationHash.Of(instance))
            {
                return Problem(StatusCodes.Status409Conflict, "Not validated", "Validate the current configuration before enabling it.");
            }
            var now = clock.GetUtcNow();
            instance.State = IntegrationState.Enabled;
            instance.StateReason = null;
            instance.NextRunAt = now;
            instance.RunToken = null;
            instance.ConsecutiveFailures = 0;
            instance.LastFailure = null;
            instance.LastFailureDetail = null;
            Touch(instance, mutation.Actor, now);
            mutation.Audit(ModuleAuditOutcome.Succeeded, id.ToString(), AuditData(instance));
            if (await SaveAsync(mutation, StatusCodes.Status409Conflict, "Integration changed", ct) is { } problem)
            {
                return problem;
            }
            http.Response.Headers.ETag = IntegrationMapping.Etag(instance);
            return Results.Ok(IntegrationMapping.ToDto(instance, plugins, now, detail: true));
        }

        private static async Task<IResult> DisableAsync(Guid tenantId, Guid id, HttpContext http, IntegrationsDbContext db, IIntegrationPluginRegistry plugins, TimeProvider clock,
            Health.IntegrationHealthState runs, CancellationToken ct)
        {
            var (mutation, refused) = await BeginAsync(http, tenantId, "disable", id.ToString(), ct);
            if (mutation is null)
            {
                return refused!;
            }
            var instance = await db.Instances.SingleOrDefaultAsync(i => i.TenantId == tenantId && i.Id == id, ct);
            if (instance is null)
            {
                return NotFound(id);
            }
            var now = clock.GetUtcNow();
            if (instance.State != IntegrationState.Disabled)
            {
                instance.State = IntegrationState.Disabled;
                instance.StateReason = null;
                instance.RunToken = null;
                instance.NextRunAt = null;
                Touch(instance, mutation.Actor, now);
                mutation.Audit(ModuleAuditOutcome.Succeeded, id.ToString(), AuditData(instance));
                if (await SaveAsync(mutation, StatusCodes.Status409Conflict, "Integration changed", ct) is { } problem)
                {
                    return problem;
                }
                runs.Cancel(id);
            }
            http.Response.Headers.ETag = IntegrationMapping.Etag(instance);
            return Results.Ok(IntegrationMapping.ToDto(instance, plugins, now, detail: true));
        }
    }
}
