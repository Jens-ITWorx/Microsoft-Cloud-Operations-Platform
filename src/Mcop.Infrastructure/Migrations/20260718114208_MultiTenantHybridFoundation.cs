using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class MultiTenantHybridFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DataResidency",
                schema: "platform",
                table: "tenants",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "tenant-cloud");

            migrationBuilder.AddColumn<string>(
                name: "EncryptionContextId",
                schema: "platform",
                table: "tenants",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "tenant:unassigned");

            migrationBuilder.AddColumn<string>(
                name: "Status",
                schema: "platform",
                table: "tenants",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "active");

            migrationBuilder.AddColumn<long>(
                name: "TenantContextVersion",
                schema: "platform",
                table: "sessions",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TenantSwitchedAt",
                schema: "platform",
                table: "sessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql(
                """
                UPDATE platform.tenants
                SET "Status" = 'active',
                    "DataResidency" = 'tenant-cloud',
                    "EncryptionContextId" = 'tenant:' || "Id"::text;
                UPDATE platform.sessions
                SET "TenantContextVersion" = 1
                WHERE "TenantContextVersion" = 0;
                """);

            migrationBuilder.CreateTable(
                name: "delegated_admin_relationships",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Model = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExternalRelationshipId = table.Column<string>(type: "text", nullable: false),
                    ManagingTenantReference = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RoleScopesJson = table.Column<string>(type: "jsonb", nullable: false),
                    ResourceScopesJson = table.Column<string>(type: "jsonb", nullable: false),
                    CustomerApprovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastVerifiedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_delegated_admin_relationships", x => x.Id);
                    table.ForeignKey(
                        name: "FK_delegated_admin_relationships_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "tenant_access_grants",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DelegationModel = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DomainScopesJson = table.Column<string>(type: "jsonb", nullable: false),
                    ActionScopesJson = table.Column<string>(type: "jsonb", nullable: false),
                    ResourceScopesJson = table.Column<string>(type: "jsonb", nullable: false),
                    RelationshipReference = table.Column<string>(type: "text", nullable: true),
                    CustomerApprovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_access_grants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_tenant_access_grants_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_tenant_access_grants_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "worker_zones",
                schema: "operations",
                columns: table => new
                {
                    Code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ZoneType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    NetworkBoundary = table.Column<string>(type: "text", nullable: false),
                    TrustPolicyJson = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_worker_zones", x => x.Code);
                });

            migrationBuilder.CreateTable(
                name: "hybrid_directory_profiles",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkerZoneCode = table.Column<string>(type: "character varying(64)", nullable: false),
                    ForestName = table.Column<string>(type: "text", nullable: false),
                    DomainName = table.Column<string>(type: "text", nullable: false),
                    ConnectorType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DiagnosticsJson = table.Column<string>(type: "jsonb", nullable: false),
                    LastSuccessfulSyncAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_hybrid_directory_profiles", x => x.Id);
                    table.ForeignKey(
                        name: "FK_hybrid_directory_profiles_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_hybrid_directory_profiles_worker_zones_WorkerZoneCode",
                        column: x => x.WorkerZoneCode,
                        principalSchema: "operations",
                        principalTable: "worker_zones",
                        principalColumn: "Code",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "worker_tenant_assignments",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkerId = table.Column<string>(type: "text", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ZoneCode = table.Column<string>(type: "character varying(64)", nullable: false),
                    ProviderCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OperationsJson = table.Column<string>(type: "jsonb", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_worker_tenant_assignments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_worker_tenant_assignments_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_worker_tenant_assignments_worker_zones_ZoneCode",
                        column: x => x.ZoneCode,
                        principalSchema: "operations",
                        principalTable: "worker_zones",
                        principalColumn: "Code",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_delegated_admin_relationships_TenantId_Model_ExternalRelati~",
                schema: "platform",
                table: "delegated_admin_relationships",
                columns: new[] { "TenantId", "Model", "ExternalRelationshipId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_hybrid_directory_profiles_TenantId",
                schema: "platform",
                table: "hybrid_directory_profiles",
                column: "TenantId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_hybrid_directory_profiles_WorkerZoneCode",
                schema: "platform",
                table: "hybrid_directory_profiles",
                column: "WorkerZoneCode");

            migrationBuilder.CreateIndex(
                name: "IX_tenant_access_grants_ActorId_TenantId",
                schema: "platform",
                table: "tenant_access_grants",
                columns: new[] { "ActorId", "TenantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_tenant_access_grants_TenantId_Status_ExpiresAt",
                schema: "platform",
                table: "tenant_access_grants",
                columns: new[] { "TenantId", "Status", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_worker_tenant_assignments_TenantId_Active",
                schema: "operations",
                table: "worker_tenant_assignments",
                columns: new[] { "TenantId", "Active" });

            migrationBuilder.CreateIndex(
                name: "IX_worker_tenant_assignments_WorkerId_TenantId_ProviderCode",
                schema: "operations",
                table: "worker_tenant_assignments",
                columns: new[] { "WorkerId", "TenantId", "ProviderCode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_worker_tenant_assignments_ZoneCode",
                schema: "operations",
                table: "worker_tenant_assignments",
                column: "ZoneCode");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "delegated_admin_relationships",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "hybrid_directory_profiles",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "tenant_access_grants",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "worker_tenant_assignments",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "worker_zones",
                schema: "operations");

            migrationBuilder.DropColumn(
                name: "DataResidency",
                schema: "platform",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "EncryptionContextId",
                schema: "platform",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "Status",
                schema: "platform",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "TenantContextVersion",
                schema: "platform",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "TenantSwitchedAt",
                schema: "platform",
                table: "sessions");
        }
    }
}
