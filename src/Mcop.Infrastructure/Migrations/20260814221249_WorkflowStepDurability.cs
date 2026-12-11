using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class WorkflowStepDurability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CompletionFingerprint",
                schema: "operations",
                table: "workflow_step_runs",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ConsecutiveWaitCount",
                schema: "operations",
                table: "workflow_step_runs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EffectStartedAt",
                schema: "operations",
                table: "workflow_step_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastHeartbeatAt",
                schema: "operations",
                table: "workflow_step_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastWaitAuditAt",
                schema: "operations",
                table: "workflow_step_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastWaitAuditCode",
                schema: "operations",
                table: "workflow_step_runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LeaseExpiresAt",
                schema: "operations",
                table: "workflow_step_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LeaseId",
                schema: "operations",
                table: "workflow_step_runs",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LeaseOwner",
                schema: "operations",
                table: "workflow_step_runs",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Mutating",
                schema: "operations",
                table: "workflow_step_runs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WaitingSince",
                schema: "operations",
                table: "workflow_step_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CompletionFingerprint",
                schema: "operations",
                table: "workflow_step_attempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EffectStartedAt",
                schema: "operations",
                table: "workflow_step_attempts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastHeartbeatAt",
                schema: "operations",
                table: "workflow_step_attempts",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LeaseExpiresAt",
                schema: "operations",
                table: "workflow_step_attempts",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<string>(
                name: "LeaseId",
                schema: "operations",
                table: "workflow_step_attempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "LeaseOwner",
                schema: "operations",
                table: "workflow_step_attempts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "");

            migrationBuilder.Sql(
                """
                UPDATE operations.workflow_step_runs
                SET "Mutating" = TRUE
                WHERE "ActionCode" IS NOT NULL;

                UPDATE operations.workflow_step_runs
                SET "LeaseId" = 'legacy-' || replace("Id"::text, '-', ''),
                    "LeaseOwner" = 'pre-durable-migration',
                    "LeaseExpiresAt" = CURRENT_TIMESTAMP,
                    "LastHeartbeatAt" = "UpdatedAt",
                    "EffectStartedAt" = CASE WHEN "Mutating" THEN "UpdatedAt" ELSE NULL END
                WHERE "Status" = 'running';

                UPDATE operations.workflow_step_attempts AS attempt
                SET "LeaseId" = step."LeaseId",
                    "LeaseOwner" = step."LeaseOwner",
                    "LeaseExpiresAt" = step."LeaseExpiresAt",
                    "LastHeartbeatAt" = COALESCE(step."LastHeartbeatAt", attempt."StartedAt"),
                    "EffectStartedAt" = step."EffectStartedAt"
                FROM operations.workflow_step_runs AS step
                WHERE attempt."WorkflowStepRunId" = step."Id"
                  AND attempt."CompletedAt" IS NULL
                  AND step."Status" = 'running';
                """);

            migrationBuilder.CreateIndex(
                name: "IX_workflow_step_runs_Status_LeaseExpiresAt",
                schema: "operations",
                table: "workflow_step_runs",
                columns: new[] { "Status", "LeaseExpiresAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_workflow_step_runs_Status_LeaseExpiresAt",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "CompletionFingerprint",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "ConsecutiveWaitCount",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "EffectStartedAt",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "LastHeartbeatAt",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "LastWaitAuditAt",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "LastWaitAuditCode",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "LeaseExpiresAt",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "LeaseId",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "LeaseOwner",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "Mutating",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "WaitingSince",
                schema: "operations",
                table: "workflow_step_runs");

            migrationBuilder.DropColumn(
                name: "CompletionFingerprint",
                schema: "operations",
                table: "workflow_step_attempts");

            migrationBuilder.DropColumn(
                name: "EffectStartedAt",
                schema: "operations",
                table: "workflow_step_attempts");

            migrationBuilder.DropColumn(
                name: "LastHeartbeatAt",
                schema: "operations",
                table: "workflow_step_attempts");

            migrationBuilder.DropColumn(
                name: "LeaseExpiresAt",
                schema: "operations",
                table: "workflow_step_attempts");

            migrationBuilder.DropColumn(
                name: "LeaseId",
                schema: "operations",
                table: "workflow_step_attempts");

            migrationBuilder.DropColumn(
                name: "LeaseOwner",
                schema: "operations",
                table: "workflow_step_attempts");
        }
    }
}
