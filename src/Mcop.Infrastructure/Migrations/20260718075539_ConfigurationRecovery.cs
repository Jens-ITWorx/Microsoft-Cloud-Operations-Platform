using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ConfigurationRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "configuration");

            migrationBuilder.CreateTable(
                name: "playbook_runs",
                schema: "configuration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlaybookCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PlaybookVersion = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StepsJson = table.Column<string>(type: "jsonb", nullable: false),
                    RtoMinutes = table.Column<int>(type: "integer", nullable: false),
                    RpoMinutes = table.Column<int>(type: "integer", nullable: false),
                    ActualRecoveryMinutes = table.Column<int>(type: "integer", nullable: true),
                    Result = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ReportHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CancellationRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_playbook_runs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_playbook_runs_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_playbook_runs_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "snapshots",
                schema: "configuration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CapturedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProviderCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SchemaVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceMode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EncryptedPayload = table.Column<byte[]>(type: "bytea", nullable: false),
                    KeyId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ContentSize = table.Column<long>(type: "bigint", nullable: false),
                    ItemCount = table.Column<int>(type: "integer", nullable: false),
                    RestoreSupport = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProviderState = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CapturedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FreshUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RetainUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_snapshots", x => x.Id);
                    table.ForeignKey(
                        name: "FK_snapshots_platform_users_CapturedBy",
                        column: x => x.CapturedBy,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_snapshots_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "baselines",
                schema: "configuration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceSnapshotId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    ApprovedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ProfileCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ManifestJson = table.Column<string>(type: "jsonb", nullable: false),
                    ManifestHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ApprovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReviewAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_baselines", x => x.Id);
                    table.ForeignKey(
                        name: "FK_baselines_platform_users_ApprovedBy",
                        column: x => x.ApprovedBy,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_baselines_platform_users_CreatedBy",
                        column: x => x.CreatedBy,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_baselines_snapshots_SourceSnapshotId",
                        column: x => x.SourceSnapshotId,
                        principalSchema: "configuration",
                        principalTable: "snapshots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_baselines_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "drifts",
                schema: "configuration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BaselineId = table.Column<Guid>(type: "uuid", nullable: false),
                    CurrentSnapshotId = table.Column<Guid>(type: "uuid", nullable: false),
                    EvaluatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Classification = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Risk = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RestoreSupport = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ChangesJson = table.Column<string>(type: "jsonb", nullable: false),
                    DiffHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EvaluatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_drifts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_drifts_baselines_BaselineId",
                        column: x => x.BaselineId,
                        principalSchema: "configuration",
                        principalTable: "baselines",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_drifts_platform_users_EvaluatedBy",
                        column: x => x.EvaluatedBy,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_drifts_snapshots_CurrentSnapshotId",
                        column: x => x.CurrentSnapshotId,
                        principalSchema: "configuration",
                        principalTable: "snapshots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_drifts_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "recovery_previews",
                schema: "configuration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BaselineId = table.Column<Guid>(type: "uuid", nullable: false),
                    CurrentSnapshotId = table.Column<Guid>(type: "uuid", nullable: false),
                    DriftId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetIdsJson = table.Column<string>(type: "jsonb", nullable: false),
                    CanaryIdsJson = table.Column<string>(type: "jsonb", nullable: false),
                    ProviderVersionsJson = table.Column<string>(type: "jsonb", nullable: false),
                    DiffHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConfirmationText = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CanaryPercent = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_recovery_previews", x => x.Id);
                    table.ForeignKey(
                        name: "FK_recovery_previews_baselines_BaselineId",
                        column: x => x.BaselineId,
                        principalSchema: "configuration",
                        principalTable: "baselines",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_recovery_previews_drifts_DriftId",
                        column: x => x.DriftId,
                        principalSchema: "configuration",
                        principalTable: "drifts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_recovery_previews_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_recovery_previews_snapshots_CurrentSnapshotId",
                        column: x => x.CurrentSnapshotId,
                        principalSchema: "configuration",
                        principalTable: "snapshots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_recovery_previews_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "recovery_runs",
                schema: "configuration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    PreviewId = table.Column<Guid>(type: "uuid", nullable: false),
                    BaselineId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResultSnapshotId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Stage = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Scenario = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    IntentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    StepsJson = table.Column<string>(type: "jsonb", nullable: false),
                    CompensationPayloadEncrypted = table.Column<byte[]>(type: "bytea", nullable: false),
                    CompensationKeyId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ReportHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    FailureCode = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SafeMessage = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    RetryOfRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CancellationRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_recovery_runs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_recovery_runs_baselines_BaselineId",
                        column: x => x.BaselineId,
                        principalSchema: "configuration",
                        principalTable: "baselines",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_recovery_runs_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_recovery_runs_recovery_previews_PreviewId",
                        column: x => x.PreviewId,
                        principalSchema: "configuration",
                        principalTable: "recovery_previews",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_recovery_runs_recovery_runs_RetryOfRunId",
                        column: x => x.RetryOfRunId,
                        principalSchema: "configuration",
                        principalTable: "recovery_runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_recovery_runs_snapshots_ResultSnapshotId",
                        column: x => x.ResultSnapshotId,
                        principalSchema: "configuration",
                        principalTable: "snapshots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_recovery_runs_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_baselines_ApprovedBy",
                schema: "configuration",
                table: "baselines",
                column: "ApprovedBy");

            migrationBuilder.CreateIndex(
                name: "IX_baselines_CreatedBy",
                schema: "configuration",
                table: "baselines",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_baselines_SourceSnapshotId",
                schema: "configuration",
                table: "baselines",
                column: "SourceSnapshotId");

            migrationBuilder.CreateIndex(
                name: "IX_baselines_TenantId_ProfileCode_Name_Version",
                schema: "configuration",
                table: "baselines",
                columns: new[] { "TenantId", "ProfileCode", "Name", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_baselines_TenantId_Status_ReviewAt",
                schema: "configuration",
                table: "baselines",
                columns: new[] { "TenantId", "Status", "ReviewAt" });

            migrationBuilder.CreateIndex(
                name: "IX_drifts_BaselineId",
                schema: "configuration",
                table: "drifts",
                column: "BaselineId");

            migrationBuilder.CreateIndex(
                name: "IX_drifts_CurrentSnapshotId",
                schema: "configuration",
                table: "drifts",
                column: "CurrentSnapshotId");

            migrationBuilder.CreateIndex(
                name: "IX_drifts_EvaluatedBy",
                schema: "configuration",
                table: "drifts",
                column: "EvaluatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_drifts_TenantId_BaselineId_CurrentSnapshotId",
                schema: "configuration",
                table: "drifts",
                columns: new[] { "TenantId", "BaselineId", "CurrentSnapshotId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_drifts_TenantId_Status_EvaluatedAt",
                schema: "configuration",
                table: "drifts",
                columns: new[] { "TenantId", "Status", "EvaluatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_playbook_runs_ActorId",
                schema: "configuration",
                table: "playbook_runs",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_playbook_runs_TenantId_PlaybookCode_CreatedAt",
                schema: "configuration",
                table: "playbook_runs",
                columns: new[] { "TenantId", "PlaybookCode", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_playbook_runs_TenantId_Status_CreatedAt",
                schema: "configuration",
                table: "playbook_runs",
                columns: new[] { "TenantId", "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_recovery_previews_ActorId",
                schema: "configuration",
                table: "recovery_previews",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_recovery_previews_BaselineId",
                schema: "configuration",
                table: "recovery_previews",
                column: "BaselineId");

            migrationBuilder.CreateIndex(
                name: "IX_recovery_previews_CurrentSnapshotId",
                schema: "configuration",
                table: "recovery_previews",
                column: "CurrentSnapshotId");

            migrationBuilder.CreateIndex(
                name: "IX_recovery_previews_DriftId",
                schema: "configuration",
                table: "recovery_previews",
                column: "DriftId");

            migrationBuilder.CreateIndex(
                name: "IX_recovery_previews_TenantId_Fingerprint",
                schema: "configuration",
                table: "recovery_previews",
                columns: new[] { "TenantId", "Fingerprint" });

            migrationBuilder.CreateIndex(
                name: "IX_recovery_previews_TenantId_Status_ExpiresAt",
                schema: "configuration",
                table: "recovery_previews",
                columns: new[] { "TenantId", "Status", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_recovery_runs_ActorId",
                schema: "configuration",
                table: "recovery_runs",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_recovery_runs_BaselineId",
                schema: "configuration",
                table: "recovery_runs",
                column: "BaselineId");

            migrationBuilder.CreateIndex(
                name: "IX_recovery_runs_PreviewId",
                schema: "configuration",
                table: "recovery_runs",
                column: "PreviewId");

            migrationBuilder.CreateIndex(
                name: "IX_recovery_runs_ResultSnapshotId",
                schema: "configuration",
                table: "recovery_runs",
                column: "ResultSnapshotId");

            migrationBuilder.CreateIndex(
                name: "IX_recovery_runs_RetryOfRunId",
                schema: "configuration",
                table: "recovery_runs",
                column: "RetryOfRunId");

            migrationBuilder.CreateIndex(
                name: "IX_recovery_runs_TenantId_IdempotencyKey",
                schema: "configuration",
                table: "recovery_runs",
                columns: new[] { "TenantId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_recovery_runs_TenantId_Status_CreatedAt",
                schema: "configuration",
                table: "recovery_runs",
                columns: new[] { "TenantId", "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_snapshots_CapturedBy",
                schema: "configuration",
                table: "snapshots",
                column: "CapturedBy");

            migrationBuilder.CreateIndex(
                name: "IX_snapshots_TenantId_ProfileCode_CapturedAt",
                schema: "configuration",
                table: "snapshots",
                columns: new[] { "TenantId", "ProfileCode", "CapturedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_snapshots_TenantId_ProfileCode_ContentHash",
                schema: "configuration",
                table: "snapshots",
                columns: new[] { "TenantId", "ProfileCode", "ContentHash" });

            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION configuration.reject_approved_baseline_mutation()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $$
                BEGIN
                    IF TG_OP = 'DELETE' OR OLD."Status" = 'approved' THEN
                        RAISE EXCEPTION 'approved configuration baselines are immutable';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER baselines_no_approved_update_delete
                BEFORE UPDATE OR DELETE ON configuration.baselines
                FOR EACH ROW EXECUTE FUNCTION configuration.reject_approved_baseline_mutation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER IF EXISTS baselines_no_approved_update_delete
                    ON configuration.baselines;
                DROP FUNCTION IF EXISTS configuration.reject_approved_baseline_mutation();
                """);

            migrationBuilder.DropTable(
                name: "playbook_runs",
                schema: "configuration");

            migrationBuilder.DropTable(
                name: "recovery_runs",
                schema: "configuration");

            migrationBuilder.DropTable(
                name: "recovery_previews",
                schema: "configuration");

            migrationBuilder.DropTable(
                name: "drifts",
                schema: "configuration");

            migrationBuilder.DropTable(
                name: "baselines",
                schema: "configuration");

            migrationBuilder.DropTable(
                name: "snapshots",
                schema: "configuration");
        }
    }
}
