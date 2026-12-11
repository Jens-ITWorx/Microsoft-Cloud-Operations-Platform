using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Intelligence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "intelligence");

            migrationBuilder.CreateTable(
                name: "runs",
                schema: "intelligence",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SchemaVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EngineMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    InputHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    IntentJson = table.Column<string>(type: "jsonb", nullable: false),
                    OutputJson = table.Column<string>(type: "jsonb", nullable: false),
                    GroundingJson = table.Column<string>(type: "jsonb", nullable: false),
                    Classification = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Uncertainty = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceCount = table.Column<int>(type: "integer", nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RetainUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_runs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_runs_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_runs_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_runs_ActorId",
                schema: "intelligence",
                table: "runs",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_runs_TenantId_Kind_CreatedAt",
                schema: "intelligence",
                table: "runs",
                columns: new[] { "TenantId", "Kind", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_runs_TenantId_Status_RetainUntil",
                schema: "intelligence",
                table: "runs",
                columns: new[] { "TenantId", "Status", "RetainUntil" });

            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION intelligence.reject_terminal_run_mutation()
                RETURNS trigger AS $$
                BEGIN
                    IF OLD."Status" IN ('succeeded', 'failed', 'cancelled') THEN
                        RAISE EXCEPTION 'terminal intelligence runs are immutable';
                    END IF;
                    IF TG_OP = 'DELETE' THEN
                        RETURN OLD;
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER intelligence_terminal_runs_no_update
                BEFORE UPDATE ON intelligence.runs
                FOR EACH ROW
                EXECUTE FUNCTION intelligence.reject_terminal_run_mutation();

                CREATE TRIGGER intelligence_terminal_runs_no_delete
                BEFORE DELETE ON intelligence.runs
                FOR EACH ROW
                EXECUTE FUNCTION intelligence.reject_terminal_run_mutation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER IF EXISTS intelligence_terminal_runs_no_delete ON intelligence.runs;
                DROP TRIGGER IF EXISTS intelligence_terminal_runs_no_update ON intelligence.runs;
                DROP FUNCTION IF EXISTS intelligence.reject_terminal_run_mutation();
                """);

            migrationBuilder.DropTable(
                name: "runs",
                schema: "intelligence");
        }
    }
}
