using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Juice.Observability.Data.Migrations
{
    /// <inheritdoc />
    public partial class H1Hardening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "subject_keys",
                table: "silences",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "assigned_at",
                table: "incidents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "assignee_name",
                table: "incidents",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "assignee_subject",
                table: "incidents",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "assignee_subject",
                table: "incident_events",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "noticed_at",
                table: "incident_events",
                type: "timestamp with time zone",
                nullable: true);

            // Every event that exists at upgrade was never meant to notify: without this the first start would send a notice for all history.
            migrationBuilder.Sql("UPDATE incident_events SET noticed_at = at WHERE noticed_at IS NULL;");

            migrationBuilder.CreateIndex(
                name: "ix_notification_parked_calls_replayed",
                table: "notification_parked_calls",
                column: "replayed_at",
                filter: "replayed_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_notification_holds_decided",
                table: "notification_holds",
                column: "decided_at",
                filter: "decided_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_notification_holds_silence",
                table: "notification_holds",
                columns: new[] { "tenant_id", "silence_id" });

            migrationBuilder.CreateIndex(
                name: "ix_incidents_assignee_open",
                table: "incidents",
                columns: new[] { "tenant_id", "assignee_subject" },
                filter: "state <> 'Resolved'");

            migrationBuilder.CreateIndex(
                name: "ix_incidents_resolved",
                table: "incidents",
                columns: new[] { "tenant_id", "resolved_at" },
                filter: "state = 'Resolved'");

            migrationBuilder.CreateIndex(
                name: "ix_incident_events_unnoticed",
                table: "incident_events",
                column: "at",
                filter: "noticed_at IS NULL AND type IN ('created','state','assigned')");

            migrationBuilder.CreateIndex(
                name: "ix_alert_holds_silence",
                table: "alert_holds",
                columns: new[] { "tenant_id", "silence_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_notification_parked_calls_replayed",
                table: "notification_parked_calls");

            migrationBuilder.DropIndex(
                name: "ix_notification_holds_decided",
                table: "notification_holds");

            migrationBuilder.DropIndex(
                name: "ix_notification_holds_silence",
                table: "notification_holds");

            migrationBuilder.DropIndex(
                name: "ix_incidents_assignee_open",
                table: "incidents");

            migrationBuilder.DropIndex(
                name: "ix_incidents_resolved",
                table: "incidents");

            migrationBuilder.DropIndex(
                name: "ix_incident_events_unnoticed",
                table: "incident_events");

            migrationBuilder.DropIndex(
                name: "ix_alert_holds_silence",
                table: "alert_holds");

            migrationBuilder.DropColumn(
                name: "subject_keys",
                table: "silences");

            migrationBuilder.DropColumn(
                name: "assigned_at",
                table: "incidents");

            migrationBuilder.DropColumn(
                name: "assignee_name",
                table: "incidents");

            migrationBuilder.DropColumn(
                name: "assignee_subject",
                table: "incidents");

            migrationBuilder.DropColumn(
                name: "assignee_subject",
                table: "incident_events");

            migrationBuilder.DropColumn(
                name: "noticed_at",
                table: "incident_events");
        }
    }
}
