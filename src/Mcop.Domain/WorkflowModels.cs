using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mcop.Domain;

public sealed class WorkflowDefinition
{
    public Guid Id { get; set; }
    public required string Code { get; set; }
    public int Version { get; set; }
    public required string Name { get; set; }
    public required string Risk { get; set; }
    public required string Availability { get; set; }
    public required string DefinitionJson { get; set; }
    public required string DefinitionHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class WorkflowPreview
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public Guid WorkflowDefinitionId { get; set; }
    public required string InputJson { get; set; }
    public required string SnapshotJson { get; set; }
    public required string StepPlanJson { get; set; }
    public required string ImpactJson { get; set; }
    public required string WarningsJson { get; set; }
    public required string GuardrailsJson { get; set; }
    public required string Fingerprint { get; set; }
    public required string Status { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class WorkflowRun
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public Guid WorkflowDefinitionId { get; set; }
    public Guid PreviewId { get; set; }
    public required string Status { get; set; }
    public string? CurrentStepId { get; set; }
    public required string InputJson { get; set; }
    public required string StateJson { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string IntentHash { get; set; }
    public required string CorrelationId { get; set; }
    public string? CancellationReason { get; set; }
    public DateTimeOffset? CancellationRequestedAt { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public required string ReportJson { get; set; }
    public string? ReportHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public long RowVersion { get; set; }
}

public sealed class WorkflowStepRun
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid WorkflowRunId { get; set; }
    public required string StepId { get; set; }
    public required string Type { get; set; }
    public string? ActionCode { get; set; }
    public bool Mutating { get; set; }
    public required string Status { get; set; }
    public int Sequence { get; set; }
    public int Attempt { get; set; }
    public required string InputJson { get; set; }
    public required string OutputJson { get; set; }
    public string? SafeMessage { get; set; }
    public string? ErrorCode { get; set; }
    public bool Retryable { get; set; }
    public int ConsecutiveWaitCount { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? WaitingSince { get; set; }
    public DateTimeOffset? LastWaitAuditAt { get; set; }
    public string? LastWaitAuditCode { get; set; }
    public string? LeaseId { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    public DateTimeOffset? EffectStartedAt { get; set; }
    public string? CompletionFingerprint { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class WorkflowStepAttempt
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid WorkflowRunId { get; set; }
    public Guid WorkflowStepRunId { get; set; }
    public int Attempt { get; set; }
    public required string Status { get; set; }
    public required string LeaseId { get; set; }
    public required string LeaseOwner { get; set; }
    public DateTimeOffset LeaseExpiresAt { get; set; }
    public DateTimeOffset LastHeartbeatAt { get; set; }
    public DateTimeOffset? EffectStartedAt { get; set; }
    public string? CompletionFingerprint { get; set; }
    public string? ErrorCode { get; set; }
    public string? SafeMessage { get; set; }
    public required string EvidenceJson { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class WorkflowConfirmation
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid WorkflowPreviewId { get; set; }
    public Guid ActorId { get; set; }
    public required string Level { get; set; }
    public required string EvidenceJson { get; set; }
    public DateTimeOffset ConfirmedAt { get; set; }
}

public sealed class Finding
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? TargetObjectId { get; set; }
    public required string TargetType { get; set; }
    public required string RuleCode { get; set; }
    public int RuleVersion { get; set; }
    public required string Fingerprint { get; set; }
    public required string Severity { get; set; }
    public required string Status { get; set; }
    public required string Title { get; set; }
    public required string EvidenceJson { get; set; }
    public string? Recommendation { get; set; }
    public Guid? AssigneeId { get; set; }
    public DateTimeOffset DueAt { get; set; }
    public DateTimeOffset FirstDetectedAt { get; set; }
    public DateTimeOffset LastDetectedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long RowVersion { get; set; }
}

public sealed class FindingException
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid FindingId { get; set; }
    public Guid OwnerId { get; set; }
    public Guid ApproverId { get; set; }
    public required string Reason { get; set; }
    public required string CompensatingControlsJson { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset ReviewAt { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed record WorkflowStepDefinition(
    string Id,
    string Type,
    string? ActionCode,
    bool Mutating,
    bool Retryable,
    bool Compensatable);

public sealed record WorkflowDefinitionModel(
    string Code,
    int Version,
    string Name,
    string Risk,
    string Availability,
    IReadOnlyList<WorkflowStepDefinition> Steps);

public static class M7WorkflowCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static readonly IReadOnlyList<WorkflowDefinitionModel> Definitions =
    [
        new(
            McopConstants.OnboardingWorkflowCode,
            McopConstants.WorkflowVersion,
            "Gebruiker onboarden",
            "medium",
            "available",
            [
                Step("validate-input", "validate"),
                Step("duplicate-check", "query"),
                Step("preflight", "validate"),
                Step("confirm", "manualCheckpoint"),
                Step("create-user", "action", McopConstants.CreateUserActionCode, true, true, true),
                Step("wait-user", "wait", retryable: true),
                Step("set-profile", "action", McopConstants.UpdateUserProfileActionCode, true, true, true),
                Step("assign-licenses", "action", McopConstants.AssignLicenseActionCode, true, true, true),
                Step("add-groups", "action", McopConstants.AddGroupMemberActionCode, true, true, true),
                Step("wait-mailbox", "wait", retryable: true),
                Step("validate-final", "validate"),
                Step("report", "export")
            ]),
        new(
            McopConstants.OffboardingWorkflowCode,
            McopConstants.WorkflowVersion,
            "Gebruiker offboarden",
            "high",
            "available",
            [
                Step("live-snapshot", "query"),
                Step("protected-check", "validate"),
                Step("ownership-impact", "query"),
                Step("confirm", "manualCheckpoint"),
                Step("disable-user", "action", McopConstants.DisableUserActionCode, true, true, false),
                Step("revoke-sessions", "action", McopConstants.RevokeSessionsActionCode, true, true, false),
                Step("convert-mailbox", "action", "ACT-MBX-010", true, true, false),
                Step("configure-forwarding", "action", McopConstants.ConfigureMailboxForwardingActionCode, true, true, true),
                Step("configure-auto-reply", "action", McopConstants.ConfigureMailboxAutoReplyActionCode, true, true, true),
                Step("remove-groups", "action", McopConstants.RemoveGroupMemberActionCode, true, true, false),
                Step("remove-licenses", "action", McopConstants.RemoveLicenseActionCode, true, true, false),
                Step("validate-final", "validate"),
                Step("report", "export")
            ]),
        new(
            McopConstants.BulkLicensingWorkflowCode,
            McopConstants.WorkflowVersion,
            "Bulklicenties verwerken",
            "high",
            "available",
            [
                Step("upload-validate", "validate"),
                Step("map-columns", "input"),
                Step("resolve-targets", "query"),
                Step("validate-rows", "validate"),
                Step("preview", "manualCheckpoint"),
                Step("canary", "condition"),
                Step("execute-batches", "action", McopConstants.AssignLicenseActionCode, true, true, false),
                Step("wait-bulk-run", "wait", retryable: true),
                Step("validate-results", "validate"),
                Step("report", "export")
            ]),
        new(
            McopConstants.HealthWorkflowCode,
            McopConstants.WorkflowVersion,
            "Tenant health evalueren",
            "low",
            "unavailable",
            [
                Step("capability-freshness", "validate"),
                Step("required-sync", "query"),
                Step("evaluate-rules", "query"),
                Step("reconcile-findings", "action", "ACT-FND-003", true),
                Step("summary", "complete")
            ]),
        new(
            McopConstants.HealthWorkflowCode,
            McopConstants.HealthWorkflowVersion,
            "Tenant health evalueren",
            "low",
            "available",
            [
                Step("capability-freshness", "validate"),
                Step("required-sync", "query", retryable: true),
                Step("evaluate-rules", "query"),
                Step("reconcile-findings", "action", "ACT-FND-003", true, true),
                Step("summary", "complete")
            ])
    ];

    public static WorkflowDefinitionModel Required(string code, int version) =>
        Definitions.SingleOrDefault(item => item.Code == code && item.Version == version)
        ?? throw new InvalidOperationException($"Workflowdefinition {code} v{version} is niet geregistreerd.");

    public static string Serialize(WorkflowDefinitionModel model) =>
        JsonSerializer.Serialize(model, JsonOptions);

    public static string Hash(WorkflowDefinitionModel model) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Serialize(model)))).ToLowerInvariant();

    private static WorkflowStepDefinition Step(
        string id,
        string type,
        string? actionCode = null,
        bool mutating = false,
        bool retryable = false,
        bool compensatable = false) =>
        new(id, type, actionCode, mutating, retryable, compensatable);
}
