using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Juice.Observability.Api.Integrations.Migrations
{
    /// <inheritdoc />
    public partial class IntegrationsRefsMappings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "external_refs",
                schema: "integrations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    instance_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    external_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    display_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    attributes = table.Column<string>(type: "jsonb", nullable: false),
                    first_seen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    stale_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    row_version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_external_refs", x => x.id);
                    table.ForeignKey(
                        name: "fk_external_refs_integration_instances_instance_id",
                        column: x => x.instance_id,
                        principalSchema: "integrations",
                        principalTable: "integration_instances",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "relationship_evidence",
                schema: "integrations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    instance_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_service_id = table.Column<Guid>(type: "uuid", nullable: false),
                    relation = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    target_service_id = table.Column<Guid>(type: "uuid", nullable: true),
                    target_resource_id = table.Column<Guid>(type: "uuid", nullable: true),
                    environment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    evidence = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    first_seen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    stale_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_relationship_evidence", x => x.id);
                    table.CheckConstraint("ck_relationship_evidence_one_target", "(target_service_id IS NULL) <> (target_resource_id IS NULL)");
                    table.ForeignKey(
                        name: "fk_relationship_evidence_integration_instances_instance_id",
                        column: x => x.instance_id,
                        principalSchema: "integrations",
                        principalTable: "integration_instances",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "entity_mappings",
                schema: "integrations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    external_ref_id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    subject_id = table.Column<Guid>(type: "uuid", nullable: false),
                    basis = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    confidence = table.Column<float>(type: "real", nullable: false),
                    evidence = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    created_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    first_seen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    superseded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_entity_mappings", x => x.id);
                    table.ForeignKey(
                        name: "fk_entity_mappings_external_refs_external_ref_id",
                        column: x => x.external_ref_id,
                        principalSchema: "integrations",
                        principalTable: "external_refs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_entity_mappings_ref_subject_basis_active",
                schema: "integrations",
                table: "entity_mappings",
                columns: new[] { "external_ref_id", "subject_type", "subject_id", "basis" },
                unique: true,
                filter: "superseded_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_entity_mappings_ref_subject_type_declared",
                schema: "integrations",
                table: "entity_mappings",
                columns: new[] { "external_ref_id", "subject_type" },
                unique: true,
                filter: "basis = 'Declared' AND superseded_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_entity_mappings_subject_active",
                schema: "integrations",
                table: "entity_mappings",
                columns: new[] { "tenant_id", "subject_type", "subject_id" },
                filter: "superseded_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_external_refs_instance_kind_external_id",
                schema: "integrations",
                table: "external_refs",
                columns: new[] { "instance_id", "kind", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_external_refs_tenant_id_stale_at",
                schema: "integrations",
                table: "external_refs",
                columns: new[] { "tenant_id", "stale_at" });

            migrationBuilder.CreateIndex(
                name: "ix_relationship_evidence_edge",
                schema: "integrations",
                table: "relationship_evidence",
                columns: new[] { "instance_id", "source_service_id", "relation", "target_service_id", "target_resource_id", "environment_id" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_relationship_evidence_tenant_id_stale_at",
                schema: "integrations",
                table: "relationship_evidence",
                columns: new[] { "tenant_id", "stale_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "entity_mappings",
                schema: "integrations");

            migrationBuilder.DropTable(
                name: "relationship_evidence",
                schema: "integrations");

            migrationBuilder.DropTable(
                name: "external_refs",
                schema: "integrations");
        }
    }
}
