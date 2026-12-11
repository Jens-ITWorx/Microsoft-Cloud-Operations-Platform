using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class M9AuditOperations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateSequence(
                name: "audit_event_sequence",
                schema: "audit");

            migrationBuilder.AddColumn<long>(
                name: "Sequence",
                schema: "audit",
                table: "events",
                type: "bigint",
                nullable: false,
                defaultValueSql: "nextval('audit.audit_event_sequence')");

            migrationBuilder.Sql(
                """
                ALTER TABLE audit.events
                ALTER COLUMN "PayloadJson" TYPE text
                USING "PayloadJson"::text;

                UPDATE audit.events
                SET "PayloadHash" = encode(
                    sha256(convert_to("PayloadJson", 'UTF8')),
                    'hex');
                """);

            migrationBuilder.CreateTable(
                name: "exports",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    Dataset = table.Column<string>(type: "text", nullable: false),
                    Format = table.Column<string>(type: "text", nullable: false),
                    Purpose = table.Column<string>(type: "text", nullable: false),
                    SelectionJson = table.Column<string>(type: "jsonb", nullable: false),
                    FieldsJson = table.Column<string>(type: "jsonb", nullable: false),
                    Classification = table.Column<string>(type: "text", nullable: false),
                    RedactionProfile = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    CorrelationId = table.Column<string>(type: "text", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "text", nullable: false),
                    IntentHash = table.Column<string>(type: "text", nullable: false),
                    StorageName = table.Column<string>(type: "text", nullable: true),
                    ContentType = table.Column<string>(type: "text", nullable: true),
                    RowCount = table.Column<int>(type: "integer", nullable: true),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: true),
                    Sha256 = table.Column<string>(type: "text", nullable: true),
                    FailureCode = table.Column<string>(type: "text", nullable: true),
                    FailureMessage = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_exports", x => x.Id);
                    table.ForeignKey(
                        name: "FK_exports_platform_users_RequestedBy",
                        column: x => x.RequestedBy,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_exports_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "export_download_grants",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExportId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_export_download_grants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_export_download_grants_exports_ExportId",
                        column: x => x.ExportId,
                        principalSchema: "operations",
                        principalTable: "exports",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_export_download_grants_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_export_download_grants_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_events_TenantId_Sequence",
                schema: "audit",
                table: "events",
                columns: new[] { "TenantId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_export_download_grants_ActorId",
                schema: "operations",
                table: "export_download_grants",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_export_download_grants_ExportId",
                schema: "operations",
                table: "export_download_grants",
                column: "ExportId");

            migrationBuilder.CreateIndex(
                name: "IX_export_download_grants_TenantId_ExportId_ActorId",
                schema: "operations",
                table: "export_download_grants",
                columns: new[] { "TenantId", "ExportId", "ActorId" });

            migrationBuilder.CreateIndex(
                name: "IX_export_download_grants_TokenHash",
                schema: "operations",
                table: "export_download_grants",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_exports_RequestedBy",
                schema: "operations",
                table: "exports",
                column: "RequestedBy");

            migrationBuilder.CreateIndex(
                name: "IX_exports_Status_CreatedAt",
                schema: "operations",
                table: "exports",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_exports_TenantId_CorrelationId",
                schema: "operations",
                table: "exports",
                columns: new[] { "TenantId", "CorrelationId" });

            migrationBuilder.CreateIndex(
                name: "IX_exports_TenantId_CreatedAt",
                schema: "operations",
                table: "exports",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_exports_TenantId_IdempotencyKey",
                schema: "operations",
                table: "exports",
                columns: new[] { "TenantId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION audit.reject_mutation()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $$
                BEGIN
                    RAISE EXCEPTION 'audit and change records are append-only';
                END;
                $$;

                CREATE TRIGGER audit_events_no_update_delete
                BEFORE UPDATE OR DELETE ON audit.events
                FOR EACH ROW EXECUTE FUNCTION audit.reject_mutation();

                CREATE TRIGGER change_records_no_update_delete
                BEFORE UPDATE OR DELETE ON audit.change_records
                FOR EACH ROW EXECUTE FUNCTION audit.reject_mutation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER IF EXISTS change_records_no_update_delete ON audit.change_records;
                DROP TRIGGER IF EXISTS audit_events_no_update_delete ON audit.events;
                DROP FUNCTION IF EXISTS audit.reject_mutation();

                ALTER TABLE audit.events
                ALTER COLUMN "PayloadJson" TYPE jsonb
                USING "PayloadJson"::jsonb;
                """);

            migrationBuilder.DropTable(
                name: "export_download_grants",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "exports",
                schema: "operations");

            migrationBuilder.DropIndex(
                name: "IX_events_TenantId_Sequence",
                schema: "audit",
                table: "events");

            migrationBuilder.DropColumn(
                name: "Sequence",
                schema: "audit",
                table: "events");

            migrationBuilder.DropSequence(
                name: "audit_event_sequence",
                schema: "audit");
        }
    }
}
