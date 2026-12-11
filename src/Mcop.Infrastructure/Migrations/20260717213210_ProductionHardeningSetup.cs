using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ProductionHardeningSetup : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SearchDocument",
                schema: "inventory",
                table: "managed_objects",
                type: "text",
                nullable: false,
                computedColumnSql: "lower(\"ExternalId\" || ' ' || \"DisplayName\" || ' ' || coalesce(\"CanonicalName\", ''))",
                stored: true);

            if (ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                migrationBuilder.Sql("""CREATE EXTENSION IF NOT EXISTS pg_trgm;""");
                migrationBuilder.Sql(
                    """
                    CREATE INDEX "IX_managed_objects_SearchDocument_Trigram"
                    ON inventory.managed_objects
                    USING gin ("SearchDocument" gin_trgm_ops);
                    """);
                migrationBuilder.Sql(
                    """
                    CREATE INDEX "IX_managed_objects_SearchDocument_FullText"
                    ON inventory.managed_objects
                    USING gin (to_tsvector('simple', "SearchDocument"));
                    """);
            }

            migrationBuilder.CreateTable(
                name: "local_credentials",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    NormalizedEmail = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    PasswordHash = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    FailedAttempts = table.Column<int>(type: "integer", nullable: false),
                    LockedUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RecoveryOnly = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastUsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_local_credentials", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "sessions",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthenticationMethod = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SessionHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    IdleExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AbsoluteExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sessions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "setup_state",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Profile = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AuthenticationMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ConfigurationJson = table.Column<string>(type: "jsonb", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    BootstrapActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    InitialSyncRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_setup_state", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_managed_objects_TenantId_CanonicalName",
                schema: "inventory",
                table: "managed_objects",
                columns: new[] { "TenantId", "CanonicalName" });

            migrationBuilder.CreateIndex(
                name: "IX_managed_objects_TenantId_DisplayName",
                schema: "inventory",
                table: "managed_objects",
                columns: new[] { "TenantId", "DisplayName" });

            migrationBuilder.CreateIndex(
                name: "IX_managed_objects_TenantId_ExternalId",
                schema: "inventory",
                table: "managed_objects",
                columns: new[] { "TenantId", "ExternalId" });

            migrationBuilder.CreateIndex(
                name: "IX_local_credentials_ActorId",
                schema: "platform",
                table: "local_credentials",
                column: "ActorId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_local_credentials_NormalizedEmail",
                schema: "platform",
                table: "local_credentials",
                column: "NormalizedEmail",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sessions_ActorId_RevokedAt_IdleExpiresAt",
                schema: "platform",
                table: "sessions",
                columns: new[] { "ActorId", "RevokedAt", "IdleExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_sessions_SessionHash",
                schema: "platform",
                table: "sessions",
                column: "SessionHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_setup_state_State",
                schema: "platform",
                table: "setup_state",
                column: "State");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                migrationBuilder.Sql(
                    """DROP INDEX IF EXISTS inventory."IX_managed_objects_SearchDocument_FullText";""");
                migrationBuilder.Sql(
                    """DROP INDEX IF EXISTS inventory."IX_managed_objects_SearchDocument_Trigram";""");
            }

            migrationBuilder.DropTable(
                name: "local_credentials",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "sessions",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "setup_state",
                schema: "platform");

            migrationBuilder.DropIndex(
                name: "IX_managed_objects_TenantId_CanonicalName",
                schema: "inventory",
                table: "managed_objects");

            migrationBuilder.DropIndex(
                name: "IX_managed_objects_TenantId_DisplayName",
                schema: "inventory",
                table: "managed_objects");

            migrationBuilder.DropIndex(
                name: "IX_managed_objects_TenantId_ExternalId",
                schema: "inventory",
                table: "managed_objects");

            migrationBuilder.DropColumn(
                name: "SearchDocument",
                schema: "inventory",
                table: "managed_objects");
        }
    }
}
