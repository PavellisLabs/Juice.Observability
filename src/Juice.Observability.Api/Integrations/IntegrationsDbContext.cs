using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>The <c>integrations</c> module's tables (schema <c>integrations</c>, history <c>integrations.__ef_migrations_history</c>), snake_case by name.</summary>
    internal sealed class IntegrationsDbContext(DbContextOptions<IntegrationsDbContext> options) : ModuleDbContext(options)
    {
        public override string Module => "integrations";

        public DbSet<IntegrationInstance> Instances => Set<IntegrationInstance>();

        public DbSet<IntegrationCheckpointRow> Checkpoints => Set<IntegrationCheckpointRow>();

        public DbSet<ExternalRef> ExternalRefs => Set<ExternalRef>();

        public DbSet<EntityMapping> Mappings => Set<EntityMapping>();

        public DbSet<RelationshipEvidence> Relationships => Set<RelationshipEvidence>();

        protected override void OnModelCreating(ModelBuilder model)
        {
            base.OnModelCreating(model);
            model.Entity<IntegrationInstance>(e =>
            {
                e.ToTable("integration_instances");
                e.HasKey(i => i.Id);
                e.Property(i => i.PluginKey).HasMaxLength(64);
                e.Property(i => i.Name).HasMaxLength(64);
                // Case-insensitive uniqueness the database itself keeps: a stored generated column and a unique index over it.
                e.Property(i => i.NameKey).HasMaxLength(64).HasComputedColumnSql("lower(name)", stored: true);
                e.Property(i => i.Config).HasColumnType("jsonb");
                e.Property(i => i.SecretRefs).HasColumnType("jsonb");
                e.Property(i => i.Scope).HasColumnType("jsonb");
                e.Property(i => i.Destinations).HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb");
                e.Property(i => i.LastValidation).HasColumnType("jsonb");
                e.Property(i => i.State).HasConversion<string>().HasMaxLength(20);
                e.Property(i => i.StateReason).HasMaxLength(500);
                e.Property(i => i.ValidatedHash).HasMaxLength(64);
                e.Property(i => i.LastOutcome).HasMaxLength(20);
                e.Property(i => i.LastFailure).HasMaxLength(20);
                e.Property(i => i.LastFailureDetail).HasMaxLength(500);
                e.Property(i => i.RowVersion).IsConcurrencyToken();
                e.Property(i => i.CreatedBy).HasMaxLength(256);
                e.Property(i => i.UpdatedBy).HasMaxLength(256);
                e.HasIndex(i => new { i.TenantId, i.NameKey }).IsUnique();
                e.HasIndex(i => new { i.State, i.NextRunAt });
                e.HasMany(i => i.Checkpoints).WithOne().HasForeignKey(c => c.InstanceId).OnDelete(DeleteBehavior.Cascade);
            });
            model.Entity<IntegrationCheckpointRow>(e =>
            {
                e.ToTable("integration_checkpoints");
                e.HasKey(c => new { c.InstanceId, c.Stream });
                e.Property(c => c.Stream).HasMaxLength(64);
                e.Property(c => c.Cursor).HasMaxLength(1024);
            });
            model.Entity<ExternalRef>(e =>
            {
                e.ToTable("external_refs");
                e.HasKey(r => r.Id);
                e.Property(r => r.Kind).HasMaxLength(64);
                e.Property(r => r.ExternalId).HasMaxLength(256);
                e.Property(r => r.DisplayName).HasMaxLength(256);
                e.Property(r => r.Attributes).HasColumnType("jsonb");
                e.Property(r => r.RowVersion).IsConcurrencyToken();
                e.HasIndex(r => new { r.InstanceId, r.Kind, r.ExternalId }, "ix_external_refs_instance_kind_external_id").IsUnique();
                e.HasIndex(r => new { r.TenantId, r.StaleAt }, "ix_external_refs_tenant_id_stale_at");
                // The purge looks at every tenant's stale rows at once (it has no tenant to prefix with).
                e.HasIndex(r => r.StaleAt, "ix_external_refs_stale_at");
                e.HasOne<IntegrationInstance>().WithMany().HasForeignKey(r => r.InstanceId).OnDelete(DeleteBehavior.Cascade);
                e.HasMany(r => r.Mappings).WithOne().HasForeignKey(m => m.ExternalRefId).OnDelete(DeleteBehavior.Cascade);
            });
            model.Entity<EntityMapping>(e =>
            {
                e.ToTable("entity_mappings");
                e.HasKey(m => m.Id);
                e.Property(m => m.SubjectType).HasConversion<string>().HasMaxLength(20);
                e.Property(m => m.Basis).HasConversion<string>().HasMaxLength(20);
                e.Property(m => m.Confidence).HasColumnType("real");
                e.Property(m => m.Evidence).HasMaxLength(256);
                e.Property(m => m.CreatedBy).HasMaxLength(256);
                // One active row per subject and basis; one active Declared mapping per subject type; and the lookup the views use.
                e.HasIndex(m => new { m.ExternalRefId, m.SubjectType, m.SubjectId, m.Basis }, "ix_entity_mappings_ref_subject_basis_active").IsUnique().HasFilter("superseded_at IS NULL");
                e.HasIndex(m => new { m.ExternalRefId, m.SubjectType }, "ix_entity_mappings_ref_subject_type_declared").IsUnique().HasFilter("basis = 'Declared' AND superseded_at IS NULL");
                e.HasIndex(m => new { m.TenantId, m.SubjectType, m.SubjectId }, "ix_entity_mappings_subject_active").HasFilter("superseded_at IS NULL");
                e.HasIndex(m => m.SupersededAt, "ix_entity_mappings_superseded_at").HasFilter("superseded_at IS NOT NULL");
            });
            model.Entity<RelationshipEvidence>(e =>
            {
                e.ToTable("relationship_evidence", t => t.HasCheckConstraint("ck_relationship_evidence_one_target", "(target_service_id IS NULL) <> (target_resource_id IS NULL)"));
                e.HasKey(r => r.Id);
                e.Property(r => r.Relation).HasConversion<string>().HasMaxLength(20);
                e.Property(r => r.Evidence).HasMaxLength(256);
                e.HasIndex(r => new { r.InstanceId, r.SourceServiceId, r.Relation, r.TargetServiceId, r.TargetResourceId, r.EnvironmentId }, "ix_relationship_evidence_edge")
                    .IsUnique().AreNullsDistinct(false);
                e.HasIndex(r => new { r.TenantId, r.StaleAt }, "ix_relationship_evidence_tenant_id_stale_at");
                e.HasIndex(r => r.StaleAt, "ix_relationship_evidence_stale_at");
                e.HasOne<IntegrationInstance>().WithMany().HasForeignKey(r => r.InstanceId).OnDelete(DeleteBehavior.Cascade);
            });
            SnakeCase(model);
        }

        /// <summary>The platform's naming convention, applied by hand: the module's context is built over the request's connection with no naming plugin.</summary>
        private static void SnakeCase(ModelBuilder model)
        {
            foreach (var entity in model.Model.GetEntityTypes())
            {
                foreach (var property in entity.GetProperties())
                {
                    property.SetColumnName(Snake(property.Name));
                }
                foreach (var key in entity.GetKeys())
                {
                    key.SetName("pk_" + entity.GetTableName());
                }
                foreach (var index in entity.GetIndexes().Where(i => i.Name is null))
                {
                    index.SetDatabaseName($"ix_{entity.GetTableName()}_{string.Join('_', index.Properties.Select(p => Snake(p.Name)))}");
                }
                foreach (var fk in entity.GetForeignKeys())
                {
                    fk.SetConstraintName($"fk_{entity.GetTableName()}_{fk.PrincipalEntityType.GetTableName()}_{string.Join('_', fk.Properties.Select(p => Snake(p.Name)))}");
                }
            }
        }

        private static string Snake(string name)
        {
            var text = new System.Text.StringBuilder();
            for (var i = 0; i < name.Length; i++)
            {
                if (char.IsUpper(name[i]) && i > 0)
                {
                    text.Append('_');
                }
                text.Append(char.ToLowerInvariant(name[i]));
            }
            return text.ToString();
        }
    }
}
