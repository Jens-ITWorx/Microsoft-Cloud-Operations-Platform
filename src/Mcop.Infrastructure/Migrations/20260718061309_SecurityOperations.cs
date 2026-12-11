using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SecurityOperations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "security");

            migrationBuilder.CreateTable(
                name: "incidents",
                schema: "security",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: true),
                    Code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Severity = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SourceType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceExternalId = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Summary = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    AffectedObjectsJson = table.Column<string>(type: "jsonb", nullable: false),
                    ProviderReferencesJson = table.Column<string>(type: "jsonb", nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_incidents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_incidents_platform_users_CreatedBy",
                        column: x => x.CreatedBy,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_incidents_platform_users_OwnerId",
                        column: x => x.OwnerId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_incidents_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "evidence_artifacts",
                schema: "security",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    IncidentId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetObjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    CapturedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    ArtifactType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Source = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Classification = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CaptureMethod = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EncryptedPayload = table.Column<byte[]>(type: "bytea", nullable: false),
                    KeyId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ContentSize = table.Column<long>(type: "bigint", nullable: false),
                    MimeType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Purpose = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CapturedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RetainUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LegalHold = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_evidence_artifacts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_evidence_artifacts_incidents_IncidentId",
                        column: x => x.IncidentId,
                        principalSchema: "security",
                        principalTable: "incidents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_evidence_artifacts_managed_objects_TargetObjectId",
                        column: x => x.TargetObjectId,
                        principalSchema: "inventory",
                        principalTable: "managed_objects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_evidence_artifacts_platform_users_CapturedBy",
                        column: x => x.CapturedBy,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_evidence_artifacts_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "containment_previews",
                schema: "security",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    IncidentId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetObjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    EvidenceArtifactId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetProviderVersion = table.Column<long>(type: "bigint", nullable: false),
                    ActionCodesJson = table.Column<string>(type: "jsonb", nullable: false),
                    ActionPreviewsJson = table.Column<string>(type: "jsonb", nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConfirmationText = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_containment_previews", x => x.Id);
                    table.ForeignKey(
                        name: "FK_containment_previews_evidence_artifacts_EvidenceArtifactId",
                        column: x => x.EvidenceArtifactId,
                        principalSchema: "security",
                        principalTable: "evidence_artifacts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_containment_previews_incidents_IncidentId",
                        column: x => x.IncidentId,
                        principalSchema: "security",
                        principalTable: "incidents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_containment_previews_managed_objects_TargetObjectId",
                        column: x => x.TargetObjectId,
                        principalSchema: "inventory",
                        principalTable: "managed_objects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_containment_previews_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_containment_previews_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "evidence_chain_events",
                schema: "security",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ArtifactId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<int>(type: "integer", nullable: false),
                    EventType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Purpose = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    PreviousHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PayloadHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EventHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_evidence_chain_events", x => x.Id);
                    table.ForeignKey(
                        name: "FK_evidence_chain_events_evidence_artifacts_ArtifactId",
                        column: x => x.ArtifactId,
                        principalSchema: "security",
                        principalTable: "evidence_artifacts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_evidence_chain_events_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_evidence_chain_events_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "containment_runs",
                schema: "security",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    IncidentId = table.Column<Guid>(type: "uuid", nullable: false),
                    PreviewId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetObjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    EvidenceArtifactId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevokeActionRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    DisableActionRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    IntentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    FailureCode = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SafeMessage = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_containment_runs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_containment_runs_action_runs_DisableActionRunId",
                        column: x => x.DisableActionRunId,
                        principalSchema: "operations",
                        principalTable: "action_runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_containment_runs_action_runs_RevokeActionRunId",
                        column: x => x.RevokeActionRunId,
                        principalSchema: "operations",
                        principalTable: "action_runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_containment_runs_containment_previews_PreviewId",
                        column: x => x.PreviewId,
                        principalSchema: "security",
                        principalTable: "containment_previews",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_containment_runs_evidence_artifacts_EvidenceArtifactId",
                        column: x => x.EvidenceArtifactId,
                        principalSchema: "security",
                        principalTable: "evidence_artifacts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_containment_runs_incidents_IncidentId",
                        column: x => x.IncidentId,
                        principalSchema: "security",
                        principalTable: "incidents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_containment_runs_managed_objects_TargetObjectId",
                        column: x => x.TargetObjectId,
                        principalSchema: "inventory",
                        principalTable: "managed_objects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_containment_runs_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_containment_runs_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_containment_previews_ActorId",
                schema: "security",
                table: "containment_previews",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_containment_previews_EvidenceArtifactId",
                schema: "security",
                table: "containment_previews",
                column: "EvidenceArtifactId");

            migrationBuilder.CreateIndex(
                name: "IX_containment_previews_IncidentId",
                schema: "security",
                table: "containment_previews",
                column: "IncidentId");

            migrationBuilder.CreateIndex(
                name: "IX_containment_previews_TargetObjectId",
                schema: "security",
                table: "containment_previews",
                column: "TargetObjectId");

            migrationBuilder.CreateIndex(
                name: "IX_containment_previews_TenantId_CreatedAt",
                schema: "security",
                table: "containment_previews",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_containment_previews_TenantId_Fingerprint",
                schema: "security",
                table: "containment_previews",
                columns: new[] { "TenantId", "Fingerprint" });

            migrationBuilder.CreateIndex(
                name: "IX_containment_runs_ActorId",
                schema: "security",
                table: "containment_runs",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_containment_runs_DisableActionRunId",
                schema: "security",
                table: "containment_runs",
                column: "DisableActionRunId");

            migrationBuilder.CreateIndex(
                name: "IX_containment_runs_EvidenceArtifactId",
                schema: "security",
                table: "containment_runs",
                column: "EvidenceArtifactId");

            migrationBuilder.CreateIndex(
                name: "IX_containment_runs_IncidentId",
                schema: "security",
                table: "containment_runs",
                column: "IncidentId");

            migrationBuilder.CreateIndex(
                name: "IX_containment_runs_PreviewId",
                schema: "security",
                table: "containment_runs",
                column: "PreviewId");

            migrationBuilder.CreateIndex(
                name: "IX_containment_runs_RevokeActionRunId",
                schema: "security",
                table: "containment_runs",
                column: "RevokeActionRunId");

            migrationBuilder.CreateIndex(
                name: "IX_containment_runs_TargetObjectId",
                schema: "security",
                table: "containment_runs",
                column: "TargetObjectId");

            migrationBuilder.CreateIndex(
                name: "IX_containment_runs_TenantId_IdempotencyKey",
                schema: "security",
                table: "containment_runs",
                columns: new[] { "TenantId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_containment_runs_TenantId_PreviewId",
                schema: "security",
                table: "containment_runs",
                columns: new[] { "TenantId", "PreviewId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_containment_runs_TenantId_Status_CreatedAt",
                schema: "security",
                table: "containment_runs",
                columns: new[] { "TenantId", "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_evidence_artifacts_CapturedBy",
                schema: "security",
                table: "evidence_artifacts",
                column: "CapturedBy");

            migrationBuilder.CreateIndex(
                name: "IX_evidence_artifacts_IncidentId",
                schema: "security",
                table: "evidence_artifacts",
                column: "IncidentId");

            migrationBuilder.CreateIndex(
                name: "IX_evidence_artifacts_TargetObjectId",
                schema: "security",
                table: "evidence_artifacts",
                column: "TargetObjectId");

            migrationBuilder.CreateIndex(
                name: "IX_evidence_artifacts_TenantId_ContentHash",
                schema: "security",
                table: "evidence_artifacts",
                columns: new[] { "TenantId", "ContentHash" });

            migrationBuilder.CreateIndex(
                name: "IX_evidence_artifacts_TenantId_IncidentId_CapturedAt",
                schema: "security",
                table: "evidence_artifacts",
                columns: new[] { "TenantId", "IncidentId", "CapturedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_evidence_chain_events_ActorId",
                schema: "security",
                table: "evidence_chain_events",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_evidence_chain_events_ArtifactId",
                schema: "security",
                table: "evidence_chain_events",
                column: "ArtifactId");

            migrationBuilder.CreateIndex(
                name: "IX_evidence_chain_events_TenantId_ArtifactId_Sequence",
                schema: "security",
                table: "evidence_chain_events",
                columns: new[] { "TenantId", "ArtifactId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_evidence_chain_events_TenantId_EventHash",
                schema: "security",
                table: "evidence_chain_events",
                columns: new[] { "TenantId", "EventHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_incidents_CreatedBy",
                schema: "security",
                table: "incidents",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_incidents_OwnerId",
                schema: "security",
                table: "incidents",
                column: "OwnerId");

            migrationBuilder.CreateIndex(
                name: "IX_incidents_TenantId_Code",
                schema: "security",
                table: "incidents",
                columns: new[] { "TenantId", "Code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_incidents_TenantId_SourceType_SourceExternalId",
                schema: "security",
                table: "incidents",
                columns: new[] { "TenantId", "SourceType", "SourceExternalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_incidents_TenantId_Status_UpdatedAt",
                schema: "security",
                table: "incidents",
                columns: new[] { "TenantId", "Status", "UpdatedAt" });

            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION security.reject_evidence_chain_mutation()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $$
                BEGIN
                    RAISE EXCEPTION 'security evidence chain events are append-only';
                END;
                $$;
                CREATE TRIGGER evidence_chain_events_no_update_delete
                BEFORE UPDATE OR DELETE ON security.evidence_chain_events
                FOR EACH ROW EXECUTE FUNCTION security.reject_evidence_chain_mutation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER IF EXISTS evidence_chain_events_no_update_delete
                    ON security.evidence_chain_events;
                DROP FUNCTION IF EXISTS security.reject_evidence_chain_mutation();
                """);

            migrationBuilder.DropTable(
                name: "containment_runs",
                schema: "security");

            migrationBuilder.DropTable(
                name: "evidence_chain_events",
                schema: "security");

            migrationBuilder.DropTable(
                name: "containment_previews",
                schema: "security");

            migrationBuilder.DropTable(
                name: "evidence_artifacts",
                schema: "security");

            migrationBuilder.DropTable(
                name: "incidents",
                schema: "security");
        }
    }
}
