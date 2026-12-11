using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Juice.EF;
using Juice.Messaging.Outbox;
using Juice.Messaging.Outbox.EF;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Npgsql;

namespace Juice.Observability.Data
{
    /// <summary>
    /// The platform's PostgreSQL database. Every tenant-owned table carries <c>tenant_id</c>, and every natural-key
    /// uniqueness constraint includes it, so records of two tenants never merge (requirements §6).
    /// </summary>
    /// <remarks>
    /// The mediator's unit of work (Juice <see cref="UnitOfWork"/>) and the outbox's store (<see cref="IOutboxContext"/>): a command's changes, the domain
    /// events they raise and the integration events those publish are saved in one transaction by the TransactionBehavior, never by the command.
    /// </remarks>
    public sealed class PlatformDbContext(DbContextOptions<PlatformDbContext> options) : UnitOfWork(options), IOutboxContext
    {
        private static readonly Meter Meter = new(WorkerPulse.MeterName);

        /// <summary>
        /// <c>juice.security.refusals{kind,reason}</c> (ZT-1 G5, W-72): every audit record with the outcome Denied, counted once saved, by its operation
        /// (<c>kind</c>) and its <c>reason</c>. Both are the platform's and its modules' fixed names, never a caller's value.
        /// </summary>
        private static readonly Counter<long> Refusals = Meter.CreateCounter<long>("juice.security.refusals", "{refusal}",
            "Refused requests (audit records with the outcome Denied), by operation and reason");

        public override int SaveChanges(bool acceptAllChangesOnSuccess)
        {
            var denied = Denied();
            var saved = base.SaveChanges(acceptAllChangesOnSuccess);
            Count(denied);
            return saved;
        }

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            var denied = Denied();
            var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            Count(denied);
            return saved;
        }

        private List<AuditRecord> Denied() => [.. ChangeTracker.Entries<AuditRecord>()
            .Where(e => e.State == EntityState.Added && e.Entity.Outcome == AuditOutcome.Denied).Select(e => e.Entity)];

        private static void Count(List<AuditRecord> denied)
        {
            foreach (var audit in denied)
            {
                CountRefusal(audit.Operation, audit.Metadata.GetValueOrDefault("reason", "none"));
            }
        }

        /// <summary>Refusals counted without a record: one whose record was left out as a repeat (the API's security events), or those the Collector counted (the sampler).</summary>
        internal static void CountRefusal(string kind, string reason, long count = 1)
            => Refusals.Add(count, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("reason", reason));

        public DbSet<OutboxEvent> Outbox => Set<OutboxEvent>();
        public DbSet<OutboxDelivery> OutboxDeliveries => Set<OutboxDelivery>();
        public DbSet<PlatformTenant> Tenants => Set<PlatformTenant>();
        public DbSet<Application> Applications => Set<Application>();
        public DbSet<DeploymentEnvironment> Environments => Set<DeploymentEnvironment>();
        public DbSet<Service> Services => Set<Service>();
        public DbSet<ServiceEnvironment> ServiceEnvironments => Set<ServiceEnvironment>();
        public DbSet<ServiceInstance> Instances => Set<ServiceInstance>();
        public DbSet<Resource> Resources => Set<Resource>();
        public DbSet<Dependency> Dependencies => Set<Dependency>();
        public DbSet<AuditRecord> AuditRecords => Set<AuditRecord>();
        public DbSet<ReconciliationCheckpoint> Checkpoints => Set<ReconciliationCheckpoint>();
        public DbSet<HealthSnapshot> HealthSnapshots => Set<HealthSnapshot>();
        public DbSet<HealthTransition> HealthTransitions => Set<HealthTransition>();
        public DbSet<Rule> Rules => Set<Rule>();
        public DbSet<Alert> Alerts => Set<Alert>();
        public DbSet<AlertTransition> AlertTransitions => Set<AlertTransition>();
        public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
        public DbSet<WorkerHeartbeat> WorkerHeartbeats => Set<WorkerHeartbeat>();
        public DbSet<ChangeEvent> ChangeEvents => Set<ChangeEvent>();
        public DbSet<Silence> Silences => Set<Silence>();
        public DbSet<NotificationHold> NotificationHolds => Set<NotificationHold>();
        public DbSet<AlertHold> AlertHolds => Set<AlertHold>();
        public DbSet<NotificationParkedCall> NotificationParkedCalls => Set<NotificationParkedCall>();
        public DbSet<Incident> Incidents => Set<Incident>();
        public DbSet<IncidentAlert> IncidentAlerts => Set<IncidentAlert>();
        public DbSet<IncidentEvent> IncidentEvents => Set<IncidentEvent>();
        public DbSet<AssessmentRecord> Assessments => Set<AssessmentRecord>();
        public DbSet<RuleBaselineCursor> RuleBaselineCursors => Set<RuleBaselineCursor>();
        public DbSet<RuleBaselineSample> RuleBaselineSamples => Set<RuleBaselineSample>();
        public DbSet<RuleBaseline> RuleBaselines => Set<RuleBaseline>();
        public DbSet<TelemetrySource> TelemetrySources => Set<TelemetrySource>();
        public DbSet<SourceToken> SourceTokens => Set<SourceToken>();

        /// <summary>Applies the snake_case naming used by every table. Call it when configuring the context.</summary>
        public static void Configure(DbContextOptionsBuilder options, string connectionString)
            => options.UseNpgsql(WithoutGssProbe(connectionString), npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                .UseSnakeCaseNamingConvention();

        /// <summary>
        /// The platform database's connection string (<c>ConnectionStrings:Platform</c>), without the GSS probe. Read it here, never from configuration:
        /// the embedded Notifications took it raw and crashed the host at start-up the same way (#453).
        /// </summary>
        public static string ConnectionStringOf(IConfiguration configuration)
            => WithoutGssProbe(configuration.GetConnectionString("Platform") ?? throw new InvalidOperationException("ConnectionStrings:Platform is required"));

        /// <summary>
        /// GSS encryption off unless the connection string sets it. Npgsql's default (<c>Prefer</c>) asks the native GSSAPI library for a Kerberos
        /// context on every new physical connection. The process crashed inside that call (SIGSEGV in <c>InitSecContext</c>, with a second thread in
        /// the same call; the core dump of the workers ceiling at 4×, docs/scale-tests.md), in a burst opening many connections together. The platform doesn't
        /// use Kerberos; a deployment that does sets <c>GSS Encryption Mode</c> itself. Kerberos authentication, if the server asks, is unaffected.
        /// </summary>
        public static string WithoutGssProbe(string connectionString)
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            var given = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connectionString };
            if (!given.Keys.Cast<string>().Any(k => k.Replace(" ", "").Equals("GssEncryptionMode", StringComparison.OrdinalIgnoreCase)))
            {
                builder.GssEncryptionMode = GssEncryptionMode.Disable;
            }
            return builder.ConnectionString;
        }

        protected override void OnModelCreating(ModelBuilder model)
        {
            // The framework's outbox tables, in this database so they commit with the change that wrote them. It names the tables and writes its
            // partial-index filters for SQL Server ("[State] = 0"); here they follow this database: PostgreSQL, snake_case.
            this.ConfigureOutbox(model);
            model.Entity<OutboxEvent>().ToTable("outbox_events");
            model.Entity<OutboxDelivery>(e =>
            {
                e.ToTable("outbox_deliveries");
                foreach (var index in e.Metadata.GetIndexes())
                {
                    if (index.GetFilter() is { } filter)
                    {
                        index.SetFilter(Regex.Replace(filter, @"\[(\w+)\]", m => Regex.Replace(m.Groups[1].Value, "(?<!^)([A-Z])", "_$1").ToLowerInvariant()));
                    }
                }
            });

            model.Entity<PlatformTenant>(e =>
            {
                e.ToTable("platform_tenants");
                e.Property(x => x.Key).HasMaxLength(63);
                e.Property(x => x.DisplayName).HasMaxLength(200);
                e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
                e.HasIndex(x => x.Key).IsUnique();
            });

            model.Entity<Application>(e =>
            {
                e.ToTable("applications");
                Tenant(e);
                e.Property(x => x.Key).HasMaxLength(256);
                e.Property(x => x.DisplayName).HasMaxLength(256);
                e.HasIndex(x => new { x.TenantId, x.Key }).IsUnique();
            });

            model.Entity<DeploymentEnvironment>(e =>
            {
                e.ToTable("environments");
                Tenant(e);
                e.Property(x => x.Key).HasMaxLength(256);
                e.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
                e.HasIndex(x => new { x.TenantId, x.Key }).IsUnique();
            });

            model.Entity<Service>(e =>
            {
                e.ToTable("services");
                Tenant(e);
                e.Property(x => x.Namespace).HasMaxLength(256);
                e.Property(x => x.Name).HasMaxLength(256);
                e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20).HasDefaultValue(ServiceKind.Backend);
                e.HasIndex(x => new { x.TenantId, x.Namespace, x.Name }).IsUnique();
                e.HasOne<Application>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.SetNull);
            });

            model.Entity<ServiceEnvironment>(e =>
            {
                e.ToTable("service_environments");
                e.HasKey(x => new { x.TenantId, x.ServiceId, x.EnvironmentId });
                Tenant(e);
                e.HasOne<Service>().WithMany().HasForeignKey(x => x.ServiceId).OnDelete(DeleteBehavior.Cascade);
                e.HasOne<DeploymentEnvironment>().WithMany().HasForeignKey(x => x.EnvironmentId).OnDelete(DeleteBehavior.Restrict);
            });

            model.Entity<ServiceInstance>(e =>
            {
                e.ToTable("service_instances");
                Tenant(e);
                e.Property(x => x.InstanceKey).HasMaxLength(256);
                e.Property(x => x.KeySource).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.ServiceVersion).HasMaxLength(256);
                e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
                e.HasIndex(x => new { x.TenantId, x.ServiceId, x.EnvironmentId, x.InstanceKey }).IsUnique();
                e.HasIndex(x => new { x.TenantId, x.State, x.LastSeen });
                e.HasOne<Service>().WithMany().HasForeignKey(x => x.ServiceId).OnDelete(DeleteBehavior.Cascade);
                e.HasOne<DeploymentEnvironment>().WithMany().HasForeignKey(x => x.EnvironmentId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Resource>().WithMany().HasForeignKey(x => x.HostResourceId).OnDelete(DeleteBehavior.SetNull);
                e.HasOne<ServiceInstance>().WithMany().HasForeignKey(x => x.ProcessInstanceId).OnDelete(DeleteBehavior.SetNull);
            });

            model.Entity<Resource>(e =>
            {
                e.ToTable("resources");
                Tenant(e);
                e.Property(x => x.Type).HasConversion<string>().HasMaxLength(40);
                e.Property(x => x.Key).HasMaxLength(1024);
                e.Property(x => x.DisplayName).HasMaxLength(256);
                Json(e.Property(x => x.Attributes));
                e.HasIndex(x => new { x.TenantId, x.Type, x.Key }).IsUnique();
            });

            model.Entity<Dependency>(e =>
            {
                e.ToTable("dependencies", t => t.HasCheckConstraint("ck_dependencies_one_target",
                    "(target_service_id IS NULL) <> (target_resource_id IS NULL)"));
                Tenant(e);
                e.Property(x => x.Relation).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.Confidence).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.EvidenceSource).HasMaxLength(40);
                e.HasIndex(x => new { x.TenantId, x.EnvironmentId, x.SourceServiceId, x.Relation, x.TargetServiceId, x.TargetResourceId })
                    .IsUnique().AreNullsDistinct(false);
                e.HasOne<Service>().WithMany().HasForeignKey(x => x.SourceServiceId).OnDelete(DeleteBehavior.Cascade);
                e.HasOne<Service>().WithMany().HasForeignKey(x => x.TargetServiceId).OnDelete(DeleteBehavior.Cascade);
                e.HasOne<Resource>().WithMany().HasForeignKey(x => x.TargetResourceId).OnDelete(DeleteBehavior.Cascade);
                e.HasOne<DeploymentEnvironment>().WithMany().HasForeignKey(x => x.EnvironmentId).OnDelete(DeleteBehavior.Restrict);
            });

            model.Entity<AuditRecord>(e =>
            {
                e.ToTable("audit_records");
                Tenant(e);
                e.Property(x => x.Actor).HasMaxLength(256);
                e.Property(x => x.Operation).HasMaxLength(100);
                e.Property(x => x.TargetType).HasMaxLength(100);
                e.Property(x => x.TargetId).HasMaxLength(256);
                e.Property(x => x.Outcome).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.CorrelationId).HasMaxLength(128);
                Json(e.Property(x => x.Metadata));
                e.HasIndex(x => new { x.TenantId, x.OccurredAt });
            });

            model.Entity<ReconciliationCheckpoint>(e =>
            {
                e.ToTable("reconciliation_checkpoints");
                e.HasKey(x => new { x.TenantId, x.Source });
                e.Property(x => x.Source).HasMaxLength(100);
                e.HasOne<PlatformTenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            });

            ConfigureAlerts(model);
            ConfigureHeartbeats(model);
            ConfigureChanges(model);
            ConfigureNotifications(model);
            ConfigureIncidents(model);
            ConfigureAssessments(model);
            ConfigureSources(model);

            model.Entity<HealthSnapshot>(e =>
            {
                e.ToTable("health_snapshots");
                Tenant(e);
                e.Property(x => x.SubjectType).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.PolicyVersion).HasMaxLength(64);
                e.HasIndex(x => new { x.TenantId, x.SubjectType, x.SubjectId, x.EnvironmentId }).IsUnique().AreNullsDistinct(false);
                e.HasIndex(x => new { x.TenantId, x.State });
                e.HasOne<DeploymentEnvironment>().WithMany().HasForeignKey(x => x.EnvironmentId).OnDelete(DeleteBehavior.Cascade);
            });

            model.Entity<HealthTransition>(e =>
            {
                e.ToTable("health_transitions");
                Tenant(e);
                e.Property(x => x.SubjectType).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.FromState).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.ToState).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.PolicyVersion).HasMaxLength(64);
                e.HasIndex(x => new { x.TenantId, x.SubjectType, x.SubjectId, x.EnvironmentId, x.EvidenceTo, x.PolicyVersion })
                    .IsUnique().AreNullsDistinct(false);
                e.HasIndex(x => new { x.TenantId, x.SubjectId, x.EvaluatedAt });
                e.HasOne<DeploymentEnvironment>().WithMany().HasForeignKey(x => x.EnvironmentId).OnDelete(DeleteBehavior.Cascade);
            });
        }

        private static void ConfigureNotifications(ModelBuilder model)
        {
            model.Entity<Silence>(e =>
            {
                e.ToTable("silences");
                Tenant(e);
                e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.Comment).HasMaxLength(500);
                e.Property(x => x.Service).HasMaxLength(256);
                e.Property(x => x.Environment).HasMaxLength(256);
                e.Property(x => x.Host).HasMaxLength(256);
                e.Property(x => x.MaximumSeverity).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.CreatedBy).HasMaxLength(256);
                e.Property(x => x.CancelledBy).HasMaxLength(256);
                e.Property(x => x.SubjectKeys).HasColumnType("text[]").HasDefaultValueSql("'{}'");
                e.HasIndex(x => new { x.TenantId, x.EndsAt });
            });

            // The notification pipeline's adapter (phase 5, M45): what a silence held, and the alerts whose correlation it holds.
            model.Entity<NotificationHold>(e =>
            {
                e.ToTable("notification_holds");
                Tenant(e);
                e.Property(x => x.Event).HasMaxLength(40);
                e.Property(x => x.LastError).HasMaxLength(1000);
                e.Property(x => x.Request).HasColumnType("jsonb");
                e.Property(x => x.Reason).HasMaxLength(30);
                e.Property(x => x.Pipeline).HasMaxLength(10);
                e.Property(x => x.Outcome).HasMaxLength(20);
                e.HasIndex(x => new { x.TenantId, x.TransitionId }).IsUnique();
                e.HasIndex(x => new { x.TenantId, x.SilenceId }).HasFilter("decided_at IS NULL").HasDatabaseName("ix_notification_holds_undecided");
                // Named, so it is a second index beside the filtered one on the same columns.
                e.HasIndex(x => new { x.TenantId, x.SilenceId }, "ix_notification_holds_silence").HasDatabaseName("ix_notification_holds_silence");
                e.HasIndex(x => x.DecidedAt).HasFilter("decided_at IS NOT NULL").HasDatabaseName("ix_notification_holds_decided");
                e.HasOne<Alert>().WithMany().HasForeignKey(x => x.AlertId).OnDelete(DeleteBehavior.Cascade);
            });

            model.Entity<AlertHold>(e =>
            {
                e.ToTable("alert_holds");
                e.HasKey(x => new { x.TenantId, x.AlertId });
                Tenant(e);
                e.HasIndex(x => new { x.TenantId, x.SilenceId }).HasDatabaseName("ix_alert_holds_silence");
                e.HasOne<Alert>().WithMany().HasForeignKey(x => x.AlertId).OnDelete(DeleteBehavior.Cascade);
            });

            model.Entity<NotificationParkedCall>(e =>
            {
                e.ToTable("notification_parked_calls");
                Tenant(e);
                e.Property(x => x.LastError).HasMaxLength(1000);
                e.Property(x => x.Kind).HasMaxLength(20);
                e.Property(x => x.CorrelationKey).HasMaxLength(200);
                e.Property(x => x.Pipeline).HasMaxLength(10);
                e.Property(x => x.By).HasMaxLength(256);
                e.Property(x => x.Request).HasColumnType("jsonb");
                e.HasIndex(x => x.Id).HasFilter("replayed_at IS NULL").HasDatabaseName("ix_notification_parked_calls_pending");
                e.HasIndex(x => x.ReplayedAt).HasFilter("replayed_at IS NOT NULL").HasDatabaseName("ix_notification_parked_calls_replayed");
            });
        }

        private static void ConfigureIncidents(ModelBuilder model)
        {
            model.Entity<Incident>(e =>
            {
                e.ToTable("incidents");
                Tenant(e);
                e.Property(x => x.Title).HasMaxLength(200);
                e.Property(x => x.Severity).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.CreatedBy).HasMaxLength(256);
                e.Property(x => x.AssigneeSubject).HasMaxLength(256);
                e.Property(x => x.AssigneeName).HasMaxLength(200);
                e.HasIndex(x => new { x.TenantId, x.State });
                e.HasIndex(x => new { x.TenantId, x.AssigneeSubject }).HasFilter("state <> 'Resolved'").HasDatabaseName("ix_incidents_assignee_open");
                e.HasIndex(x => new { x.TenantId, x.ResolvedAt }).HasFilter("state = 'Resolved'").HasDatabaseName("ix_incidents_resolved");
            });

            model.Entity<IncidentAlert>(e =>
            {
                e.ToTable("incident_alerts");
                e.HasKey(x => new { x.IncidentId, x.AlertId });
                e.Property(x => x.AddedBy).HasMaxLength(256);
                e.HasIndex(x => x.AlertId);
                Tenant(e);
                e.HasOne<Incident>().WithMany().HasForeignKey(x => x.IncidentId).OnDelete(DeleteBehavior.Cascade);
                e.HasOne<Alert>().WithMany().HasForeignKey(x => x.AlertId).OnDelete(DeleteBehavior.Restrict);
            });

            model.Entity<IncidentEvent>(e =>
            {
                e.ToTable("incident_events");
                Tenant(e);
                e.Property(x => x.Actor).HasMaxLength(256);
                e.Property(x => x.Type).HasMaxLength(40);
                e.Property(x => x.FromState).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.ToState).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.Text).HasMaxLength(2000);
                e.Property(x => x.AssigneeSubject).HasMaxLength(256);
                e.HasIndex(x => new { x.IncidentId, x.At });
                e.HasIndex(x => x.At).HasFilter("noticed_at IS NULL AND type IN ('created','state','assigned')").HasDatabaseName("ix_incident_events_unnoticed");
                e.HasOne<Incident>().WithMany().HasForeignKey(x => x.IncidentId).OnDelete(DeleteBehavior.Cascade);
            });
        }

        private static void ConfigureSources(ModelBuilder model)
        {
            model.Entity<TelemetrySource>(e =>
            {
                e.ToTable("telemetry_sources");
                Tenant(e);
                e.Property(x => x.Name).HasMaxLength(100);
                e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20).HasDefaultValue(TelemetrySourceKind.Otlp);
                e.Property(x => x.CreatedBy).HasMaxLength(256);
                e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
            });
            model.Entity<SourceToken>(e =>
            {
                e.ToTable("source_tokens");
                Tenant(e);
                e.Property(x => x.Hash).HasMaxLength(64);
                e.Property(x => x.Last4).HasMaxLength(4);
                e.Property(x => x.CreatedBy).HasMaxLength(256);
                e.Property(x => x.RevokedBy).HasMaxLength(256);
                e.HasIndex(x => x.Hash).IsUnique();
                e.HasIndex(x => new { x.TenantId, x.SourceId });
                e.HasOne<TelemetrySource>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Restrict);
            });
        }

        private static void ConfigureAssessments(ModelBuilder model)
        {
            model.Entity<AssessmentRecord>(e =>
            {
                e.ToTable("assessments");
                Tenant(e);
                e.Property(x => x.Key).HasMaxLength(128);
                e.Property(x => x.Producer).HasMaxLength(64);
                e.Property(x => x.ProducerKind).HasMaxLength(16);
                e.Property(x => x.ProducerVersion).HasMaxLength(64);
                e.Property(x => x.Target).HasConversion<string>().HasMaxLength(16);
                e.Property(x => x.Finding).HasMaxLength(512);
                e.Property(x => x.Impact).HasMaxLength(512);
                e.Property(x => x.ConfidenceLevel).HasMaxLength(8);
                e.Property(x => x.ConfidenceBasis).HasMaxLength(512);
                e.Property(x => x.Claims).HasColumnType("jsonb");
                e.Property(x => x.Actions).HasColumnType("jsonb");
                e.Property(x => x.Verification).HasColumnType("jsonb");
                e.Property(x => x.Confirmed).HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb");
                e.Property(x => x.Version).HasDefaultValue(1);
                e.HasIndex(x => new { x.TenantId, x.Producer, x.Key }).IsUnique();
                e.HasIndex(x => new { x.TenantId, x.Target, x.SubjectId, x.At }).IsDescending(false, false, false, true);
            });
        }

        private static void ConfigureChanges(ModelBuilder model)
        {
            model.Entity<ChangeEvent>(e =>
            {
                e.ToTable("change_events");
                Tenant(e);
                e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.Source).HasMaxLength(128);
                e.Property(x => x.Actor).HasMaxLength(200);
                e.Property(x => x.Summary).HasMaxLength(500);
                e.Property(x => x.Environment).HasMaxLength(128);
                e.Property(x => x.FromVersion).HasMaxLength(128);
                e.Property(x => x.ToVersion).HasMaxLength(128);
                e.Property(x => x.ExternalKey).HasMaxLength(256);
                Json(e.Property(x => x.Attributes));
                e.HasOne<Service>().WithMany().HasForeignKey(x => x.ServiceId).OnDelete(DeleteBehavior.SetNull);
                e.HasOne<Resource>().WithMany().HasForeignKey(x => x.ResourceId).OnDelete(DeleteBehavior.SetNull);
                e.HasIndex(x => new { x.TenantId, x.OccurredAt });
                e.HasIndex(x => new { x.TenantId, x.ServiceId, x.OccurredAt });
                e.HasIndex(x => new { x.TenantId, x.Source, x.ExternalKey }).IsUnique().HasFilter("external_key IS NOT NULL");
            });
        }

        private static void ConfigureHeartbeats(ModelBuilder model)
        {
            model.Entity<WorkerHeartbeat>(e =>
            {
                e.ToTable("worker_heartbeats");
                e.HasKey(x => new { x.Worker, x.Replica });
                e.Property(x => x.Worker).HasMaxLength(63);
                e.Property(x => x.Replica).HasMaxLength(253);
                e.Property(x => x.Version).HasMaxLength(63);
                e.Property(x => x.LastOutcome).HasMaxLength(20);
                e.HasIndex(x => x.SeenAt);
            });
        }

        private static void ConfigureAlerts(ModelBuilder model)
        {
            model.Entity<Rule>(e =>
            {
                e.ToTable("rules");
                Tenant(e);
                e.Property(x => x.Key).HasMaxLength(63);
                e.Property(x => x.Name).HasMaxLength(200);
                e.Property(x => x.Template).HasConversion<string>().HasMaxLength(40);
                e.Property(x => x.Severity).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.Definition).HasColumnType("jsonb");
                e.Property(x => x.DefinitionHash).HasMaxLength(64);
                e.Property(x => x.ManagedBy).HasMaxLength(20).HasDefaultValue(ManagedBy.Configuration);
                e.HasIndex(x => new { x.TenantId, x.Key }).IsUnique();
            });

            model.Entity<Alert>(e =>
            {
                e.ToTable("alerts");
                Tenant(e);
                e.Ignore(x => x.DomainEvents);
                e.Property(x => x.DedupKey).HasMaxLength(600);
                e.Property(x => x.SubjectKey).HasMaxLength(512);
                e.Property(x => x.SubjectType).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.Severity).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.AcknowledgedBy).HasMaxLength(256);
                e.Property(x => x.AcknowledgeComment).HasMaxLength(1000);
                Json(e.Property(x => x.Evidence));
                // Deduplication: one open alert per rule and subject.
                e.HasIndex(x => new { x.TenantId, x.DedupKey }).IsUnique().HasFilter("state <> 'Resolved'")
                    .HasDatabaseName("ux_alerts_open_dedup_key");
                e.HasIndex(x => new { x.TenantId, x.State });
                e.HasIndex(x => new { x.TenantId, x.DedupKey, x.ResolvedAt });
                // A rule's recent alerts (its false-positive rate).
                e.HasIndex(x => new { x.TenantId, x.RuleId, x.FiredAt });
                e.HasOne<Rule>().WithMany().HasForeignKey(x => x.RuleId).OnDelete(DeleteBehavior.Restrict);
            });

            model.Entity<AlertTransition>(e =>
            {
                e.ToTable("alert_transitions");
                Tenant(e);
                e.Property(x => x.FromState).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.ToState).HasConversion<string>().HasMaxLength(20);
                e.Property(x => x.Reason).HasMaxLength(200);
                e.Property(x => x.NotificationsPlannedAt).IsConcurrencyToken();
                e.HasIndex(x => new { x.AlertId, x.At });
                // The transitions planned in a window (the oldest not yet planned, the planning rate).
                e.HasIndex(x => x.NotificationsPlannedAt).HasDatabaseName("ix_alert_transitions_notifications_planned_at");
                e.HasOne<Alert>().WithMany().HasForeignKey(x => x.AlertId).OnDelete(DeleteBehavior.Cascade);
            });

            // Baseline rules (W-53): only the baselines worker writes and removes these rows, since rules are never deleted.
            model.Entity<RuleBaselineCursor>(e =>
            {
                e.ToTable("rule_baseline_cursors");
                e.HasKey(x => new { x.TenantId, x.RuleId });
                Tenant(e);
                e.Property(x => x.SourceHash).HasMaxLength(64);
                e.HasOne<Rule>().WithMany().HasForeignKey(x => x.RuleId).OnDelete(DeleteBehavior.Restrict);
            });

            model.Entity<RuleBaselineSample>(e =>
            {
                e.ToTable("rule_baseline_samples");
                e.HasKey(x => new { x.TenantId, x.RuleId, x.SubjectKey, x.Day });
                Tenant(e);
                e.Property(x => x.SubjectKey).HasMaxLength(512);
                e.HasOne<Rule>().WithMany().HasForeignKey(x => x.RuleId).OnDelete(DeleteBehavior.Restrict);
            });

            model.Entity<RuleBaseline>(e =>
            {
                e.ToTable("rule_baselines");
                e.HasKey(x => new { x.TenantId, x.RuleId, x.SubjectKey, x.Bucket });
                Tenant(e);
                e.Property(x => x.SubjectKey).HasMaxLength(512);
                e.HasOne<Rule>().WithMany().HasForeignKey(x => x.RuleId).OnDelete(DeleteBehavior.Restrict);
            });

            model.Entity<IdempotencyRecord>(e =>
            {
                e.ToTable("idempotency_records");
                e.HasKey(x => new { x.TenantId, x.Key, x.Operation });
                e.Property(x => x.Key).HasMaxLength(128);
                e.Property(x => x.Operation).HasMaxLength(200);
                e.Property(x => x.RequestHash).HasMaxLength(64);
                // text, not jsonb: a replay returns the first response byte for byte
                e.Property(x => x.ResponseBody).HasColumnType("text");
                e.HasIndex(x => x.CreatedAt);
                e.HasOne<PlatformTenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            });
        }

        private static void Tenant<T>(EntityTypeBuilder<T> e) where T : class
            => e.HasOne<PlatformTenant>().WithMany().HasForeignKey("TenantId").OnDelete(DeleteBehavior.Restrict);

        private static readonly JsonSerializerOptions JsonOptions = new();

        private static void Json(PropertyBuilder<Dictionary<string, string>> property)
            => property.HasColumnType("jsonb").HasConversion(new ValueConverter<Dictionary<string, string>, string>(
                    v => JsonSerializer.Serialize(v, JsonOptions),
                    v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, JsonOptions) ?? new()),
                new ValueComparer<Dictionary<string, string>>(
                    (a, b) => a!.Count == b!.Count && !a.Except(b).Any(),
                    v => v.Aggregate(0, (h, kv) => HashCode.Combine(h, kv.Key, kv.Value)),
                    v => new Dictionary<string, string>(v)));
    }
}
