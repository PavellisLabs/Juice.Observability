using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Juice.Observability.Data.Migrations
{
    /// <inheritdoc />
    public partial class ScrapedInstanceLink : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "process_instance_id",
                table: "service_instances",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "scraped",
                table: "service_instances",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "ix_service_instances_process_instance_id",
                table: "service_instances",
                column: "process_instance_id");

            migrationBuilder.AddForeignKey(
                name: "fk_service_instances_service_instances_process_instance_id",
                table: "service_instances",
                column: "process_instance_id",
                principalTable: "service_instances",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_service_instances_service_instances_process_instance_id",
                table: "service_instances");

            migrationBuilder.DropIndex(
                name: "ix_service_instances_process_instance_id",
                table: "service_instances");

            migrationBuilder.DropColumn(
                name: "process_instance_id",
                table: "service_instances");

            migrationBuilder.DropColumn(
                name: "scraped",
                table: "service_instances");
        }
    }
}
