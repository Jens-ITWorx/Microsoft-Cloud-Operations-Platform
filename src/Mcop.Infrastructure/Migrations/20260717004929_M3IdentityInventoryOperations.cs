using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class M3IdentityInventoryOperations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Department",
                schema: "inventory",
                table: "mock_provider_users",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "JobTitle",
                schema: "inventory",
                table: "mock_provider_users",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ManagerObjectId",
                schema: "inventory",
                table: "mock_provider_users",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OfficeLocation",
                schema: "inventory",
                table: "mock_provider_users",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceOfAuthority",
                schema: "inventory",
                table: "mock_provider_users",
                type: "text",
                nullable: false,
                defaultValue: "unknown");

            migrationBuilder.AddColumn<string>(
                name: "UsageLocation",
                schema: "inventory",
                table: "mock_provider_users",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CollectionMethod",
                schema: "inventory",
                table: "managed_objects",
                type: "text",
                nullable: false,
                defaultValue: "inventory");

            migrationBuilder.AddColumn<string>(
                name: "CoverageJson",
                schema: "inventory",
                table: "managed_objects",
                type: "jsonb",
                nullable: false,
                defaultValue: "{}");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAt",
                schema: "inventory",
                table: "managed_objects",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LastSyncRunId",
                schema: "inventory",
                table: "managed_objects",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "managed_relationships",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderCode = table.Column<string>(type: "text", nullable: false),
                    SourceObjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetObjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    RelationshipType = table.Column<string>(type: "text", nullable: false),
                    ProjectionType = table.Column<string>(type: "text", nullable: false),
                    Coverage = table.Column<string>(type: "text", nullable: false),
                    CoverageReason = table.Column<string>(type: "text", nullable: true),
                    PropertiesJson = table.Column<string>(type: "jsonb", nullable: false),
                    LastSyncRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    CollectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FreshUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_managed_relationships", x => x.Id);
                    table.ForeignKey(
                        name: "FK_managed_relationships_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "mock_provider_groups",
                schema: "inventory",
                columns: table => new
                {
                    ObjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalId = table.Column<string>(type: "text", nullable: false),
                    GroupKind = table.Column<string>(type: "text", nullable: false),
                    MembershipType = table.Column<string>(type: "text", nullable: false),
                    SourceOfAuthority = table.Column<string>(type: "text", nullable: false),
                    MailEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    SecurityEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    ReadOnly = table.Column<bool>(type: "boolean", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    LastChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mock_provider_groups", x => x.ObjectId);
                });

            migrationBuilder.CreateTable(
                name: "mock_provider_memberships",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupObjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    MemberObjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Direct = table.Column<bool>(type: "boolean", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    LastChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mock_provider_memberships", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_managed_relationships_TenantId_ProviderCode_SourceObjectId_~",
                schema: "inventory",
                table: "managed_relationships",
                columns: new[] { "TenantId", "ProviderCode", "SourceObjectId", "TargetObjectId", "RelationshipType", "ProjectionType" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_managed_relationships_TenantId_SourceObjectId_RelationshipT~",
                schema: "inventory",
                table: "managed_relationships",
                columns: new[] { "TenantId", "SourceObjectId", "RelationshipType" });

            migrationBuilder.CreateIndex(
                name: "IX_mock_provider_groups_TenantId_ExternalId",
                schema: "inventory",
                table: "mock_provider_groups",
                columns: new[] { "TenantId", "ExternalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_mock_provider_memberships_TenantId_GroupObjectId_MemberObje~",
                schema: "inventory",
                table: "mock_provider_memberships",
                columns: new[] { "TenantId", "GroupObjectId", "MemberObjectId", "Direct" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "managed_relationships",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "mock_provider_groups",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "mock_provider_memberships",
                schema: "inventory");

            migrationBuilder.DropColumn(
                name: "Department",
                schema: "inventory",
                table: "mock_provider_users");

            migrationBuilder.DropColumn(
                name: "JobTitle",
                schema: "inventory",
                table: "mock_provider_users");

            migrationBuilder.DropColumn(
                name: "ManagerObjectId",
                schema: "inventory",
                table: "mock_provider_users");

            migrationBuilder.DropColumn(
                name: "OfficeLocation",
                schema: "inventory",
                table: "mock_provider_users");

            migrationBuilder.DropColumn(
                name: "SourceOfAuthority",
                schema: "inventory",
                table: "mock_provider_users");

            migrationBuilder.DropColumn(
                name: "UsageLocation",
                schema: "inventory",
                table: "mock_provider_users");

            migrationBuilder.DropColumn(
                name: "CollectionMethod",
                schema: "inventory",
                table: "managed_objects");

            migrationBuilder.DropColumn(
                name: "CoverageJson",
                schema: "inventory",
                table: "managed_objects");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                schema: "inventory",
                table: "managed_objects");

            migrationBuilder.DropColumn(
                name: "LastSyncRunId",
                schema: "inventory",
                table: "managed_objects");
        }
    }
}
