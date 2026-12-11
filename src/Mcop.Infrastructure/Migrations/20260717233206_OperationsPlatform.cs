using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mcop.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OperationsPlatform : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "approval_requests",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequesterId = table.Column<Guid>(type: "uuid", nullable: false),
                    ApproverId = table.Column<Guid>(type: "uuid", nullable: true),
                    TargetKind = table.Column<string>(type: "text", nullable: false),
                    TargetId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetCode = table.Column<string>(type: "text", nullable: false),
                    TargetVersion = table.Column<int>(type: "integer", nullable: false),
                    Environment = table.Column<string>(type: "text", nullable: false),
                    CanonicalInputHash = table.Column<string>(type: "text", nullable: false),
                    TargetSetHash = table.Column<string>(type: "text", nullable: false),
                    PreviewFingerprint = table.Column<string>(type: "text", nullable: true),
                    IntentHash = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    DecisionReason = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DecidedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_approval_requests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_approval_requests_platform_users_ApproverId",
                        column: x => x.ApproverId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_approval_requests_platform_users_RequesterId",
                        column: x => x.RequesterId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_approval_requests_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "lifecycle_policies",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    InactiveDays = table.Column<int>(type: "integer", nullable: false),
                    RepeatEveryMinutes = table.Column<int>(type: "integer", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    NextRunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastRunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_lifecycle_policies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_lifecycle_policies_platform_users_CreatedBy",
                        column: x => x.CreatedBy,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_lifecycle_policies_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "maintenance_windows",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    StartsAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EndsAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    TimeZone = table.Column<string>(type: "text", nullable: false),
                    AppliesToJson = table.Column<string>(type: "jsonb", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_maintenance_windows", x => x.Id);
                    table.ForeignKey(
                        name: "FK_maintenance_windows_platform_users_CreatedBy",
                        column: x => x.CreatedBy,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_maintenance_windows_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "notifications",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecipientId = table.Column<Guid>(type: "uuid", nullable: true),
                    TemplateCode = table.Column<string>(type: "text", nullable: false),
                    TemplateVersion = table.Column<int>(type: "integer", nullable: false),
                    AudienceJson = table.Column<string>(type: "jsonb", nullable: false),
                    SourceType = table.Column<string>(type: "text", nullable: false),
                    SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    DedupeKey = table.Column<string>(type: "text", nullable: false),
                    Severity = table.Column<string>(type: "text", nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false),
                    Message = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReadAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_notifications", x => x.Id);
                    table.ForeignKey(
                        name: "FK_notifications_platform_users_RecipientId",
                        column: x => x.RecipientId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_notifications_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "saved_views",
                schema: "platform",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    DomainCode = table.Column<string>(type: "text", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    FilterDefinitionJson = table.Column<string>(type: "jsonb", nullable: false),
                    ColumnDefinitionJson = table.Column<string>(type: "jsonb", nullable: false),
                    SortDefinitionJson = table.Column<string>(type: "jsonb", nullable: false),
                    IsShared = table.Column<bool>(type: "boolean", nullable: false),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_saved_views", x => x.Id);
                    table.ForeignKey(
                        name: "FK_saved_views_platform_users_OwnerId",
                        column: x => x.OwnerId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_saved_views_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tasks",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    AssigneeId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceType = table.Column<string>(type: "text", nullable: false),
                    SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceKey = table.Column<string>(type: "text", nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    Priority = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    ActionUrl = table.Column<string>(type: "text", nullable: true),
                    DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tasks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_tasks_platform_users_AssigneeId",
                        column: x => x.AssigneeId,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_tasks_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "lifecycle_runs",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    LifecyclePolicyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    CountsJson = table.Column<string>(type: "jsonb", nullable: false),
                    CorrelationId = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_lifecycle_runs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_lifecycle_runs_lifecycle_policies_LifecyclePolicyId",
                        column: x => x.LifecyclePolicyId,
                        principalSchema: "operations",
                        principalTable: "lifecycle_policies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "schedules",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    ScheduleType = table.Column<string>(type: "text", nullable: false),
                    TargetCode = table.Column<string>(type: "text", nullable: false),
                    TargetVersion = table.Column<int>(type: "integer", nullable: false),
                    TargetId = table.Column<Guid>(type: "uuid", nullable: true),
                    InputJson = table.Column<string>(type: "jsonb", nullable: false),
                    TimingKind = table.Column<string>(type: "text", nullable: false),
                    RunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RepeatEveryMinutes = table.Column<int>(type: "integer", nullable: true),
                    TimeZone = table.Column<string>(type: "text", nullable: false),
                    MaintenanceWindowId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequiresApproval = table.Column<bool>(type: "boolean", nullable: false),
                    IntentHash = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    NextRunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastRunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RowVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_schedules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_schedules_maintenance_windows_MaintenanceWindowId",
                        column: x => x.MaintenanceWindowId,
                        principalSchema: "operations",
                        principalTable: "maintenance_windows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_schedules_platform_users_CreatedBy",
                        column: x => x.CreatedBy,
                        principalSchema: "platform",
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_schedules_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "platform",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "schedule_occurrences",
                schema: "operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ScheduleId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlannedFor = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    ApprovalId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActionRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorkflowRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    FailureCode = table.Column<string>(type: "text", nullable: true),
                    SafeMessage = table.Column<string>(type: "text", nullable: true),
                    CorrelationId = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_schedule_occurrences", x => x.Id);
                    table.ForeignKey(
                        name: "FK_schedule_occurrences_approval_requests_ApprovalId",
                        column: x => x.ApprovalId,
                        principalSchema: "operations",
                        principalTable: "approval_requests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_schedule_occurrences_schedules_ScheduleId",
                        column: x => x.ScheduleId,
                        principalSchema: "operations",
                        principalTable: "schedules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_approval_requests_ApproverId",
                schema: "operations",
                table: "approval_requests",
                column: "ApproverId");

            migrationBuilder.CreateIndex(
                name: "IX_approval_requests_RequesterId",
                schema: "operations",
                table: "approval_requests",
                column: "RequesterId");

            migrationBuilder.CreateIndex(
                name: "IX_approval_requests_TenantId_Status_ExpiresAt",
                schema: "operations",
                table: "approval_requests",
                columns: new[] { "TenantId", "Status", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_approval_requests_TenantId_TargetKind_TargetId_IntentHash",
                schema: "operations",
                table: "approval_requests",
                columns: new[] { "TenantId", "TargetKind", "TargetId", "IntentHash" });

            migrationBuilder.CreateIndex(
                name: "IX_lifecycle_policies_CreatedBy",
                schema: "operations",
                table: "lifecycle_policies",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_lifecycle_policies_Enabled_NextRunAt",
                schema: "operations",
                table: "lifecycle_policies",
                columns: new[] { "Enabled", "NextRunAt" });

            migrationBuilder.CreateIndex(
                name: "IX_lifecycle_policies_TenantId_Name",
                schema: "operations",
                table: "lifecycle_policies",
                columns: new[] { "TenantId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_lifecycle_runs_LifecyclePolicyId",
                schema: "operations",
                table: "lifecycle_runs",
                column: "LifecyclePolicyId");

            migrationBuilder.CreateIndex(
                name: "IX_lifecycle_runs_TenantId_Status_CreatedAt",
                schema: "operations",
                table: "lifecycle_runs",
                columns: new[] { "TenantId", "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_windows_CreatedBy",
                schema: "operations",
                table: "maintenance_windows",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_windows_TenantId_StartsAt_EndsAt",
                schema: "operations",
                table: "maintenance_windows",
                columns: new[] { "TenantId", "StartsAt", "EndsAt" });

            migrationBuilder.CreateIndex(
                name: "IX_notifications_RecipientId",
                schema: "operations",
                table: "notifications",
                column: "RecipientId");

            migrationBuilder.CreateIndex(
                name: "IX_notifications_TenantId_DedupeKey",
                schema: "operations",
                table: "notifications",
                columns: new[] { "TenantId", "DedupeKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_notifications_TenantId_Status_CreatedAt",
                schema: "operations",
                table: "notifications",
                columns: new[] { "TenantId", "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_saved_views_OwnerId",
                schema: "platform",
                table: "saved_views",
                column: "OwnerId");

            migrationBuilder.CreateIndex(
                name: "IX_saved_views_TenantId_OwnerId_DomainCode_Name",
                schema: "platform",
                table: "saved_views",
                columns: new[] { "TenantId", "OwnerId", "DomainCode", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_schedule_occurrences_ApprovalId",
                schema: "operations",
                table: "schedule_occurrences",
                column: "ApprovalId");

            migrationBuilder.CreateIndex(
                name: "IX_schedule_occurrences_ScheduleId",
                schema: "operations",
                table: "schedule_occurrences",
                column: "ScheduleId");

            migrationBuilder.CreateIndex(
                name: "IX_schedule_occurrences_TenantId_ScheduleId_PlannedFor",
                schema: "operations",
                table: "schedule_occurrences",
                columns: new[] { "TenantId", "ScheduleId", "PlannedFor" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_schedule_occurrences_TenantId_Status_PlannedFor",
                schema: "operations",
                table: "schedule_occurrences",
                columns: new[] { "TenantId", "Status", "PlannedFor" });

            migrationBuilder.CreateIndex(
                name: "IX_schedules_CreatedBy",
                schema: "operations",
                table: "schedules",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_schedules_Enabled_Status_NextRunAt",
                schema: "operations",
                table: "schedules",
                columns: new[] { "Enabled", "Status", "NextRunAt" });

            migrationBuilder.CreateIndex(
                name: "IX_schedules_MaintenanceWindowId",
                schema: "operations",
                table: "schedules",
                column: "MaintenanceWindowId");

            migrationBuilder.CreateIndex(
                name: "IX_schedules_TenantId_Name",
                schema: "operations",
                table: "schedules",
                columns: new[] { "TenantId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_tasks_AssigneeId",
                schema: "operations",
                table: "tasks",
                column: "AssigneeId");

            migrationBuilder.CreateIndex(
                name: "IX_tasks_TenantId_SourceKey",
                schema: "operations",
                table: "tasks",
                columns: new[] { "TenantId", "SourceKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_tasks_TenantId_Status_Priority_DueAt",
                schema: "operations",
                table: "tasks",
                columns: new[] { "TenantId", "Status", "Priority", "DueAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "lifecycle_runs",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "notifications",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "saved_views",
                schema: "platform");

            migrationBuilder.DropTable(
                name: "schedule_occurrences",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "tasks",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "lifecycle_policies",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "approval_requests",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "schedules",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "maintenance_windows",
                schema: "operations");
        }
    }
}
