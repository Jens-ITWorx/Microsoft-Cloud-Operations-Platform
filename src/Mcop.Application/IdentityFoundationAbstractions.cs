using System.Security.Cryptography;
using System.Text;
using Mcop.Domain;

namespace Mcop.Application;

public sealed record IdentityPageData(
    IReadOnlyList<ManagedObject> Items,
    int? NextOffset,
    int Total);

public sealed record IdentityRelationshipData(
    ManagedRelationship Relationship,
    ManagedObject Target);

public sealed record IdentityActionJobData(
    Job Job,
    ActionRun Run,
    ActionPreview Preview,
    ManagedObject Target,
    Tenant Tenant,
    PlatformUser Actor);

public static class PendingExternalValidationPolicy
{
    public const int MaximumAttempts = 8;
    public static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan MinimumBackoff = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan MaximumBackoff = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaximumElapsed = TimeSpan.FromMinutes(10);

    public static DateTimeOffset Deadline(DateTimeOffset acceptedAt) =>
        acceptedAt.Add(MaximumElapsed);

    public static DateTimeOffset NextAttemptAt(
        Guid jobId,
        int completedValidationAttempts,
        DateTimeOffset now,
        int? retryAfterSeconds = null)
    {
        var exponent = Math.Clamp(completedValidationAttempts, 0, 10);
        var exponentialSeconds = MinimumBackoff.TotalSeconds * Math.Pow(2, exponent);
        var requestedSeconds = retryAfterSeconds is > 0
            ? retryAfterSeconds.Value
            : 0;
        var boundedSeconds = Math.Clamp(
            Math.Max(exponentialSeconds, requestedSeconds),
            MinimumBackoff.TotalSeconds,
            MaximumBackoff.TotalSeconds);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{jobId:D}:{completedValidationAttempts}"));
        var jitterMilliseconds = BitConverter.ToUInt16(hash, 0) % 1000;
        return now.AddSeconds(boundedSeconds).AddMilliseconds(jitterMilliseconds);
    }

    public static bool IsExhausted(Job job, DateTimeOffset now) =>
        job.ValidationAttempts >= MaximumAttempts
        || job.ValidationDeadlineAt is null
        || now >= job.ValidationDeadlineAt;

    public static bool RequiresManualIntervention(
        string actionCode,
        string validationCode) =>
        actionCode is McopConstants.RevokeSessionsActionCode
            or McopConstants.RestartDeviceActionCode
        || validationCode.EndsWith("NotObservable", StringComparison.Ordinal)
        || validationCode.EndsWith("Failed", StringComparison.Ordinal);
}

public interface IIdentityStore
{
    Task<IdentityPageData> ListIdentityObjectsAsync(
        Guid tenantId,
        string objectType,
        string? query,
        string? status,
        string? sourceOfAuthority,
        string? groupKind,
        string sort,
        int offset,
        int pageSize,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<IdentityRelationshipData>> ListRelationshipsAsync(
        Guid tenantId,
        Guid objectId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AuditEvent>> ListObjectActivityAsync(
        Guid tenantId,
        Guid objectId,
        int pageSize,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ChangeRecord>> ListObjectChangesAsync(
        Guid tenantId,
        Guid objectId,
        int pageSize,
        CancellationToken cancellationToken);

    Task<ActionPreview?> GetActionPreviewAsync(
        Guid tenantId,
        Guid previewId,
        CancellationToken cancellationToken);

    Task UpsertLiveObjectAsync(
        Guid tenantId,
        string providerCode,
        ProviderInventoryObject providerObject,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task<IdentityActionJobData?> ClaimNextIdentityActionJobAsync(
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task RecoverInterruptedIdentityActionJobsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task MarkIdentityActionProviderCallStartedAsync(
        Guid jobId,
        string leaseId,
        string capabilityCode,
        bool mutating,
        long liveProviderVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task HeartbeatIdentityActionJobAsync(
        Guid jobId,
        string leaseId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task RequeueIdentityActionJobAsync(
        Guid jobId,
        string leaseId,
        string code,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task CompleteIdentityActionJobAsync(
        Guid jobId,
        string leaseId,
        ProviderIdentityActionResult result,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task CompleteIdentityActionValidationAsync(
        Guid jobId,
        string leaseId,
        ProviderIdentityActionValidationResult result,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task DeferIdentityActionValidationAsync(
        Guid jobId,
        string leaseId,
        string code,
        string safeMessage,
        bool retryable,
        int? retryAfterSeconds,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task FailIdentityActionJobAsync(
        Guid jobId,
        string leaseId,
        ProviderIdentityActionException error,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task MarkIdentityActionOutcomeUnknownAsync(
        Guid jobId,
        string leaseId,
        string code,
        string safeMessage,
        DateTimeOffset now,
        CancellationToken cancellationToken);
}
