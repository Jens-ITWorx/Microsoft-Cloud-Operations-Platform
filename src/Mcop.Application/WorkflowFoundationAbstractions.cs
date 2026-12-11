using System.Text.Json;
using Mcop.Domain;

namespace Mcop.Application;

public sealed record WorkflowPreflightData(
    ManagedObject? Target,
    ManagedObject? Mailbox,
    ManagedObject? Duplicate,
    IReadOnlyList<ManagedObject> Groups,
    IReadOnlyList<LicenseSkuInventory> Skus,
    IReadOnlyList<ManagedRelationship> Relationships,
    IReadOnlyList<UserLicenseAssignment> LicenseAssignments,
    BulkLicenseRun? BulkRun,
    IReadOnlyDictionary<string, string> ProviderStatuses);

public sealed record WorkflowAggregateData(
    WorkflowDefinition Definition,
    WorkflowRun Run,
    IReadOnlyList<WorkflowStepRun> Steps);

public sealed record WorkflowStepClaimData(
    WorkflowDefinition Definition,
    WorkflowRun Run,
    WorkflowStepRun Step,
    Tenant Tenant,
    ActorContext Actor,
    string LeaseId,
    string LeaseOwner,
    DateTimeOffset LeaseExpiresAt);

public sealed record WorkflowStepOutcome(
    string Status,
    IReadOnlyDictionary<string, object?> Evidence,
    IReadOnlyDictionary<string, object?> StatePatch,
    string? SafeMessage = null,
    string? ErrorCode = null,
    bool Retryable = false,
    TimeSpan? RetryAfter = null);

public static class WorkflowStepDurabilityPolicy
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MinimumBackoff = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaximumBackoff = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaximumWaitElapsed = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan WaitAuditInterval = TimeSpan.FromMinutes(5);
}

public interface IWorkflowStore
{
    Task EnsureDefinitionsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<WorkflowDefinition>> ListDefinitionsAsync(CancellationToken cancellationToken);
    Task<WorkflowDefinition?> GetDefinitionAsync(
        string code,
        int version,
        CancellationToken cancellationToken);
    Task<WorkflowPreflightData> InspectAsync(
        Guid tenantId,
        string workflowCode,
        IReadOnlyDictionary<string, JsonElement> input,
        CancellationToken cancellationToken);
    Task SavePreviewAsync(
        WorkflowPreview preview,
        AuditEvent audit,
        CancellationToken cancellationToken);
    Task<WorkflowPreview?> GetPreviewAsync(
        Guid tenantId,
        Guid previewId,
        CancellationToken cancellationToken);
    Task<bool> IsPreviewCurrentAsync(
        WorkflowPreview preview,
        CancellationToken cancellationToken);
    Task<WorkflowAggregateData?> FindRunByIdempotencyAsync(
        Guid tenantId,
        string idempotencyKey,
        CancellationToken cancellationToken);
    Task<WorkflowAggregateData> CommitRunAsync(
        WorkflowRun run,
        WorkflowConfirmation confirmation,
        IReadOnlyList<WorkflowStepRun> steps,
        IReadOnlyList<AuditEvent> audits,
        CancellationToken cancellationToken);
    Task<WorkflowAggregateData?> GetRunAsync(
        Guid tenantId,
        Guid runId,
        CancellationToken cancellationToken);
    Task<WorkflowAggregateData> RequestCancellationAsync(
        Guid tenantId,
        Guid actorId,
        Guid runId,
        string reason,
        string correlationId,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task<WorkflowAggregateData> ResumeAsync(
        Guid tenantId,
        Guid actorId,
        Guid runId,
        string reason,
        IReadOnlyDictionary<string, JsonElement>? checkpointInput,
        string correlationId,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task<WorkflowStepClaimData?> ClaimNextStepAsync(
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task ReconcileExpiredStepLeasesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task MarkStepEffectStartedAsync(
        WorkflowStepClaimData claim,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task HeartbeatStepLeaseAsync(
        WorkflowStepClaimData claim,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task<bool> CompleteStepAsync(
        WorkflowStepClaimData claim,
        WorkflowStepOutcome outcome,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task HandlePendingCancellationAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task<WorkflowReportData?> GetReportAsync(
        Guid tenantId,
        Guid runId,
        CancellationToken cancellationToken);
}

public sealed record WorkflowReportData(
    WorkflowDefinition Definition,
    WorkflowRun Run,
    IReadOnlyList<WorkflowStepRun> Steps,
    IReadOnlyDictionary<string, object?> Report);

public interface IWorkflowOperationExecutor
{
    Task<WorkflowStepOutcome> ExecuteAsync(
        WorkflowStepClaimData claim,
        CancellationToken cancellationToken);
}
