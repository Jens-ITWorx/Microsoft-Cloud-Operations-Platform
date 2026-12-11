using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class M4LicensingFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "bulk_license_runs",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    SourceName = table.Column<string>(type: "text", nullable: false),
                    SourceHash = table.Column<string>(type: "text", nullable: false),
                    MappingJson = table.Column<string>(type: "jsonb", nullable: false),
                    OptionsJson = table.Column<string>(type: "jsonb", nullable: false),
                    PreviewFingerprint = table.Column<string>(type: "text", nullable: true),
                    CountsJson = table.Column<string>(type: "jsonb", nullable: false),
                    NextRowNumber = table.Column<int>(type: "integer", nullable: false),
                    CanarySize = table.Column<int>(type: "integer", nullable: false),
                    ChunkSize = table.Column<int>(type: "integer", nullable: false),
                    StopFailureThreshold = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExecutionRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CancellationRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CorrelationId = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bulk_license_runs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "license_skus",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderCode = table.Column<string>(type: "text", nullable: false),
                    ExternalSkuId = table.Column<string>(type: "text", nullable: false),
                    SkuPartNumber = table.Column<string>(type: "text", nullable: false),
                    CapabilityStatus = table.Column<string>(type: "text", nullable: false),
                    AppliesTo = table.Column<string>(type: "text", nullable: false),
                    EnabledUnits = table.Column<int>(type: "integer", nullable: false),
                    WarningUnits = table.Column<int>(type: "integer", nullable: false),
                    SuspendedUnits = table.Column<int>(type: "integer", nullable: false),
                    LockedOutUnits = table.Column<int>(type: "integer", nullable: false),
                    ConsumedUnits = table.Column<int>(type: "integer", nullable: false),
                    ServicePlansJson = table.Column<string>(type: "jsonb", nullable: false),
                    ProviderVersion = table.Column<long>(type: "bigint", nullable: false),
                    InventoryVersion = table.Column<long>(type: "bigint", nullable: false),
                    LastSyncRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    CollectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FreshUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_license_skus", x => x.Id);
                    table.ForeignKey(
                        name: "FK_license_skus_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "mock_provider_license_assignments",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserObjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalSkuId = table.Column<string>(type: "text", nullable: false),
                    IsDirect = table.Column<bool>(type: "boolean", nullable: false),
                    AssignedByGroupObjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    DisabledPlanIdsJson = table.Column<string>(type: "jsonb", nullable: false),
                    AssignmentState = table.Column<string>(type: "text", nullable: false),
                    AssignmentError = table.Column<string>(type: "text", nullable: true),
                    ServicePlanStatusesJson = table.Column<string>(type: "jsonb", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    LastChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mock_provider_license_assignments", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "mock_provider_license_skus",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalSkuId = table.Column<string>(type: "text", nullable: false),
                    SkuPartNumber = table.Column<string>(type: "text", nullable: false),
                    CapabilityStatus = table.Column<string>(type: "text", nullable: false),
                    AppliesTo = table.Column<string>(type: "text", nullable: false),
                    EnabledUnits = table.Column<int>(type: "integer", nullable: false),
                    WarningUnits = table.Column<int>(type: "integer", nullable: false),
                    SuspendedUnits = table.Column<int>(type: "integer", nullable: false),
                    LockedOutUnits = table.Column<int>(type: "integer", nullable: false),
                    ServicePlansJson = table.Column<string>(type: "jsonb", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    LastChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mock_provider_license_skus", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "user_license_assignments",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderCode = table.Column<string>(type: "text", nullable: false),
                    UserObjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalSkuId = table.Column<string>(type: "text", nullable: false),
                    IsDirect = table.Column<bool>(type: "boolean", nullable: false),
                    AssignedByGroupObjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    AssignedByGroupExternalId = table.Column<string>(type: "text", nullable: true),
                    DisabledPlanIdsJson = table.Column<string>(type: "jsonb", nullable: false),
                    AssignmentState = table.Column<string>(type: "text", nullable: false),
                    AssignmentError = table.Column<string>(type: "text", nullable: true),
                    ServicePlanStatusesJson = table.Column<string>(type: "jsonb", nullable: false),
                    ProviderVersion = table.Column<long>(type: "bigint", nullable: false),
                    InventoryVersion = table.Column<long>(type: "bigint", nullable: false),
                    LastSyncRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    CollectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FreshUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_license_assignments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_user_license_assignments_managed_objects_UserObjectId",
                        column: x => x.UserObjectId,
                        principalSchema: "inventory",
                        principalTable: "managed_objects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_user_license_assignments_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "bulk_license_rows",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BulkRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    RowNumber = table.Column<int>(type: "integer", nullable: false),
                    InputJson = table.Column<string>(type: "jsonb", nullable: false),
                    Operation = table.Column<string>(type: "text", nullable: false),
                    ExternalSkuId = table.Column<string>(type: "text", nullable: true),
                    DisabledPlanIdsJson = table.Column<string>(type: "jsonb", nullable: false),
                    TargetObjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    Included = table.Column<bool>(type: "boolean", nullable: false),
                    CurrentStateJson = table.Column<string>(type: "jsonb", nullable: false),
                    ProposedStateJson = table.Column<string>(type: "jsonb", nullable: false),
                    ImpactJson = table.Column<string>(type: "jsonb", nullable: false),
                    WarningsJson = table.Column<string>(type: "jsonb", nullable: false),
                    BlockersJson = table.Column<string>(type: "jsonb", nullable: false),
                    Fingerprint = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    ActionPreviewId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActionRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResultCode = table.Column<string>(type: "text", nullable: true),
                    ResultMessage = table.Column<string>(type: "text", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bulk_license_rows", x => x.Id);
                    table.ForeignKey(
                        name: "FK_bulk_license_rows_bulk_license_runs_BulkRunId",
                        column: x => x.BulkRunId,
                        principalSchema: "operations",
                        principalTable: "bulk_license_runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_bulk_license_rows_BulkRunId_RowNumber",
                schema: "operations",
                table: "bulk_license_rows",
                columns: new[] { "BulkRunId", "RowNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_bulk_license_rows_TenantId_Status",
                schema: "operations",
                table: "bulk_license_rows",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_bulk_license_runs_Status_UpdatedAt",
                schema: "operations",
                table: "bulk_license_runs",
                columns: new[] { "Status", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_bulk_license_runs_TenantId_CreatedAt",
                schema: "operations",
                table: "bulk_license_runs",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_license_skus_TenantId_ProviderCode_ExternalSkuId",
                schema: "inventory",
                table: "license_skus",
                columns: new[] { "TenantId", "ProviderCode", "ExternalSkuId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_license_skus_TenantId_SkuPartNumber",
                schema: "inventory",
                table: "license_skus",
                columns: new[] { "TenantId", "SkuPartNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_mock_provider_license_assignments_TenantId_UserObjectId_Ext~",
                schema: "inventory",
                table: "mock_provider_license_assignments",
                columns: new[] { "TenantId", "UserObjectId", "ExternalSkuId", "IsDirect", "AssignedByGroupObjectId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_mock_provider_license_skus_TenantId_ExternalSkuId",
                schema: "inventory",
                table: "mock_provider_license_skus",
                columns: new[] { "TenantId", "ExternalSkuId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_user_license_assignments_TenantId_ProviderCode_UserObjectId~",
                schema: "inventory",
                table: "user_license_assignments",
                columns: new[] { "TenantId", "ProviderCode", "UserObjectId", "ExternalSkuId", "IsDirect", "AssignedByGroupExternalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_user_license_assignments_TenantId_UserObjectId",
                schema: "inventory",
                table: "user_license_assignments",
                columns: new[] { "TenantId", "UserObjectId" });

            migrationBuilder.CreateIndex(
                name: "IX_user_license_assignments_UserObjectId",
                schema: "inventory",
                table: "user_license_assignments",
                column: "UserObjectId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "bulk_license_rows",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "license_skus",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "mock_provider_license_assignments",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "mock_provider_license_skus",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "user_license_assignments",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "bulk_license_runs",
                schema: "operations");
        }
    }
}
