using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Juice.Observability.Api.Integrations.Migrations
{
    /// <inheritdoc />
    public partial class IntegrationsDestinations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "destinations",
                schema: "integrations",
                table: "integration_instances",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "destinations",
                schema: "integrations",
                table: "integration_instances");
        }
    }
}
