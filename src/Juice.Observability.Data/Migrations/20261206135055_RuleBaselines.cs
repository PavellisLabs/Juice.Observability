using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Juice.Observability.Data.Migrations
{
    /// <inheritdoc />
    public partial class RuleBaselines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "rule_baseline_cursors",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    rule_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    learning_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    sampled_to = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_rule_baseline_cursors", x => new { x.tenant_id, x.rule_id });
                    table.ForeignKey(
                        name: "fk_rule_baseline_cursors_platform_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "platform_tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_rule_baseline_cursors_rules_rule_id",
                        column: x => x.rule_id,
                        principalTable: "rules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "rule_baseline_samples",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    rule_id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject_key = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    values = table.Column<double[]>(type: "double precision[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_rule_baseline_samples", x => new { x.tenant_id, x.rule_id, x.subject_key, x.day });
                    table.ForeignKey(
                        name: "fk_rule_baseline_samples_platform_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "platform_tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_rule_baseline_samples_rules_rule_id",
                        column: x => x.rule_id,
                        principalTable: "rules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "rule_baselines",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    rule_id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject_key = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    bucket = table.Column<short>(type: "smallint", nullable: false),
                    centre = table.Column<double>(type: "double precision", nullable: false),
                    mad = table.Column<double>(type: "double precision", nullable: false),
                    count = table.Column<int>(type: "integer", nullable: false),
                    learned_days = table.Column<int>(type: "integer", nullable: false),
                    computed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_rule_baselines", x => new { x.tenant_id, x.rule_id, x.subject_key, x.bucket });
                    table.ForeignKey(
                        name: "fk_rule_baselines_platform_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "platform_tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_rule_baselines_rules_rule_id",
                        column: x => x.rule_id,
                        principalTable: "rules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_rule_baseline_cursors_rule_id",
                table: "rule_baseline_cursors",
                column: "rule_id");

            migrationBuilder.CreateIndex(
                name: "ix_rule_baseline_samples_rule_id",
                table: "rule_baseline_samples",
                column: "rule_id");

            migrationBuilder.CreateIndex(
                name: "ix_rule_baselines_rule_id",
                table: "rule_baselines",
                column: "rule_id");

            migrationBuilder.CreateIndex(
                name: "ix_alerts_tenant_id_rule_id_fired_at",
                table: "alerts",
                columns: new[] { "tenant_id", "rule_id", "fired_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_alerts_tenant_id_rule_id_fired_at",
                table: "alerts");

            migrationBuilder.DropTable(
                name: "rule_baseline_cursors");

            migrationBuilder.DropTable(
                name: "rule_baseline_samples");

            migrationBuilder.DropTable(
                name: "rule_baselines");
        }
    }
}
