using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Rum
{
    /// <summary>
    /// A browser application's RUM registration: one per service and environment, keyed by its <c>Browser</c> telemetry source. Never deleted
    /// (<see cref="DisabledAt"/> turns it off), so its rows in ClickHouse keep a source.
    /// </summary>
    internal sealed class RumRegistration
    {
        public Guid SourceId { get; init; }
        public Guid TenantId { get; init; }
        public Guid ServiceId { get; init; }
        public required string Environment { get; init; }
        /// <summary><c>internal</c> or <c>public</c>.</summary>
        public required string Profile { get; set; }
        public List<string> AllowedOrigins { get; set; } = [];
        public List<string> PropagationOrigins { get; set; } = [];
        public List<string> QueryAllowlist { get; set; } = [];
        public float SampleRate { get; set; }
        public short RetentionDays { get; set; }
        public int RatePerKeyPerSecond { get; set; }
        public int RatePerClientPerMinute { get; set; }
        public DateTimeOffset? DisabledAt { get; set; }
        public required string CreatedBy { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset UpdatedAt { get; set; }
        public int Version { get; set; }
    }

    /// <summary>A browser app key (<c>jrk_</c> + 32 hex): a public identifier, stored as is.</summary>
    internal sealed class RumAppKeyRow
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();
        public Guid TenantId { get; init; }
        public Guid SourceId { get; init; }
        public required string Key { get; init; }
        public required string CreatedBy { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? RevokedAt { get; set; }
        public string? RevokedBy { get; set; }
    }

    /// <summary>A route template seen for a registration: the catalog the rollups are bounded by.</summary>
    internal sealed class RumRouteTemplate
    {
        public Guid TenantId { get; init; }
        public Guid SourceId { get; init; }
        public required string Template { get; init; }
        public DateTimeOffset FirstSeen { get; set; }
        public DateTimeOffset LastSeen { get; set; }
    }

    /// <summary>
    /// The <c>rum</c> module's tables (schema <c>rum</c>). <see cref="RumRegistration.SourceId"/> and <see cref="RumRegistration.ServiceId"/> name core rows
    /// without a foreign key: the module migration guard refuses keys to the core's tables, so the registrations API checks them.
    /// </summary>
    internal sealed class RumDbContext(DbContextOptions<RumDbContext> options) : ModuleDbContext(options)
    {
        public override string Module => RumModule.Name;

        public DbSet<RumRegistration> Registrations => Set<RumRegistration>();

        public DbSet<RumAppKeyRow> AppKeys => Set<RumAppKeyRow>();

        public DbSet<RumRouteTemplate> RouteTemplates => Set<RumRouteTemplate>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseSnakeCaseNamingConvention();

        protected override void OnModelCreating(ModelBuilder model)
        {
            base.OnModelCreating(model);
            model.Entity<RumRegistration>(e =>
            {
                e.ToTable("registrations", t =>
                {
                    t.HasCheckConstraint("ck_registrations_profile", "profile IN ('internal', 'public')");
                    t.HasCheckConstraint("ck_registrations_sample_rate", "sample_rate BETWEEN 0 AND 1");
                    t.HasCheckConstraint("ck_registrations_retention_days", "retention_days BETWEEN 1 AND 90");
                });
                e.HasKey(r => r.SourceId);
                e.Property(r => r.Environment).HasMaxLength(64);
                e.Property(r => r.Profile).HasMaxLength(16);
                e.Property(r => r.RatePerKeyPerSecond).HasColumnName("rate_per_key_per_s");
                e.Property(r => r.CreatedBy).HasMaxLength(256);
                e.HasIndex(r => new { r.TenantId, r.ServiceId, r.Environment }).IsUnique();
            });
            model.Entity<RumAppKeyRow>(e =>
            {
                e.ToTable("app_keys");
                e.HasKey(k => k.Id);
                e.Property(k => k.Key).HasMaxLength(36);
                e.Property(k => k.CreatedBy).HasMaxLength(256);
                e.Property(k => k.RevokedBy).HasMaxLength(256);
                e.HasIndex(k => k.Key).IsUnique();
                e.HasIndex(k => new { k.TenantId, k.SourceId });
                e.HasOne<RumRegistration>().WithMany().HasForeignKey(k => k.SourceId).OnDelete(DeleteBehavior.Restrict);
            });
            model.Entity<RumRouteTemplate>(e =>
            {
                e.ToTable("route_templates");
                e.HasKey(r => new { r.SourceId, r.Template });
                e.Property(r => r.Template).HasMaxLength(256);
            });
        }
    }
}
