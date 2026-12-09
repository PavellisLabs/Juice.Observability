using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Juice.Observability.Data.Migrations
{
    /// <inheritdoc />
    public partial class RumSeams : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "kind",
                table: "telemetry_sources",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Otlp");

            migrationBuilder.AddColumn<string>(
                name: "kind",
                table: "services",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Backend");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "kind",
                table: "telemetry_sources");

            migrationBuilder.DropColumn(
                name: "kind",
                table: "services");
        }
    }
}
