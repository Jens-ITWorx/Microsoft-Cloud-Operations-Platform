using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class InventoryRunDurabilityAndScopeHealth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_sync_runs_Status_StartedAt",
                schema: "inventory",
                table: "sync_runs");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LeaseAcquiredAt",
                schema: "inventory",
                table: "sync_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LeaseExpiresAt",
                schema: "inventory",
                table: "sync_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LeaseId",
                schema: "inventory",
                table: "sync_runs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LeaseOwner",
                schema: "inventory",
                table: "sync_runs",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextAttemptAt",
                schema: "inventory",
                table: "sync_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql(
                """
                UPDATE inventory.sync_runs
                SET "Status" = 'cancelled',
                    "CompletedAt" = COALESCE("CompletedAt", CURRENT_TIMESTAMP),
                    "HeartbeatAt" = CURRENT_TIMESTAMP,
                    "NextAttemptAt" = NULL,
                    "ErrorsJson" = COALESCE("ErrorsJson", '[]'::jsonb) || jsonb_build_array(
                        jsonb_build_object(
                            'category', 'cancellation',
                            'code', 'inventory.cancellationRecoveredAfterUpgrade',
                            'safeMessage', 'De actieve cancellation is tijdens de durability-upgrade veilig terminaal gemaakt.',
                            'retryable', FALSE,
                            'providerCode', "ProviderCode"))
                WHERE "Status" = 'cancelRequested';

                UPDATE inventory.sync_runs
                SET "Status" = CASE WHEN "Attempt" >= 4 THEN 'failed' ELSE 'queued' END,
                    "CompletedAt" = CASE
                        WHEN "Attempt" >= 4 THEN COALESCE("CompletedAt", CURRENT_TIMESTAMP)
                        ELSE NULL
                    END,
                    "HeartbeatAt" = CURRENT_TIMESTAMP,
                    "NextAttemptAt" = CASE WHEN "Attempt" >= 4 THEN NULL ELSE CURRENT_TIMESTAMP END,
                    "ErrorsJson" = COALESCE("ErrorsJson", '[]'::jsonb) || jsonb_build_array(
                        jsonb_build_object(
                            'category', CASE WHEN "Attempt" >= 4 THEN 'terminal' ELSE 'transient' END,
                            'code', CASE
                                WHEN "Attempt" >= 4 THEN 'inventory.leaseRetryExhausted'
                                ELSE 'inventory.recoveredAfterUpgrade'
                            END,
                            'safeMessage', CASE
                                WHEN "Attempt" >= 4 THEN 'De inventoryrun had vóór de durability-upgrade het retrymaximum bereikt.'
                                ELSE 'De actieve legacy inventoryrun is tijdens de durability-upgrade veilig opnieuw ingepland.'
                            END,
                            'retryable', "Attempt" < 4,
                            'providerCode', "ProviderCode"))
                WHERE "Status" = 'running';
                """);

            migrationBuilder.CreateTable(
                name: "provider_scope_health",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Scope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ConnectivityStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    HealthStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DiagnosticsJson = table.Column<string>(type: "jsonb", nullable: false),
                    LastRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    LastCheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSuccessAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastFailureAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_scope_health", x => x.Id);
                    table.ForeignKey(
                        name: "FK_provider_scope_health_provider_connections_ProviderConnecti~",
                        column: x => x.ProviderConnectionId,
                        principalSchema: "platform",
                        principalTable: "provider_connections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_provider_scope_health_sync_runs_LastRunId",
                        column: x => x.LastRunId,
                        principalSchema: "inventory",
                        principalTable: "sync_runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_provider_scope_health_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_sync_runs_active_tenant_provider",
                schema: "inventory",
                table: "sync_runs",
                columns: new[] { "TenantId", "ProviderCode" },
                unique: true,
                filter: "\"Status\" IN ('running', 'cancelRequested')");

            migrationBuilder.CreateIndex(
                name: "IX_sync_runs_Status_NextAttemptAt_StartedAt",
                schema: "inventory",
                table: "sync_runs",
                columns: new[] { "Status", "NextAttemptAt", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_sync_runs_TenantId_ProviderCode_Status_LeaseExpiresAt",
                schema: "inventory",
                table: "sync_runs",
                columns: new[] { "TenantId", "ProviderCode", "Status", "LeaseExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_provider_scope_health_LastRunId",
                schema: "inventory",
                table: "provider_scope_health",
                column: "LastRunId");

            migrationBuilder.CreateIndex(
                name: "IX_provider_scope_health_ProviderConnectionId",
                schema: "inventory",
                table: "provider_scope_health",
                column: "ProviderConnectionId");

            migrationBuilder.CreateIndex(
                name: "IX_provider_scope_health_TenantId_ProviderCode_ConnectivitySta~",
                schema: "inventory",
                table: "provider_scope_health",
                columns: new[] { "TenantId", "ProviderCode", "ConnectivityStatus" });

            migrationBuilder.CreateIndex(
                name: "IX_provider_scope_health_TenantId_ProviderConnectionId_Scope",
                schema: "inventory",
                table: "provider_scope_health",
                columns: new[] { "TenantId", "ProviderConnectionId", "Scope" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "provider_scope_health",
                schema: "inventory");

            migrationBuilder.DropIndex(
                name: "IX_sync_runs_active_tenant_provider",
                schema: "inventory",
                table: "sync_runs");

            migrationBuilder.DropIndex(
                name: "IX_sync_runs_Status_NextAttemptAt_StartedAt",
                schema: "inventory",
                table: "sync_runs");

            migrationBuilder.DropIndex(
                name: "IX_sync_runs_TenantId_ProviderCode_Status_LeaseExpiresAt",
                schema: "inventory",
                table: "sync_runs");

            migrationBuilder.DropColumn(
                name: "LeaseAcquiredAt",
                schema: "inventory",
                table: "sync_runs");

            migrationBuilder.DropColumn(
                name: "LeaseExpiresAt",
                schema: "inventory",
                table: "sync_runs");

            migrationBuilder.DropColumn(
                name: "LeaseId",
                schema: "inventory",
                table: "sync_runs");

            migrationBuilder.DropColumn(
                name: "LeaseOwner",
                schema: "inventory",
                table: "sync_runs");

            migrationBuilder.DropColumn(
                name: "NextAttemptAt",
                schema: "inventory",
                table: "sync_runs");

            migrationBuilder.CreateIndex(
                name: "IX_sync_runs_Status_StartedAt",
                schema: "inventory",
                table: "sync_runs",
                columns: new[] { "Status", "StartedAt" });
        }
    }
}
