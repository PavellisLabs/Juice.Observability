using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Juice.Observability.Api.Integrations.Migrations
{
    /// <inheritdoc />
    public partial class IntegrationsRefSweepIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_relationship_evidence_stale_at",
                schema: "integrations",
                table: "relationship_evidence",
                column: "stale_at");

            migrationBuilder.CreateIndex(
                name: "ix_external_refs_stale_at",
                schema: "integrations",
                table: "external_refs",
                column: "stale_at");

            migrationBuilder.CreateIndex(
                name: "ix_entity_mappings_superseded_at",
                schema: "integrations",
                table: "entity_mappings",
                column: "superseded_at",
                filter: "superseded_at IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_relationship_evidence_stale_at",
                schema: "integrations",
                table: "relationship_evidence");

            migrationBuilder.DropIndex(
                name: "ix_external_refs_stale_at",
                schema: "integrations",
                table: "external_refs");

            migrationBuilder.DropIndex(
                name: "ix_entity_mappings_superseded_at",
                schema: "integrations",
                table: "entity_mappings");
        }
    }
}
