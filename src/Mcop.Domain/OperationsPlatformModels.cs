namespace Mcop.Domain;

public sealed class OperationalSchedule
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid CreatedBy { get; set; }
    public required string Name { get; set; }
    public required string ScheduleType { get; set; }
    public required string TargetCode { get; set; }
    public int TargetVersion { get; set; }
    public Guid? TargetId { get; set; }
    public required string InputJson { get; set; }
    public required string TimingKind { get; set; }
    public DateTimeOffset? RunAt { get; set; }
    public int? RepeatEveryMinutes { get; set; }
    public required string TimeZone { get; set; }
    public Guid? MaintenanceWindowId { get; set; }
    public bool RequiresApproval { get; set; }
    public required string IntentHash { get; set; }
    public required string Status { get; set; }
    public bool Enabled { get; set; }
    public DateTimeOffset? NextRunAt { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class MaintenanceWindow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid CreatedBy { get; set; }
    public required string Name { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public required string TimeZone { get; set; }
    public required string AppliesToJson { get; set; }
    public required string Reason { get; set; }
    public required string Status { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ScheduleOccurrence
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ScheduleId { get; set; }
    public DateTimeOffset PlannedFor { get; set; }
    public required string Status { get; set; }
    public int Attempt { get; set; }
    public Guid? ApprovalId { get; set; }
    public Guid? ActionRunId { get; set; }
    public Guid? WorkflowRunId { get; set; }
    public string? FailureCode { get; set; }
    public string? SafeMessage { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class ApprovalRequest
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid RequesterId { get; set; }
    public Guid? ApproverId { get; set; }
    public required string TargetKind { get; set; }
    public Guid TargetId { get; set; }
    public required string TargetCode { get; set; }
    public int TargetVersion { get; set; }
    public required string Environment { get; set; }
    public required string CanonicalInputHash { get; set; }
    public required string TargetSetHash { get; set; }
    public string? PreviewFingerprint { get; set; }
    public required string IntentHash { get; set; }
    public required string Status { get; set; }
    public required string Reason { get; set; }
    public string? DecisionReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
}

public sealed class OperationalTask
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? AssigneeId { get; set; }
    public required string SourceType { get; set; }
    public Guid SourceId { get; set; }
    public required string SourceKey { get; set; }
    public required string Title { get; set; }
    public required string Description { get; set; }
    public required string Priority { get; set; }
    public required string Status { get; set; }
    public string? ActionUrl { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class OperationalNotification
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? RecipientId { get; set; }
    public required string TemplateCode { get; set; }
    public int TemplateVersion { get; set; }
    public required string AudienceJson { get; set; }
    public required string SourceType { get; set; }
    public Guid SourceId { get; set; }
    public required string DedupeKey { get; set; }
    public required string Severity { get; set; }
    public required string Title { get; set; }
    public required string Message { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}

public sealed class SavedView
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OwnerId { get; set; }
    public required string DomainCode { get; set; }
    public required string Name { get; set; }
    public required string FilterDefinitionJson { get; set; }
    public required string ColumnDefinitionJson { get; set; }
    public required string SortDefinitionJson { get; set; }
    public bool IsShared { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class LifecyclePolicy
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid CreatedBy { get; set; }
    public required string Name { get; set; }
    public required string Scope { get; set; }
    public int InactiveDays { get; set; }
    public int RepeatEveryMinutes { get; set; }
    public bool Enabled { get; set; }
    public DateTimeOffset NextRunAt { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class LifecycleRun
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid LifecyclePolicyId { get; set; }
    public required string Status { get; set; }
    public required string CountsJson { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
