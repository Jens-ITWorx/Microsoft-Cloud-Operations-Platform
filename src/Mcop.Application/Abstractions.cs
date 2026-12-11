using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed record ActorContext(
    Guid PlatformUserId,
    string DirectoryExternalId,
    string DisplayName,
    string Email,
    IReadOnlyList<string> Roles,
    Guid? PlatformSessionId = null,
    string? AuthenticationMethod = null);

public interface IActorContextAccessor
{
    ActorContext Current { get; }
}

public interface IActorContextScope
{
    IDisposable Push(ActorContext actor);
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public sealed record SessionData(
    Tenant Tenant,
    PlatformUser User,
    IReadOnlyList<CapabilityEvidence> Capabilities,
    TenantGrantScope GrantScope);

public sealed record TenantGrantScope(
    IReadOnlySet<string> DomainScopes,
    IReadOnlySet<string> ActionScopes,
    IReadOnlySet<string> ResourceScopes);

public sealed record PreviewData(
    ActionPreview Preview,
    ManagedObject Target,
    MockProviderUser ProviderState,
    string? ProtectionLevel);

public sealed record ActionCommit(
    ActionPreview Preview,
    ActionConfirmation Confirmation,
    ActionRun Run,
    Job Job,
    IReadOnlyList<AuditEvent> AuditEvents);

public sealed record JobClaimData(
    Job Job,
    Tenant Tenant,
    string LeaseId,
    string ExecutionGrant,
    DateTimeOffset LeaseExpiresAt);

public interface IMcopStore
{
    Task<SessionData> GetSessionAsync(Guid actorId, CancellationToken cancellationToken);
    Task<Tenant> GetTenantAsync(Guid tenantId, CancellationToken cancellationToken);
    Task SetModeAsync(
        Guid tenantId,
        string mode,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<ManagedObject>> SearchAsync(
        Guid tenantId,
        string query,
        int pageSize,
        CancellationToken cancellationToken);
    Task<ManagedObject?> GetObjectAsync(Guid tenantId, Guid objectId, CancellationToken cancellationToken);
    Task<CapabilityEvidence?> GetCapabilityAsync(
        Guid tenantId,
        Guid actorId,
        string capability,
        CancellationToken cancellationToken);
    Task<string?> GetProtectionLevelAsync(
        Guid tenantId,
        Guid objectId,
        string actionCode,
        CancellationToken cancellationToken);
    Task<MockProviderUser?> RefreshUserFromProviderAsync(
        Guid tenantId,
        Guid objectId,
        CancellationToken cancellationToken);
    Task SavePreviewAsync(ActionPreview preview, AuditEvent auditEvent, CancellationToken cancellationToken);
    Task<PreviewData?> GetPreviewDataAsync(
        Guid tenantId,
        Guid previewId,
        CancellationToken cancellationToken);
    Task MarkPreviewStaleAsync(
        Guid previewId,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);
    Task RecordBlockedExecuteAsync(
        Guid previewId,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);
    Task<ActionRun?> FindActionRunByIdempotencyAsync(
        Guid tenantId,
        string idempotencyKey,
        CancellationToken cancellationToken);
    Task CommitActionAsync(ActionCommit commit, CancellationToken cancellationToken);
    Task<ActionRun?> GetActionRunAsync(Guid tenantId, Guid actionRunId, CancellationToken cancellationToken);

    /// <summary>
    /// Vraagt annulering aan van een actierun. De uitkomst blijft aan de worker:
    /// die stopt alleen vóór een providercall en meldt anders een onzekere
    /// uitkomst. Deze aanvraag belooft dus geen annulering, ze vraagt er een aan.
    /// </summary>
    /// <summary>
    /// Heropent het begrensde, alleen-lezen validatievenster van een actierun die
    /// op <c>validationUnknown</c> is geëindigd. De providerwrite wordt nooit
    /// herhaald: alleen de waarneming wordt opnieuw geprobeerd.
    /// </summary>
    Task RetryActionRunValidationAsync(
        Guid tenantId,
        Guid actionRunId,
        DateTimeOffset requestedAt,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);

    Task RequestActionRunCancellationAsync(
        Guid tenantId,
        Guid actionRunId,
        DateTimeOffset requestedAt,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);
    Task<Job?> GetJobAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Job>> ListJobsAsync(Guid tenantId, int pageSize, CancellationToken cancellationToken);
    Task<IReadOnlyList<AuditEvent>> ListAuditEventsAsync(
        Guid tenantId,
        string? correlationId,
        int pageSize,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<ChangeRecord>> ListChangeRecordsAsync(
        Guid tenantId,
        string? correlationId,
        int pageSize,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<WorkerInstance>> ListWorkersAsync(
        Guid tenantId,
        CancellationToken cancellationToken);

    Task<bool> TryUseWorkerNonceAsync(
        string workerId,
        string nonce,
        DateTimeOffset usedAt,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken);
    Task RegisterWorkerAsync(
        WorkerRegistrationRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task HeartbeatWorkerAsync(
        string workerId,
        WorkerHeartbeatRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task<JobClaimData?> ClaimJobAsync(
        JobClaimRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task HeartbeatJobAsync(
        Guid jobId,
        JobHeartbeatRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task AppendJobEventAsync(
        Guid jobId,
        WorkerEventRequest request,
        CancellationToken cancellationToken);
    Task CompleteDisableUserJobAsync(
        Guid jobId,
        JobCompletionRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task FailJobAsync(
        Guid jobId,
        JobFailureRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken);
    Task<CancellationStateDto> GetCancellationStateAsync(
        Guid jobId,
        string leaseId,
        string executionGrant,
        CancellationToken cancellationToken);
}

public sealed class McopProblemException(
    int status,
    string code,
    string title,
    string detail,
    IReadOnlyDictionary<string, object?>? extensions = null) : Exception(detail)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string Title { get; } = title;
    public string Detail { get; } = detail;
    public IReadOnlyDictionary<string, object?> Extensions { get; } =
        extensions ?? new Dictionary<string, object?>();
}
