using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Mcop.Infrastructure;

/// <summary>Identityobjecten, relaties en identity-actionjobs.</summary>
public sealed partial class EfMcopStore
{
    public async Task<IdentityPageData> ListIdentityObjectsAsync(
        Guid tenantId,
        string objectType,
        string? query,
        string? status,
        string? sourceOfAuthority,
        string? groupKind,
        string sort,
        int offset,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var objects = await context.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.ObjectType == objectType)
            .ToListAsync(cancellationToken);
        IEnumerable<ManagedObject> filtered = objects;
        if (string.IsNullOrWhiteSpace(status))
        {
            filtered = filtered.Where(item => item.DeletedAt is null);
        }
        else
        {
            filtered = filtered.Where(item => string.Equals(item.Status, status, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered.Where(item =>
                item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (item.CanonicalName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                || item.ExternalId.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(sourceOfAuthority))
        {
            filtered = filtered.Where(item => string.Equals(
                item.SourceOfAuthority,
                sourceOfAuthority,
                StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(groupKind))
        {
            filtered = filtered.Where(item => string.Equals(
                ReadJsonString(item.PropertiesJson, "groupKind"),
                groupKind,
                StringComparison.OrdinalIgnoreCase));
        }

        filtered = sort switch
        {
            "name-desc" => filtered.OrderByDescending(item => item.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            "freshness" => filtered.OrderByDescending(item => item.CollectedAt).ThenBy(item => item.Id),
            "status" => filtered.OrderBy(item => item.Status, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase),
            _ => filtered.OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id)
        };
        var materialized = filtered.ToList();
        var page = materialized.Skip(offset).Take(pageSize + 1).ToList();
        var hasMore = page.Count > pageSize;
        return new IdentityPageData(
            page.Take(pageSize).ToArray(),
            hasMore ? offset + pageSize : null,
            materialized.Count);
    }

    public async Task<IReadOnlyList<IdentityRelationshipData>> ListRelationshipsAsync(
        Guid tenantId,
        Guid objectId,
        CancellationToken cancellationToken)
    {
        var relationships = await context.ManagedRelationships.AsNoTracking()
            .Where(item => item.TenantId == tenantId
                && item.SourceObjectId == objectId
                && item.DeletedAt == null)
            .ToListAsync(cancellationToken);
        var targetIds = relationships.Select(item => item.TargetObjectId).Distinct().ToArray();
        var targets = await context.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == tenantId && targetIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        return relationships
            .Where(item => targets.ContainsKey(item.TargetObjectId))
            .OrderBy(item => item.RelationshipType, StringComparer.Ordinal)
            .ThenBy(item => item.ProjectionType, StringComparer.Ordinal)
            .ThenBy(item => targets[item.TargetObjectId].DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(item => new IdentityRelationshipData(item, targets[item.TargetObjectId]))
            .ToArray();
    }

    public async Task<IReadOnlyList<AuditEvent>> ListObjectActivityAsync(
        Guid tenantId,
        Guid objectId,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var targetId = objectId.ToString("D");
        var query = context.AuditEvents.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.TargetId == targetId);
        if (!context.Database.IsSqlite())
        {
            return await query
                .OrderByDescending(item => item.OccurredAt)
                .Take(pageSize)
                .ToArrayAsync(cancellationToken);
        }

        // SQLite (dev/test) kan DateTimeOffset niet sorteren; orden daar lokaal.
        var items = await query.ToListAsync(cancellationToken);
        return items.OrderByDescending(item => item.OccurredAt).Take(pageSize).ToArray();
    }

    public async Task<IReadOnlyList<ChangeRecord>> ListObjectChangesAsync(
        Guid tenantId,
        Guid objectId,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.ChangeRecords.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.TargetObjectId == objectId);
        if (!context.Database.IsSqlite())
        {
            return await query
                .OrderByDescending(item => item.CreatedAt)
                .Take(pageSize)
                .ToArrayAsync(cancellationToken);
        }

        // SQLite (dev/test) kan DateTimeOffset niet sorteren; orden daar lokaal.
        var items = await query.ToListAsync(cancellationToken);
        return items.OrderByDescending(item => item.CreatedAt).Take(pageSize).ToArray();
    }

    public Task<ActionPreview?> GetActionPreviewAsync(
        Guid tenantId,
        Guid previewId,
        CancellationToken cancellationToken) =>
        context.ActionPreviews.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Id == previewId,
            cancellationToken);

    public async Task UpsertLiveObjectAsync(
        Guid tenantId,
        string providerCode,
        ProviderInventoryObject providerObject,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existing = await context.ManagedObjects.SingleOrDefaultAsync(
            item => item.TenantId == tenantId
                && item.ProviderCode == providerCode
                && item.ObjectType == providerObject.ObjectType
                && item.ExternalId == providerObject.ExternalId,
            cancellationToken);
        if (existing is null)
        {
            existing = new ManagedObject
            {
                Id = DeterministicGuid.Create($"mcop:managed:{tenantId:D}:{providerCode}:{providerObject.ObjectType}:{providerObject.ExternalId}"),
                TenantId = tenantId,
                ProviderCode = providerCode,
                ExternalId = providerObject.ExternalId,
                ObjectType = providerObject.ObjectType,
                DisplayName = providerObject.DisplayName,
                Status = providerObject.Status,
                SourceOfAuthority = providerObject.SourceOfAuthority,
                PropertiesJson = "{}",
                InventoryVersion = 0
            };
            context.ManagedObjects.Add(existing);
        }

        ApplyProviderObject(await FreshnessMinutesAsync(cancellationToken), existing, providerObject, now);
        await context.SaveChangesAsync(cancellationToken);
        await SynchronizeLiveRelationshipsAsync(
            tenantId,
            providerCode,
            existing,
            providerObject.Relationships ?? [],
            now,
            cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
    }

    public Task<IdentityActionJobData?> ClaimNextIdentityActionJobAsync(
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => ClaimNextIdentityActionJobAsyncCoreAsync(workerId, now, token),
            cancellationToken);

    public Task RecoverInterruptedIdentityActionJobsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => RecoverInterruptedIdentityActionJobsAsyncCoreAsync(now, token),
            cancellationToken);

    public Task MarkIdentityActionProviderCallStartedAsync(
        Guid jobId,
        string leaseId,
        string capabilityCode,
        bool mutating,
        long liveProviderVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => MarkIdentityActionProviderCallStartedAsyncCoreAsync(jobId, leaseId, capabilityCode, mutating, liveProviderVersion, now, token),
            cancellationToken);

    public async Task HeartbeatIdentityActionJobAsync(
        Guid jobId,
        string leaseId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var job = await context.Jobs.SingleAsync(item => item.Id == jobId, cancellationToken);
        var validating = job.Status == "validating";
        VerifyInternalLease(job, leaseId, now, validating ? "validating" : "running");
        job.LeaseExpiresAt = now.Add(ActionJobLeaseDuration);
        job.ProgressJson = Serialize(new
        {
            phase = validating ? "validationReadbackInProgress" : "providerCallInProgress",
            percentage = validating ? 85 : 50,
            heartbeatAt = now,
            leaseExpiresAt = job.LeaseExpiresAt,
            validationAttempt = validating ? job.ValidationAttempts : (int?)null
        });
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task RequeueIdentityActionJobAsync(
        Guid jobId,
        string leaseId,
        string code,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var job = await context.Jobs.SingleAsync(item => item.Id == jobId, cancellationToken);
        VerifyInternalLease(job, leaseId, now, "leased");
        job.Status = "queued";
        job.NextAttemptAt = null;
        job.ProgressJson = Serialize(new { phase = "retryQueued", percentage = 10, code, job.Attempts });
        ClearActiveLease(job);
        var run = await context.ActionRuns.SingleAsync(item => item.Id == job.ActionRunId, cancellationToken);
        run.Status = "queued";
        var payload = Serialize(new { code, job.Attempts });
        context.JobEvents.Add(new JobEvent
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            Sequence = await NextJobSequenceAsync(job.Id, cancellationToken),
            Kind = "retry",
            PayloadJson = payload,
            PayloadHash = Hash(payload),
            OccurredAt = now
        });
        await context.SaveChangesAsync(cancellationToken);
    }

    public Task CompleteIdentityActionJobAsync(
        Guid jobId,
        string leaseId,
        ProviderIdentityActionResult result,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => CompleteIdentityActionJobAsyncCoreAsync(jobId, leaseId, result, now, token),
            cancellationToken);

    public Task CompleteIdentityActionValidationAsync(
        Guid jobId,
        string leaseId,
        ProviderIdentityActionValidationResult result,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => CompleteIdentityActionValidationAsyncCoreAsync(jobId, leaseId, result, now, token),
            cancellationToken);

    public Task DeferIdentityActionValidationAsync(
        Guid jobId,
        string leaseId,
        string code,
        string safeMessage,
        bool retryable,
        int? retryAfterSeconds,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => DeferIdentityActionValidationAsyncCoreAsync(jobId, leaseId, code, safeMessage, retryable, retryAfterSeconds, now, token),
            cancellationToken);

    public async Task FailIdentityActionJobAsync(
        Guid jobId,
        string leaseId,
        ProviderIdentityActionException error,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var job = await context.Jobs.SingleAsync(item => item.Id == jobId, cancellationToken);
        if (job.Status == "failed")
        {
            VerifyInternalCompletionIdentity(job, leaseId);
            return;
        }

        EnsureJobNotTerminal(job);
        VerifyInternalLease(job, leaseId, now, "leased");
        var run = await context.ActionRuns.SingleAsync(item => item.Id == job.ActionRunId, cancellationToken);
        job.Status = "failed";
        job.CompletedAt = now;
        job.LeaseExpiresAt = null;
        job.ProgressJson = Serialize(new { phase = "failed", percentage = 100, error.Code });
        run.Status = "failed";
        run.CompletedAt = now;
        run.TargetResultsJson = Serialize(new[]
        {
            new TargetResultDto(run.TargetId, "providerFailed", error.SafeMessage, [])
        });
        run.ValidationJson = Serialize(new { state = "notRun", reason = error.Code });
        context.AuditEvents.Add(CreateAudit(
            job.TenantId,
            run.ActorId,
            "ActionExecutionFailed",
            null,
            run.TargetId.ToString("D"),
            run.CorrelationId,
            error.SafeMessage,
            new { actionRunId = run.Id, jobId = job.Id, error.Code, error.Retryable },
            now));
        await context.SaveChangesAsync(cancellationToken);
    }

    public Task MarkIdentityActionOutcomeUnknownAsync(
        Guid jobId,
        string leaseId,
        string code,
        string safeMessage,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => MarkIdentityActionOutcomeUnknownAsyncCoreAsync(jobId, leaseId, code, safeMessage, now, token),
            cancellationToken);
}
