using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class M2ProviderCapabilityFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_managed_objects_TenantId_ExternalId",
                schema: "inventory",
                table: "managed_objects");

            migrationBuilder.AddColumn<string>(
                name: "ProviderCode",
                schema: "inventory",
                table: "managed_objects",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "graph");

            migrationBuilder.Sql(
                """
                ALTER TABLE platform.capabilities
                ALTER COLUMN "RequiredConditionsJson" TYPE jsonb
                USING "RequiredConditionsJson"::jsonb;
                """);

            migrationBuilder.AddColumn<string>(
                name: "ObservedConditionsJson",
                schema: "platform",
                table: "capabilities",
                type: "jsonb",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<Guid>(
                name: "ProviderConnectionId",
                schema: "platform",
                table: "capabilities",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "delta_cursors",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderCode = table.Column<string>(type: "text", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    EncryptedCursor = table.Column<byte[]>(type: "bytea", nullable: false),
                    KeyId = table.Column<string>(type: "text", nullable: false),
                    ProviderVersion = table.Column<string>(type: "text", nullable: true),
                    ObtainedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastUsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    InvalidatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_delta_cursors", x => x.Id);
                    table.ForeignKey(
                        name: "FK_delta_cursors_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "provider_connections",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AuthMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConfigurationJson = table.Column<string>(type: "jsonb", nullable: false),
                    HealthJson = table.Column<string>(type: "jsonb", nullable: false),
                    ModuleOrApiVersionsJson = table.Column<string>(type: "jsonb", nullable: false),
                    LastHealthAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSuccessAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_connections", x => x.Id);
                    table.ForeignKey(
                        name: "FK_provider_connections_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sync_runs",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderCode = table.Column<string>(type: "text", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Mode = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CountsJson = table.Column<string>(type: "jsonb", nullable: false),
                    ErrorsJson = table.Column<string>(type: "jsonb", nullable: false),
                    CorrelationId = table.Column<string>(type: "text", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    RetryOfRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    CancellationRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    HeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_runs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_sync_runs_platform_users_RequestedBy",
                        column: x => x.RequestedBy,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_sync_runs_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "provider_auth_flows",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowType = table.Column<string>(type: "text", nullable: false),
                    StateHash = table.Column<string>(type: "text", nullable: false),
                    EncryptedTransientState = table.Column<byte[]>(type: "bytea", nullable: true),
                    KeyId = table.Column<string>(type: "text", nullable: true),
                    Status = table.Column<string>(type: "text", nullable: false),
                    RedirectPath = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_auth_flows", x => x.Id);
                    table.ForeignKey(
                        name: "FK_provider_auth_flows_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_provider_auth_flows_provider_connections_ProviderConnection~",
                        column: x => x.ProviderConnectionId,
                        principalSchema: "platform",
                        principalTable: "provider_connections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "provider_sessions",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    AccountSubject = table.Column<string>(type: "text", nullable: true),
                    ResourceAudience = table.Column<string>(type: "text", nullable: false),
                    GrantedScopesJson = table.Column<string>(type: "jsonb", nullable: false),
                    ObservedRolesJson = table.Column<string>(type: "jsonb", nullable: false),
                    EncryptedTokenCache = table.Column<byte[]>(type: "bytea", nullable: true),
                    CredentialReference = table.Column<string>(type: "text", nullable: true),
                    KeyId = table.Column<string>(type: "text", nullable: true),
                    Status = table.Column<string>(type: "text", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastUsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_sessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_provider_sessions_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_provider_sessions_provider_connections_ProviderConnectionId",
                        column: x => x.ProviderConnectionId,
                        principalSchema: "platform",
                        principalTable: "provider_connections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_managed_objects_TenantId_ProviderCode_ObjectType_ExternalId",
                schema: "inventory",
                table: "managed_objects",
                columns: new[] { "TenantId", "ProviderCode", "ObjectType", "ExternalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_capabilities_ProviderConnectionId",
                schema: "platform",
                table: "capabilities",
                column: "ProviderConnectionId");

            migrationBuilder.CreateIndex(
                name: "IX_delta_cursors_TenantId_ProviderCode_Scope",
                schema: "inventory",
                table: "delta_cursors",
                columns: new[] { "TenantId", "ProviderCode", "Scope" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_provider_auth_flows_ActorId",
                schema: "platform",
                table: "provider_auth_flows",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_provider_auth_flows_ProviderConnectionId",
                schema: "platform",
                table: "provider_auth_flows",
                column: "ProviderConnectionId");

            migrationBuilder.CreateIndex(
                name: "IX_provider_auth_flows_StateHash",
                schema: "platform",
                table: "provider_auth_flows",
                column: "StateHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_provider_auth_flows_Status_ExpiresAt",
                schema: "platform",
                table: "provider_auth_flows",
                columns: new[] { "Status", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_provider_connections_TenantId_ProviderCode_AuthMode",
                schema: "platform",
                table: "provider_connections",
                columns: new[] { "TenantId", "ProviderCode", "AuthMode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_provider_sessions_ActorId",
                schema: "platform",
                table: "provider_sessions",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_provider_sessions_ProviderConnectionId_ActorId_AccountSubje~",
                schema: "platform",
                table: "provider_sessions",
                columns: new[] { "ProviderConnectionId", "ActorId", "AccountSubject", "ResourceAudience" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sync_runs_RequestedBy",
                schema: "inventory",
                table: "sync_runs",
                column: "RequestedBy");

            migrationBuilder.CreateIndex(
                name: "IX_sync_runs_Status_StartedAt",
                schema: "inventory",
                table: "sync_runs",
                columns: new[] { "Status", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_sync_runs_TenantId_ProviderCode_Scope_StartedAt",
                schema: "inventory",
                table: "sync_runs",
                columns: new[] { "TenantId", "ProviderCode", "Scope", "StartedAt" });

            migrationBuilder.AddForeignKey(
                name: "FK_capabilities_provider_connections_ProviderConnectionId",
                schema: "platform",
                table: "capabilities",
                column: "ProviderConnectionId",
                principalSchema: "platform",
                principalTable: "provider_connections",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_managed_objects_tenants_TenantId",
                schema: "inventory",
                table: "managed_objects",
                column: "TenantId",
                principalSchema: "platform",
                principalTable: "tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_capabilities_provider_connections_ProviderConnectionId",
                schema: "platform",
                table: "capabilities");

            migrationBuilder.DropForeignKey(
                name: "FK_managed_objects_tenants_TenantId",
                schema: "inventory",
                table: "managed_objects");

            migrationBuilder.DropTable(
                name: "delta_cursors",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "provider_auth_flows",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "provider_sessions",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "sync_runs",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "provider_connections",
                schema: "platform");

            migrationBuilder.DropIndex(
                name: "IX_managed_objects_TenantId_ProviderCode_ObjectType_ExternalId",
                schema: "inventory",
                table: "managed_objects");

            migrationBuilder.DropIndex(
                name: "IX_capabilities_ProviderConnectionId",
                schema: "platform",
                table: "capabilities");

            migrationBuilder.DropColumn(
                name: "ProviderCode",
                schema: "inventory",
                table: "managed_objects");

            migrationBuilder.DropColumn(
                name: "ObservedConditionsJson",
                schema: "platform",
                table: "capabilities");

            migrationBuilder.DropColumn(
                name: "ProviderConnectionId",
                schema: "platform",
                table: "capabilities");

            migrationBuilder.Sql(
                """
                ALTER TABLE platform.capabilities
                ALTER COLUMN "RequiredConditionsJson" TYPE text
                USING "RequiredConditionsJson"::text;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_managed_objects_TenantId_ExternalId",
                schema: "inventory",
                table: "managed_objects",
                columns: new[] { "TenantId", "ExternalId" },
                unique: true);
        }
    }
}
