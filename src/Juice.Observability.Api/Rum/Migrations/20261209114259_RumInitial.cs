using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Juice.Observability.Api.Rum.Migrations
{
    /// <inheritdoc />
    public partial class RumInitial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "rum");

            migrationBuilder.CreateTable(
                name: "registrations",
                schema: "rum",
                columns: table => new
                {
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    service_id = table.Column<Guid>(type: "uuid", nullable: false),
                    environment = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    profile = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    allowed_origins = table.Column<List<string>>(type: "text[]", nullable: false),
                    propagation_origins = table.Column<List<string>>(type: "text[]", nullable: false),
                    query_allowlist = table.Column<List<string>>(type: "text[]", nullable: false),
                    sample_rate = table.Column<float>(type: "real", nullable: false),
                    retention_days = table.Column<short>(type: "smallint", nullable: false),
                    rate_per_key_per_s = table.Column<int>(type: "integer", nullable: false),
                    rate_per_client_per_minute = table.Column<int>(type: "integer", nullable: false),
                    disabled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_registrations", x => x.source_id);
                    table.CheckConstraint("ck_registrations_profile", "profile IN ('internal', 'public')");
                    table.CheckConstraint("ck_registrations_retention_days", "retention_days BETWEEN 1 AND 90");
                    table.CheckConstraint("ck_registrations_sample_rate", "sample_rate BETWEEN 0 AND 1");
                });

            migrationBuilder.CreateTable(
                name: "route_templates",
                schema: "rum",
                columns: table => new
                {
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    template = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    first_seen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_route_templates", x => new { x.source_id, x.template });
                });

            migrationBuilder.CreateTable(
                name: "app_keys",
                schema: "rum",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    created_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_app_keys", x => x.id);
                    table.ForeignKey(
                        name: "fk_app_keys_registrations_source_id",
                        column: x => x.source_id,
                        principalSchema: "rum",
                        principalTable: "registrations",
                        principalColumn: "source_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_app_keys_key",
                schema: "rum",
                table: "app_keys",
                column: "key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_app_keys_source_id",
                schema: "rum",
                table: "app_keys",
                column: "source_id");

            migrationBuilder.CreateIndex(
                name: "ix_app_keys_tenant_id_source_id",
                schema: "rum",
                table: "app_keys",
                columns: new[] { "tenant_id", "source_id" });

            migrationBuilder.CreateIndex(
                name: "ix_registrations_tenant_id_service_id_environment",
                schema: "rum",
                table: "registrations",
                columns: new[] { "tenant_id", "service_id", "environment" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "app_keys",
                schema: "rum");

            migrationBuilder.DropTable(
                name: "route_templates",
                schema: "rum");

            migrationBuilder.DropTable(
                name: "registrations",
                schema: "rum");
        }
    }
}
