using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Juice.Notifications;
using Juice.Notifications.Inbox;
using Juice.Notifications.Types;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Notifications;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.M5Seams
{
    // The modules of the M5 seam tests (core 2.0 M5, W-29): each is what a module that took a moved feature over would register. They are named for the features, so a
    // test composes one only with the feature's switch off (Modules:<feature>:Internal=false).

    internal static class M5
    {
        /// <summary>The switches off for the features named.</summary>
        public static Dictionary<string, string?> Off(params string[] features)
            => features.ToDictionary(f => CoreMovedFeatures.SwitchKey(f), _ => (string?)"false");

        /// <summary>A throwaway server certificate: the listener's TLS is only checked, never connected to.</summary>
        public static X509Certificate2 Certificate()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        }
    }

    public sealed class MergeItem
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public string Name { get; set; } = "";
    }

    /// <summary>The correlation module's own data: one table in its own schema, written in the same transaction as the merge.</summary>
    public sealed class MergeDbContext(DbContextOptions<MergeDbContext> options) : ModuleDbContext(options)
    {
        public override string Module => "correlation";

        public DbSet<MergeItem> Items => Set<MergeItem>();

        public DbSet<MergeLink> Links => Set<MergeLink>();

        protected override void OnModelCreating(ModelBuilder model)
        {
            base.OnModelCreating(model);
            model.Entity<MergeItem>().ToTable("items");
            model.Entity<MergeLink>().ToTable("links");
        }
    }

    [DbContext(typeof(MergeDbContext))]
    [Migration("20261130000000_CreateMergeItems")]
    public sealed class CreateMergeItems : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema("correlation");
            migrationBuilder.CreateTable(name: "items", schema: "correlation", columns: t => new
            {
                Id = t.Column<Guid>(nullable: false), TenantId = t.Column<Guid>(nullable: false), Name = t.Column<string>(nullable: false),
            }, constraints: t => t.PrimaryKey("pk_items", x => x.Id));
        }

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("items", "correlation");
    }

    /// <summary>A module row with a foreign key to the core's incident: it can be saved only once the merged incident exists in the transaction.</summary>
    public sealed class MergeLink
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public Guid IncidentId { get; set; }
    }

    [DbContext(typeof(MergeDbContext))]
    [Migration("20261130000001_CreateMergeLinks")]
    public sealed class CreateMergeLinks : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // No foreign key here: a module's migration may not reference a core table. The test adds it with SQL after the start, as an adopted table already holds one.
            migrationBuilder.CreateTable(name: "links", schema: "correlation", columns: t => new
            {
                Id = t.Column<Guid>(nullable: false), TenantId = t.Column<Guid>(nullable: false), IncidentId = t.Column<Guid>(nullable: false),
            }, constraints: t => t.PrimaryKey("pk_links", x => x.Id));
        }

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("links", "correlation");
    }

    /// <summary>A module named <c>correlation</c>: a merge endpoint over <see cref="ICoreIncidents"/> that writes its own row in the same save.</summary>
    public sealed class CorrelationStub : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("correlation", "Correlation", "2.0.0", "[2.0.0,3.0.0)");

        public const string Type = "observability.correlation.merged";

        public void ConfigureServices(IModuleServicesBuilder module)
        {
            module.AddModuleData<MergeDbContext>();
            module.AddNotificationTypes(Juice.Observability.Tests.ModuleNotifications.NotifySampleModule.Declare(Type));
        }

        public void MapEndpoints(IModuleEndpointsBuilder endpoints)
        {
            // mode "bad-audit" makes the core's save fail (an audit target of 5,000 characters) after the module's row was saved: the merge, the row and the
            // notification must all go. mode "notify" queues a notification of the module's own type.
            endpoints.Tenant.MapPost("/merge/{alertId:guid}/{otherId:guid}", async (Guid tenantId, Guid alertId, Guid otherId, string? mode, HttpContext http, IModuleMutations mutations,
                [FromKeyedServices("correlation")] ICoreIncidents incidents, [FromKeyedServices("correlation")] IModuleNotifications notifications, MergeDbContext db, CancellationToken ct) =>
            {
                var mutation = mutations.Begin(http, tenantId, "correlation.accept", "correlation");
                if (await mutation.RequireAsync($"{alertId}:{otherId}", ct, CoreRoles.Operator, CoreRoles.Admin) is { } denied)
                {
                    return denied;
                }
                await mutation.BeginTransactionAsync(ct);
                var merge = await incidents.MergeAsync(alertId, otherId, "Merged by the test", ct);
                if (merge.Refused is not null)
                {
                    mutation.Audit(ModuleAuditOutcome.Failed, $"{alertId}:{otherId}", new Dictionary<string, string> { ["reason"] = merge.Refused });
                    await mutation.SaveAsync(ct);
                    return Results.Conflict(new { merge.Refused });
                }
                var id = Guid.CreateVersion7();
                db.Items.Add(new MergeItem { Id = id, TenantId = tenantId, Name = merge.IncidentId.ToString()! });
                if (mode is "link" or "link-bad-audit")
                {
                    // A row that references the incident by a foreign key: saved by the request's save before the core's rows, so the merge must already have flushed the incident.
                    db.Links.Add(new MergeLink { Id = Guid.CreateVersion7(), TenantId = tenantId, IncidentId = merge.IncidentId!.Value });
                }
                if (mode is "notify" or "bad-audit")
                {
                    notifications.Enqueue(new NotificationToSend(Type, $"merged:{id}") { Data = System.Text.Json.JsonSerializer.SerializeToElement(new { incident = merge.IncidentId }) });
                }
                mutation.Audit(ModuleAuditOutcome.Succeeded, mode is "bad-audit" or "link-bad-audit" ?new string('x', 5000) : $"{alertId}:{otherId}",
                    new Dictionary<string, string> { ["incident"] = merge.IncidentId.ToString()! });
                await mutation.SaveAsync(ct);
                return Results.Ok(new { merge.IncidentId });
            });
            // A module that asks the role and carries on whatever the answer: the core's own check of the caller must still hold.
            endpoints.Tenant.MapPost("/merge-ignoring-denial/{alertId:guid}/{otherId:guid}", async (Guid tenantId, Guid alertId, Guid otherId, HttpContext http, IModuleMutations mutations,
                [FromKeyedServices("correlation")] ICoreIncidents incidents, CancellationToken ct) =>
            {
                var mutation = mutations.Begin(http, tenantId, "correlation.accept", "correlation");
                _ = await mutation.RequireAsync($"{alertId}:{otherId}", ct, CoreRoles.Operator, CoreRoles.Admin);
                await mutation.BeginTransactionAsync(ct);
                var merge = await incidents.MergeAsync(alertId, otherId, "Merged despite the denial", ct);
                await mutation.SaveAsync(ct);
                return Results.Ok(new { merge.IncidentId });
            });
            // The merge outside a transaction of the module's: refused.
            endpoints.Tenant.MapPost("/merge-no-transaction/{alertId:guid}/{otherId:guid}", async (Guid tenantId, Guid alertId, Guid otherId, HttpContext http, IModuleMutations mutations,
                [FromKeyedServices("correlation")] ICoreIncidents incidents, CancellationToken ct) =>
            {
                mutations.Begin(http, tenantId, "correlation.accept", "correlation");
                return Results.Ok(await incidents.MergeAsync(alertId, otherId, null, ct));
            });
        }
    }

    /// <summary>A module named <c>agents</c> with the sweeper's worker, named as the module's <c>action-requests</c> worker.</summary>
    public sealed class AgentsWorkerStub : IObservabilityModule
    {
        public const string Worker = "agents-action-requests";

        public ModuleInfo Info { get; } = new("agents", "Agents", "2.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddLeasedWorker<Juice.Observability.Tests.Workers.ProbeWorker>(Worker);
    }

    /// <summary>A module named <c>capacity</c>: a telemetry scope for a service.</summary>
    public sealed class CapacityStub : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("capacity", "Capacity", "2.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module)
        {
        }
    }

    /// <summary>A module named <c>escalation</c>: a selector, the chat channels and chat templates for the alert types.</summary>
    public sealed class EscalationStub : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("escalation", "Escalation", "2.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module)
        {
            module.AddEscalationSelector<FixedSelector>();
            module.AddMovedChannels(services =>
            {
                services.AddSingleton(new ChannelDefinition("slack", AddressKind.None, default, ContentShape.Body, false, false));
                services.AddSingleton<INotificationProvider>(new ChatStub("slack"));
            }, "slack");
            module.AddAlertChannelTemplates("slack", new Dictionary<string, string> { [ObservabilityTypes.AlertFiring] = "Title: {{ data.alert.rule }}\nfiring" });
        }
    }

    /// <summary>The key the escalation module's selector gives: the one a test puts in the pipeline, or not.</summary>
    public sealed class FixedSelector : IAlertEscalationSelector
    {
        public static volatile string? Key = "on-call";

        public Task<string?> SelectAsync(AlertEscalationContext alert, CancellationToken ct) => Task.FromResult(Key);
    }

    public class ChatStub(string channel) : INotificationProvider
    {
        public string Channel => channel;
        public string Kind => "chat";
        public bool Idempotent => true;
        public bool RequiresSecret => false;
        public string? CheckSettings(string settingsJson) => null;
        public Task<SendResult> SendAsync(RenderedDelivery delivery, IntegrationContext integration, CancellationToken cancellationToken)
            => Task.FromResult(new SendResult(AttemptOutcome.Delivered, null, "x", null, null));
    }

    public sealed class TeamsStub() : ChatStub("teams");
}
