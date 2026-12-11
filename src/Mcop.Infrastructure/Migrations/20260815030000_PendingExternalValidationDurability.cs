using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class PendingExternalValidationDurability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextAttemptAt",
                schema: "operations",
                table: "jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ProviderAcceptedAt",
                schema: "operations",
                table: "jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ValidationAttempts",
                schema: "operations",
                table: "jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ValidationDeadlineAt",
                schema: "operations",
                table: "jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_jobs_Status_NextAttemptAt_CreatedAt",
                schema: "operations",
                table: "jobs",
                columns: new[] { "Status", "NextAttemptAt", "CreatedAt" });

            if (ActiveProvider.Contains("Npgsql", StringComparison.Ordinal))
            {
                migrationBuilder.Sql(
                    """
                    UPDATE operations.jobs AS job
                    SET "Status" = 'waitingExternal',
                        "CompletedAt" = NULL,
                        "ProviderAcceptedAt" = COALESCE(job."CompletedAt", run."CreatedAt", CURRENT_TIMESTAMP),
                        "NextAttemptAt" = CURRENT_TIMESTAMP,
                        "ValidationDeadlineAt" = CURRENT_TIMESTAMP + INTERVAL '10 minutes',
                        "ValidationAttempts" = 0,
                        "LeaseExpiresAt" = NULL
                    FROM operations.action_runs AS run
                    WHERE job."ActionRunId" = run."Id"
                      AND job."JobType" = 'dotnetProviderOperation'
                      AND job."Status" = 'succeeded'
                      AND run."Status" = 'pendingExternal';

                    UPDATE operations.action_runs
                    SET "CompletedAt" = NULL
                    WHERE "Status" = 'pendingExternal';
                    """);
            }
            else
            {
                migrationBuilder.Sql(
                    """
                    UPDATE jobs
                    SET Status = 'waitingExternal',
                        CompletedAt = NULL,
                        ProviderAcceptedAt = COALESCE(
                            CompletedAt,
                            (SELECT CreatedAt FROM action_runs WHERE action_runs.Id = jobs.ActionRunId),
                            CURRENT_TIMESTAMP),
                        NextAttemptAt = CURRENT_TIMESTAMP,
                        ValidationDeadlineAt = datetime(CURRENT_TIMESTAMP, '+10 minutes'),
                        ValidationAttempts = 0,
                        LeaseExpiresAt = NULL
                    WHERE JobType = 'dotnetProviderOperation'
                      AND Status = 'succeeded'
                      AND EXISTS (
                          SELECT 1
                          FROM action_runs
                          WHERE action_runs.Id = jobs.ActionRunId
                            AND action_runs.Status = 'pendingExternal');

                    UPDATE action_runs
                    SET CompletedAt = NULL
                    WHERE Status = 'pendingExternal';
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_jobs_Status_NextAttemptAt_CreatedAt",
                schema: "operations",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "NextAttemptAt",
                schema: "operations",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "ProviderAcceptedAt",
                schema: "operations",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "ValidationAttempts",
                schema: "operations",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "ValidationDeadlineAt",
                schema: "operations",
                table: "jobs");
        }
    }
}
