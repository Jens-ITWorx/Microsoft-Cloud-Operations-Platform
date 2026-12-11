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

public sealed partial class EfMcopStore(
    McopDbContext context,
    IActorContextAccessor actorAccessor,
    IConfiguration configuration) :
    IMcopStore,
    IProviderFoundationStore,
    IInventoryRunStore,
    IIdentityStore,
    ILicensingStore,
    IBulkLicensingStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Freshnessvenster wanneer niets is ingesteld.</summary>
    public const int DefaultFreshnessMinutes = 30;

    private int? freshnessMinutes;

    /// <summary>
    /// Hoe lang een verzamelde projectie als vers geldt. Eén keer per scope
    /// gelezen; een onleesbare of onbegrensde waarde valt terug op de default,
    /// zodat een kapotte instelling nooit oude gegevens vers kan laten lijken.
    /// </summary>
    private async Task<int> FreshnessMinutesAsync(CancellationToken cancellationToken)
    {
        if (freshnessMinutes is { } cached)
        {
            return cached;
        }

        var configurationJson = await context.PlatformSetupStates.AsNoTracking()
            .Select(item => item.ConfigurationJson)
            .FirstOrDefaultAsync(cancellationToken);
        freshnessMinutes = ReadFreshnessMinutes(configurationJson);
        return freshnessMinutes.Value;
    }

    private static int ReadFreshnessMinutes(string? configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson))
        {
            return DefaultFreshnessMinutes;
        }

        try
        {
            using var document = JsonDocument.Parse(configurationJson);
            return document.RootElement.TryGetProperty("freshnessMinutes", out var value)
                && value.TryGetInt32(out var minutes)
                && minutes is >= 5 and <= 1440
                    ? minutes
                    : DefaultFreshnessMinutes;
        }
        catch (JsonException)
        {
            return DefaultFreshnessMinutes;
        }
    }
    private static readonly TimeSpan ActionJobLeaseDuration = TimeSpan.FromMinutes(2);
    private const int MaximumActionJobAttempts = 3;
    private static long nonceCleanupCounter;

    public async Task<SessionData> GetSessionAsync(
        Guid actorId,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var user = await context.PlatformUsers
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == actorId, cancellationToken)
            ?? throw Problem(401, "session.notFound", "Sessie niet gevonden", "Meld opnieuw aan.");
        var tenantId = user.TenantId;
        ActorContext? requestActor = null;
        try
        {
            requestActor = actorAccessor.Current;
        }
        catch (InvalidOperationException)
        {
            // Background work supplies an ambient actor only where tenant context is required.
        }

        if (requestActor?.PlatformUserId == actorId
            && requestActor.PlatformSessionId is { } sessionId)
        {
            var activeSession = await context.PlatformSessions
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    item => item.Id == sessionId
                        && item.ActorId == actorId
                        && item.RevokedAt == null,
                    cancellationToken)
                ?? throw Problem(401, "session.notFound", "Sessie niet gevonden", "Meld opnieuw aan.");
            if (activeSession.IdleExpiresAt <= now || activeSession.AbsoluteExpiresAt <= now)
            {
                throw Problem(401, "session.notFound", "Sessie niet gevonden", "Meld opnieuw aan.");
            }
            tenantId = activeSession.TenantId;
        }

        var tenant = await context.Tenants
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == tenantId && item.Status == "active",
                cancellationToken)
            ?? throw Problem(
                403,
                "tenancy.activeContextDenied",
                "Actieve tenantcontext geweigerd",
                "De actieve tenant is niet beschikbaar.");
        var grant = await context.TenantAccessGrants
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.ActorId == actorId
                    && item.TenantId == tenantId
                    && item.Status == "active",
                cancellationToken);
        if (grant is null
            || grant.CustomerApprovedAt is null
            || grant.ExpiresAt is { } grantExpiresAt && grantExpiresAt <= now)
        {
            throw Problem(
                403,
                "tenancy.activeContextDenied",
                "Actieve tenantcontext geweigerd",
                "De actieve tenantgrant is verlopen of ingetrokken.");
        }

        var grantScope = TenantGrantAuthorization.Parse(grant);
        var capabilityCandidates = await context.Capabilities
            .AsNoTracking()
            .Where(item => item.TenantId == tenant.Id
                && item.ActorId == actorId)
            .OrderBy(item => item.Code)
            .ToListAsync(cancellationToken);
        var capabilities = capabilityCandidates
            .Where(item => item.ValidUntil is { } validUntil && validUntil > now)
            .ToArray();
        return new SessionData(tenant, user, capabilities, grantScope);
    }

    public Task<Tenant> GetTenantAsync(Guid tenantId, CancellationToken cancellationToken) =>
        context.Tenants.AsNoTracking().SingleAsync(item => item.Id == tenantId, cancellationToken);


    public async Task SetModeAsync(
        Guid tenantId,
        string mode,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        if (mode == "change")
        {
            var actionScopes = auditEvent.ActorId is { } actorId
                ? await GetTenantActionScopesAsync(tenantId, actorId, cancellationToken)
                : [];
            if (!actionScopes.Contains("execute", StringComparer.Ordinal))
            {
                throw Problem(
                    403,
                    "tenancy.executeScopeRequired",
                    "Change-mode geweigerd",
                    "De actieve tenantgrant bevat geen execute-scope; een platformrol is niet voldoende.");
            }
        }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var tenant = await context.Tenants.SingleAsync(item => item.Id == tenantId, cancellationToken);
        tenant.Mode = mode;
        tenant.ConcurrencyVersion++;
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ManagedObject>> SearchAsync(
        Guid tenantId,
        string query,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var source = context.ManagedObjects
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.DeletedAt == null);
        if (query == "*")
        {
            return await source
                .OrderBy(item => item.DisplayName)
                .Take(pageSize)
                .ToListAsync(cancellationToken);
        }

        List<ManagedObject> exactMatches;
        if (Guid.TryParse(query, out var exactId))
        {
            exactMatches = await source
                .Where(item => item.Id == exactId)
                .Take(pageSize)
                .ToListAsync(cancellationToken);
        }
        else if (query.Contains('@', StringComparison.Ordinal))
        {
            exactMatches = await source
                .Where(item => item.CanonicalName == query)
                .Take(pageSize)
                .ToListAsync(cancellationToken);
        }
        else
        {
            exactMatches = await source
                .Where(item => item.ExternalId == query)
                .Take(pageSize)
                .ToListAsync(cancellationToken);
            if (exactMatches.Count == 0)
            {
                exactMatches = await source
                    .Where(item => item.DisplayName == query)
                    .Take(pageSize)
                    .ToListAsync(cancellationToken);
            }

            if (exactMatches.Count == 0)
            {
                exactMatches = await source
                    .Where(item => item.CanonicalName == query)
                    .Take(pageSize)
                    .ToListAsync(cancellationToken);
            }
        }

        if (exactMatches.Count > 0)
        {
            return exactMatches;
        }

        var normalized = query.ToLowerInvariant();
        return await source
            .Where(item => EF.Functions.Like(item.SearchDocument, $"%{normalized}%"))
            .OrderBy(item => item.DisplayName)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
    }

    public Task<ManagedObject?> GetObjectAsync(
        Guid tenantId,
        Guid objectId,
        CancellationToken cancellationToken) =>
        context.ManagedObjects
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.Id == objectId,
                cancellationToken);

    public async Task<CapabilityEvidence?> GetCapabilityAsync(
        Guid tenantId,
        Guid actorId,
        string capability,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var candidate = await context.Capabilities
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId
                    && item.ActorId == actorId
                    && item.Code == capability,
                cancellationToken);
        return candidate?.ValidUntil is { } validUntil && validUntil > now
            ? candidate
            : null;
    }

    public async Task<string?> GetProtectionLevelAsync(
        Guid tenantId,
        Guid objectId,
        string actionCode,
        CancellationToken cancellationToken)
    {
        var rule = await context.ProtectedObjects
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.ObjectId == objectId,
                cancellationToken);
        if (rule is null)
        {
            return null;
        }

        var blockedActions = JsonSerializer.Deserialize<string[]>(rule.BlockedActionsJson, JsonOptions)
            ?? Array.Empty<string>();
        return blockedActions.Contains(actionCode, StringComparer.Ordinal)
            ? rule.ProtectionLevel
            : null;
    }

    public async Task<MockProviderUser?> RefreshUserFromProviderAsync(
        Guid tenantId,
        Guid objectId,
        CancellationToken cancellationToken)
    {
        var provider = await context.MockProviderUsers.SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.ObjectId == objectId,
            cancellationToken);
        if (provider is null)
        {
            return null;
        }

        var managed = await context.ManagedObjects.SingleAsync(
            item => item.TenantId == tenantId && item.Id == objectId,
            cancellationToken);
        managed.AccountEnabled = provider.AccountEnabled;
        managed.Status = provider.AccountEnabled ? "active" : "disabled";
        managed.ProviderVersion = provider.Version;
        managed.InventoryVersion++;
        managed.CollectedAt = DateTimeOffset.UtcNow;
        managed.FreshUntil = managed.CollectedAt.AddMinutes(await FreshnessMinutesAsync(cancellationToken));
        await context.SaveChangesAsync(cancellationToken);
        return provider;
    }

    public async Task SavePreviewAsync(
        ActionPreview preview,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        context.ActionPreviews.Add(preview);
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<PreviewData?> GetPreviewDataAsync(
        Guid tenantId,
        Guid previewId,
        CancellationToken cancellationToken)
    {
        var preview = await context.ActionPreviews
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.Id == previewId,
                cancellationToken);
        if (preview is null)
        {
            return null;
        }

        var target = await context.ManagedObjects
            .AsNoTracking()
            .SingleAsync(
                item => item.TenantId == tenantId && item.Id == preview.TargetId,
                cancellationToken);
        var provider = await context.MockProviderUsers
            .AsNoTracking()
            .SingleAsync(
                item => item.TenantId == tenantId && item.ObjectId == preview.TargetId,
                cancellationToken);
        var protection = await GetProtectionLevelAsync(
            tenantId,
            target.Id,
            preview.ActionCode,
            cancellationToken);
        return new PreviewData(preview, target, provider, protection);
    }

    public async Task MarkPreviewStaleAsync(
        Guid previewId,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var preview = await context.ActionPreviews.SingleAsync(
            item => item.Id == previewId,
            cancellationToken);
        if (preview.Status == "ready")
        {
            preview.Status = "stale";
        }

        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RecordBlockedExecuteAsync(
        Guid previewId,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        _ = await context.ActionPreviews
            .AsNoTracking()
            .SingleAsync(item => item.Id == previewId, cancellationToken);
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
    }

    public Task<ActionRun?> FindActionRunByIdempotencyAsync(
        Guid tenantId,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        context.ActionRuns
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.IdempotencyKey == idempotencyKey,
                cancellationToken);

    public Task CommitActionAsync(
        ActionCommit commit,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => CommitActionAsyncCoreAsync(commit, token),
            cancellationToken);

    private async Task CommitActionAsyncCoreAsync(
        ActionCommit commit,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var preview = await context.ActionPreviews.SingleAsync(
            item => item.Id == commit.Preview.Id,
            cancellationToken);
        if (preview.Status != "ready" || preview.ConsumedAt is not null)
        {
            throw Problem(
                409,
                "preview.alreadyConsumed",
                "Preview niet meer beschikbaar",
                "Maak een nieuwe preview.");
        }

        preview.Status = "consumed";
        preview.ConsumedAt = commit.Confirmation.ConfirmedAt;
        context.ActionConfirmations.Add(commit.Confirmation);
        context.ActionRuns.Add(commit.Run);
        context.Jobs.Add(commit.Job);
        context.AuditEvents.AddRange(commit.AuditEvents);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<ActionRun?> GetActionRunAsync(
        Guid tenantId,
        Guid actionRunId,
        CancellationToken cancellationToken) =>
        context.ActionRuns
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.Id == actionRunId,
                cancellationToken);

    public Task<Job?> GetJobAsync(
        Guid tenantId,
        Guid jobId,
        CancellationToken cancellationToken) =>
        context.Jobs
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.Id == jobId,
                cancellationToken);

    public async Task<IReadOnlyList<Job>> ListJobsAsync(
        Guid tenantId,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.Jobs
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId);
        if (context.Database.IsSqlite())
        {
            return (await query.ToListAsync(cancellationToken))
                .OrderByDescending(item => item.CreatedAt)
                .Take(pageSize)
                .ToList();
        }

        return await query
            .OrderByDescending(item => item.CreatedAt)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AuditEvent>> ListAuditEventsAsync(
        Guid tenantId,
        string? correlationId,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.AuditEvents
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            query = query.Where(item => item.CorrelationId == correlationId);
        }

        if (context.Database.IsSqlite())
        {
            return (await query.ToListAsync(cancellationToken))
                .OrderByDescending(item => item.OccurredAt)
                .Take(pageSize)
                .ToList();
        }

        return await query
            .OrderByDescending(item => item.OccurredAt)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ChangeRecord>> ListChangeRecordsAsync(
        Guid tenantId,
        string? correlationId,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.ChangeRecords
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            query = query.Where(item => item.CorrelationId == correlationId);
        }

        if (context.Database.IsSqlite())
        {
            return (await query.ToListAsync(cancellationToken))
                .OrderByDescending(item => item.CreatedAt)
                .Take(pageSize)
                .ToList();
        }

        return await query
            .OrderByDescending(item => item.CreatedAt)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkerInstance>> ListWorkersAsync(
        Guid tenantId,
        CancellationToken cancellationToken) =>
        await context.WorkerInstances
            .AsNoTracking()
            .Where(item => context.WorkerTenantAssignments.Any(assignment =>
                assignment.WorkerId == item.WorkerId
                && assignment.TenantId == tenantId
                && assignment.Active))
            .OrderBy(item => item.WorkerId)
            .ToListAsync(cancellationToken);

    public async Task<bool> TryUseWorkerNonceAsync(
        string workerId,
        string nonce,
        DateTimeOffset usedAt,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref nonceCleanupCounter) % 128 == 0)
        {
            if (context.Database.IsSqlite())
            {
                var expiredNonces = (await context.WorkerNonces.ToListAsync(cancellationToken))
                    .Where(item => item.ExpiresAt < usedAt)
                    .ToList();
                context.WorkerNonces.RemoveRange(expiredNonces);
            }
            else
            {
                await context.WorkerNonces
                    .Where(item => item.ExpiresAt < usedAt)
                    .ExecuteDeleteAsync(cancellationToken);
            }
        }

        context.WorkerNonces.Add(new WorkerNonce
        {
            Nonce = nonce,
            WorkerId = workerId,
            UsedAt = usedAt,
            ExpiresAt = expiresAt
        });
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            context.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task RegisterWorkerAsync(
        WorkerRegistrationRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var instance = await context.WorkerInstances.SingleOrDefaultAsync(
            item => item.WorkerId == request.WorkerId,
            cancellationToken);
        if (instance is null)
        {
            instance = new WorkerInstance
            {
                WorkerId = request.WorkerId,
                Status = "healthy",
                ImageDigest = request.ImageDigest,
                CatalogHash = request.CatalogHash,
                ModuleLockHash = request.ModuleLockHash,
                OperationsJson = "[]"
            };
            context.WorkerInstances.Add(instance);
        }

        instance.InstanceId = request.InstanceId;
        instance.Status = "healthy";
        instance.ImageDigest = request.ImageDigest;
        instance.CatalogHash = request.CatalogHash;
        instance.ModuleLockHash = request.ModuleLockHash;
        instance.OperationsJson = Serialize(request.Operations);
        instance.FreeSlots = request.MaxConcurrency;
        instance.LastHeartbeatAt = now;
        await EnsureMockWorkerAssignmentsAsync(
            instance,
            request.Operations,
            now,
            cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task HeartbeatWorkerAsync(
        string workerId,
        WorkerHeartbeatRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var instance = await context.WorkerInstances.SingleOrDefaultAsync(
            item => item.WorkerId == workerId,
            cancellationToken)
            ?? throw Problem(409, "worker.notRegistered", "Worker niet geregistreerd", "Registreer de worker opnieuw.");
        if (instance.InstanceId != request.InstanceId
            || !string.Equals(instance.CatalogHash, request.CatalogHash, StringComparison.Ordinal)
            || !string.Equals(instance.ModuleLockHash, request.ModuleLockHash, StringComparison.Ordinal))
        {
            throw Problem(409, "worker.identityMismatch", "Workeridentiteit gewijzigd", "Registreer de worker opnieuw.");
        }

        instance.Status = request.Status == "draining" ? "degraded" : request.Status;
        instance.FreeSlots = request.FreeSlots;
        instance.LastHeartbeatAt = now;
        await context.SaveChangesAsync(cancellationToken);
    }

    private async Task EnsureMockWorkerAssignmentsAsync(
        WorkerInstance instance,
        IReadOnlyList<SupportedOperationDto> operations,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(
                configuration["MCOP_PROFILE"],
                "mock",
                StringComparison.OrdinalIgnoreCase)
            || !await context.Tenants.AnyAsync(
                item => item.Id == McopConstants.MockTenantId,
                cancellationToken))
        {
            return;
        }

        foreach (var provider in operations
                     .Select(item => item.Provider)
                     .Distinct(StringComparer.Ordinal))
        {
            var assignmentId = DeterministicGuid.Create(
                $"mcop:worker-assignment:{instance.WorkerId}:{McopConstants.MockTenantId:D}:{provider}");
            if (await context.WorkerTenantAssignments.AnyAsync(
                    item => item.Id == assignmentId,
                    cancellationToken))
            {
                continue;
            }

            context.WorkerTenantAssignments.Add(new WorkerTenantAssignment
            {
                Id = assignmentId,
                WorkerId = instance.WorkerId,
                TenantId = McopConstants.MockTenantId,
                ZoneCode = "public-control",
                ProviderCode = provider,
                OperationsJson = Serialize(
                    operations
                        .Where(item => item.Provider == provider)
                        .Select(item => item.Code)
                        .Distinct()
                        .ToArray()),
                Active = true,
                CreatedAt = now
            });
        }
    }

    private async Task RecoverExpiredExternalJobLeasesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var active = await context.Jobs
            .Where(item => item.JobType == "providerOperation"
                 && (item.Status == "leased"
                     || item.Status == "running"
                     || item.Status == "cancelRequested")
                && item.LeaseExpiresAt != null)
            .ToListAsync(cancellationToken);
        foreach (var job in active.Where(item => item.LeaseExpiresAt <= now))
        {
            var run = await context.ActionRuns.SingleAsync(
                item => item.Id == job.ActionRunId,
                cancellationToken);
            if (job.Status == "leased" && job.Attempts < MaximumActionJobAttempts)
            {
                job.Status = "queued";
                job.ProgressJson = Serialize(new
                {
                    phase = "recoveredBeforeProviderCall",
                    percentage = 0,
                    recoveredAt = now,
                    job.Attempts
                });
                ClearActiveLease(job);
                run.Status = "queued";
                context.AuditEvents.Add(CreateAudit(
                    job.TenantId,
                    run.ActorId,
                    "JobLeaseExpiredBeforeExecution",
                    null,
                    run.TargetId.ToString("D"),
                    run.CorrelationId,
                    "De verlopen external-workerlease is vóór uitvoering veilig herqueued.",
                    new { actionRunId = run.Id, jobId = job.Id, job.Attempts },
                    now));
                continue;
            }

            if (job.Status == "leased")
            {
                MarkIdentityPreExecutionRecoveryExhausted(job, run, now);
                context.AuditEvents.Add(CreateAudit(
                    job.TenantId,
                    run.ActorId,
                    "JobRecoveryExhausted",
                    null,
                    run.TargetId.ToString("D"),
                    run.CorrelationId,
                    "De external-workerjob bereikte de retrygrens vóór provideruitvoering.",
                    new { actionRunId = run.Id, jobId = job.Id, job.Attempts },
                    now));
                continue;
            }

            MarkIdentityOutcomeUnknown(
                job,
                run,
                "externalWorkerOutcomeUnknown",
                "De external-workerlease verliep nadat provideruitvoering mogelijk gestart was; automatische herhaling is geblokkeerd.",
                now);
            var outcomePayload = Serialize(new
            {
                code = "externalWorkerOutcomeUnknown",
                providerCallWasStarted = true,
                recovery = "manualValidationRequired"
            });
            context.JobEvents.Add(new JobEvent
            {
                Id = Guid.NewGuid(),
                JobId = job.Id,
                Sequence = await NextJobSequenceAsync(job.Id, cancellationToken),
                Kind = "error",
                PayloadJson = outcomePayload,
                PayloadHash = Hash(outcomePayload),
                OccurredAt = now
            });
            context.AuditEvents.Add(CreateAudit(
                job.TenantId,
                run.ActorId,
                "ActionOutcomeUnknown",
                null,
                run.TargetId.ToString("D"),
                run.CorrelationId,
                "External-workeruitkomst is onbekend; handmatige validatie is vereist.",
                new
                {
                    actionRunId = run.Id,
                    jobId = job.Id,
                    code = "externalWorkerOutcomeUnknown",
                    providerCallWasStarted = true
                },
                now));
        }

        if (active.Any(item => item.LeaseExpiresAt is null || item.LeaseExpiresAt <= now))
        {
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    public Task<JobClaimData?> ClaimJobAsync(
        JobClaimRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => ClaimJobAsyncCoreAsync(request, now, token),
            cancellationToken);

    private async Task<JobClaimData?> ClaimJobAsyncCoreAsync(
        JobClaimRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var worker = await context.WorkerInstances.SingleOrDefaultAsync(
            item => item.WorkerId == request.WorkerId,
            cancellationToken)
            ?? throw Problem(409, "worker.notRegistered", "Worker niet geregistreerd", "Registreer de worker eerst.");
        if (worker.InstanceId != request.InstanceId)
        {
            throw Problem(409, "worker.instanceMismatch", "Workerinstance gewijzigd", "Registreer opnieuw.");
        }

        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        await RecoverExpiredExternalJobLeasesAsync(now, cancellationToken);
        var supported = request.SupportedOperations
            .Select(item => $"{item.Code}|{item.Version}|{item.Provider}")
            .ToHashSet(StringComparer.Ordinal);
        var workerAssignments = await context.WorkerTenantAssignments
            .AsNoTracking()
            .Where(item => item.WorkerId == request.WorkerId && item.Active)
            .ToListAsync(cancellationToken);
        var allowedAssignments = workerAssignments
            .Select(item => new
            {
                item.TenantId,
                item.ProviderCode,
                Operations = DeserializeStringArray(item.OperationsJson)
            })
            .ToArray();
        List<Job> candidates;
        if (context.Database.IsSqlite())
        {
            // SQLite cannot translate DateTimeOffset ordering. This provider is limited to
            // development and tests, where the queued set is intentionally small.
            candidates = (await context.Jobs
                    .Where(item => item.Status == "queued")
                    .ToListAsync(cancellationToken))
                .OrderBy(item => item.CreatedAt)
                .Take(20)
                .ToList();
        }
        else
        {
            candidates = await context.Jobs
                .Where(item => item.Status == "queued")
                .OrderBy(item => item.CreatedAt)
                .Take(20)
                .ToListAsync(cancellationToken);
        }
        var job = candidates.FirstOrDefault(item =>
            supported.Contains($"{item.OperationCode}|{item.OperationVersion}|{item.Provider}")
            && allowedAssignments.Any(assignment =>
                assignment.TenantId == item.TenantId
                && (assignment.ProviderCode == "*" || assignment.ProviderCode == item.Provider)
                && (assignment.Operations.Contains("*", StringComparer.Ordinal)
                    || assignment.Operations.Contains(item.OperationCode, StringComparer.Ordinal))));
        if (job is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var grant = Base64Url(RandomNumberGenerator.GetBytes(32));
        job.Status = "leased";
        job.Attempts++;
        job.LeaseId = Guid.NewGuid().ToString("N");
        job.LeaseExpiresAt = now.AddMinutes(2);
        job.ExecutionGrantHash = Hash(grant);
        job.WorkerId = request.WorkerId;
        job.ProgressJson = Serialize(new
        {
            phase = "leased",
            percentage = 5,
            leasedAt = now,
            leaseExpiresAt = job.LeaseExpiresAt
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var tenant = await context.Tenants
            .AsNoTracking()
            .SingleAsync(item => item.Id == job.TenantId, cancellationToken);
        return new JobClaimData(job, tenant, job.LeaseId, grant, job.LeaseExpiresAt.Value);
    }

    public async Task HeartbeatJobAsync(
        Guid jobId,
        JobHeartbeatRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var job = await context.Jobs.SingleOrDefaultAsync(item => item.Id == jobId, cancellationToken)
            ?? throw Problem(409, "job.notFound", "Job niet gevonden", "De lease is niet geldig.");
        VerifyLease(job, request.LeaseId, request.ExecutionGrant, now);
        var run = await context.ActionRuns.SingleAsync(
            item => item.Id == job.ActionRunId,
            cancellationToken);
        if (job.Status == "leased")
        {
            var preview = await context.ActionPreviews.SingleAsync(
                item => item.Id == run.PreviewId,
                cancellationToken);
            var target = await context.ManagedObjects.SingleAsync(
                item => item.TenantId == job.TenantId && item.Id == run.TargetId,
                cancellationToken);
            await EnsureDisableUserExternalExecutionAuthorizedAsync(
                job,
                run,
                preview,
                target,
                now,
                cancellationToken);
            run.Status = "running";
            context.AuditEvents.Add(CreateAudit(
                job.TenantId,
                run.ActorId,
                "ActionPreExecutionAuthorized",
                target.ObjectType,
                target.Id.ToString("D"),
                run.CorrelationId,
                "De external-workerjob is vlak vóór uitvoering opnieuw fail-closed geautoriseerd.",
                new
                {
                    actionRunId = run.Id,
                    jobId = job.Id,
                    capabilityCode = McopConstants.DisableUserCapability,
                    mutating = true
                },
                now));
        }

        job.Status = run.Status == "cancelRequested" ? "cancelRequested" : "running";
        job.ProgressJson = Serialize(request.Progress);
        job.LeaseExpiresAt = now.AddMinutes(2);
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task AppendJobEventAsync(
        Guid jobId,
        WorkerEventRequest request,
        CancellationToken cancellationToken)
    {
        var job = await context.Jobs.SingleOrDefaultAsync(item => item.Id == jobId, cancellationToken)
            ?? throw Problem(409, "job.notFound", "Job niet gevonden", "De lease is niet geldig.");
        VerifyLease(job, request.LeaseId, request.ExecutionGrant, DateTimeOffset.UtcNow);
        var expectedSequence = (await context.JobEvents
            .Where(item => item.JobId == jobId)
            .MaxAsync(item => (int?)item.Sequence, cancellationToken) ?? 0) + 1;
        if (request.Sequence != expectedSequence)
        {
            throw Problem(
                409,
                "worker.eventSequence",
                "Workereventvolgorde geweigerd",
                "Events moeten een monotone sequence volgen.");
        }

        var payloadJson = Serialize(request.Payload);
        var hash = Hash(payloadJson);
        if (request.PayloadHash is not null
            && !string.Equals(request.PayloadHash, hash, StringComparison.OrdinalIgnoreCase))
        {
            throw Problem(400, "worker.payloadHash", "Payloadhash ongeldig", "Het event is niet integer.");
        }

        context.JobEvents.Add(new JobEvent
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            Sequence = request.Sequence,
            Kind = request.Kind,
            PayloadJson = payloadJson,
            PayloadHash = hash,
            OccurredAt = request.Timestamp
        });
        await context.SaveChangesAsync(cancellationToken);
    }

    public Task CompleteDisableUserJobAsync(
        Guid jobId,
        JobCompletionRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => CompleteDisableUserJobAsyncCoreAsync(jobId, request, now, token),
            cancellationToken);

    private async Task CompleteDisableUserJobAsyncCoreAsync(
        Guid jobId,
        JobCompletionRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var job = await context.Jobs.SingleOrDefaultAsync(item => item.Id == jobId, cancellationToken)
            ?? throw Problem(409, "job.notFound", "Job niet gevonden", "De lease is niet geldig.");
        if (job.Status == "succeeded")
        {
            VerifyTerminalLeaseIdentity(job, request.LeaseId, request.ExecutionGrant);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        if (job.Status == "cancelled" && request.Status == "cancelled")
        {
            VerifyTerminalLeaseIdentity(job, request.LeaseId, request.ExecutionGrant);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        EnsureJobNotTerminal(job);
        VerifyLease(job, request.LeaseId, request.ExecutionGrant, now);
        if (job.OperationCode != McopConstants.MockDisableUserOperationCode
            || job.OperationVersion != McopConstants.MockDisableUserOperationVersion)
        {
            throw Problem(409, "worker.operationMismatch", "Operation geweigerd", "De joboperation is niet allowlisted.");
        }

        var run = await context.ActionRuns.SingleAsync(
            item => item.Id == job.ActionRunId,
            cancellationToken);
        if (request.Status == "cancelled")
        {
            if (job.Status != "cancelRequested" && run.Status != "cancelRequested")
            {
                throw Problem(
                    409,
                    "job.cancellationNotRequested",
                    "Cancellation geweigerd",
                    "De worker kan alleen een eerder aangevraagde cancellation bevestigen.");
            }

            job.Status = "cancelled";
            job.CompletedAt = now;
            job.LeaseExpiresAt = null;
            job.ProgressJson = Serialize(new
            {
                phase = "cancelledBeforeProviderCall",
                percentage = 100,
                cancelledAt = now,
                providerCallWasStarted = false
            });
            run.Status = "cancelled";
            run.CompletedAt = now;
            run.TargetResultsJson = Serialize(new[]
            {
                new TargetResultDto(
                    run.TargetId,
                    "cancelled",
                    "De worker stopte vóór de providerwrite.",
                    [])
            });
            run.ValidationJson = Serialize(new
            {
                state = "notRun",
                reason = "cancelledBeforeProviderCall"
            });
            context.AuditEvents.Add(CreateAudit(
                job.TenantId,
                run.ActorId,
                "ActionCancelled",
                "identity.user",
                run.TargetId.ToString("D"),
                run.CorrelationId,
                "De external-workerjob is vóór de providerwrite geannuleerd.",
                new { actionRunId = run.Id, jobId = job.Id, providerCallWasStarted = false },
                now));
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var targetId = request.Result["targetId"].GetGuid();
        if (run.TargetId != targetId)
        {
            throw Problem(409, "worker.targetMismatch", "Doelobject geweigerd", "Workerresultaat hoort bij een ander object.");
        }

        var provider = await context.MockProviderUsers.SingleAsync(
            item => item.ObjectId == targetId && item.TenantId == job.TenantId,
            cancellationToken);
        var managed = await context.ManagedObjects.SingleAsync(
            item => item.Id == targetId && item.TenantId == job.TenantId,
            cancellationToken);
        var preview = await context.ActionPreviews.SingleAsync(
            item => item.Id == run.PreviewId,
            cancellationToken);
        await EnsureDisableUserExternalExecutionAuthorizedAsync(
            job,
            run,
            preview,
            managed,
            now,
            cancellationToken);
        using var parameters = JsonDocument.Parse(job.ParametersJson);
        var expectedVersion = parameters.RootElement.GetProperty("expectedProviderVersion").GetInt64();
        if (provider.Version != expectedVersion && provider.AccountEnabled)
        {
            throw Problem(
                409,
                "provider.concurrentChange",
                "Providerstate gewijzigd",
                "De providerstate veranderde na het queuen; de write is niet toegepast.");
        }

        var beforeEnabled = provider.AccountEnabled;
        var noOp = !beforeEnabled;
        var workerStatus = request.Result["status"].GetString();
        if (workerStatus == "noOp" && !noOp)
        {
            throw Problem(
                400,
                "worker.noOpMismatch",
                "Workerresultaat inconsistent",
                "De worker meldde no-op terwijl een wijziging vereist is.");
        }

        if (!noOp)
        {
            provider.AccountEnabled = false;
            provider.Version++;
            provider.LastChangedAt = now;
        }

        managed.AccountEnabled = false;
        managed.Status = "disabled";
        managed.ProviderVersion = provider.Version;
        managed.InventoryVersion++;
        managed.CollectedAt = now;
        managed.FreshUntil = now.AddMinutes(await FreshnessMinutesAsync(cancellationToken));

        job.Status = "succeeded";
        job.ProgressJson = Serialize(new { phase = "validated", percentage = 100 });
        job.CompletedAt = now;
        job.LeaseExpiresAt = null;
        run.Status = "succeeded";
        run.TargetResultsJson = Serialize(new[]
        {
            new TargetResultDto(
                targetId,
                noOp ? "noOp" : "succeeded",
                noOp
                    ? "De aanmelding was al geblokkeerd; geen providerwrite nodig."
                    : "De mockprovider heeft de aanmelding geblokkeerd en live validatie is geslaagd.",
                request.ProviderRequestIds)
        });
        run.ValidationJson = Serialize(new
        {
            state = "succeeded",
            assertion = "accountEnabled == false",
            observed = new { accountEnabled = provider.AccountEnabled, providerVersion = provider.Version },
            validatedAt = now
        });
        run.CompletedAt = now;

        var nextSequence = (await context.JobEvents
            .Where(item => item.JobId == job.Id)
            .MaxAsync(item => (int?)item.Sequence, cancellationToken) ?? 0) + 1;
        var resultPayload = Serialize(new
        {
            status = noOp ? "noOp" : "succeeded",
            targetId,
            accountEnabled = false,
            validation = "succeeded"
        });
        context.JobEvents.Add(new JobEvent
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            Sequence = nextSequence,
            Kind = "result",
            PayloadJson = resultPayload,
            PayloadHash = Hash(resultPayload),
            OccurredAt = now
        });

        context.ChangeRecords.Add(new ChangeRecord
        {
            Id = Guid.NewGuid(),
            TenantId = job.TenantId,
            ActorId = run.ActorId,
            ActionRunId = run.Id,
            TargetObjectId = targetId,
            ActionCode = run.ActionCode,
            Risk = "medium",
            BeforeStateJson = Serialize(new { accountEnabled = beforeEnabled, providerVersion = expectedVersion }),
            ProposedStateJson = Serialize(new { accountEnabled = false }),
            AfterStateJson = Serialize(new { accountEnabled = provider.AccountEnabled, providerVersion = provider.Version }),
            ExecutionResult = noOp ? "noOp" : "succeeded",
            ValidationResult = "succeeded",
            CorrelationId = run.CorrelationId,
            CreatedAt = now
        });
        context.AuditEvents.AddRange(
            CreateAudit(
                job.TenantId,
                run.ActorId,
                "ActionExecuted",
                "identity.user",
                targetId.ToString("D"),
                run.CorrelationId,
                noOp ? "ACT-USER-001 veilig als no-op uitgevoerd." : "ACT-USER-001 door typed mockworker uitgevoerd.",
                new
                {
                    actionRunId = run.Id,
                    jobId = job.Id,
                    job.OperationCode,
                    executionResult = noOp ? "noOp" : "succeeded",
                    request.ProviderRequestIds
                },
                now),
            CreateAudit(
                job.TenantId,
                run.ActorId,
                "ActionValidated",
                "identity.user",
                targetId.ToString("D"),
                run.CorrelationId,
                "Live mockvalidatie bevestigt accountEnabled == false.",
                new
                {
                    actionRunId = run.Id,
                    jobId = job.Id,
                    accountEnabled = provider.AccountEnabled,
                    providerVersion = provider.Version
                },
                now));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task FailJobAsync(
        Guid jobId,
        JobFailureRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var job = await context.Jobs.SingleOrDefaultAsync(item => item.Id == jobId, cancellationToken)
            ?? throw Problem(409, "job.notFound", "Job niet gevonden", "De lease is niet geldig.");
        if (job.Status == "failed")
        {
            VerifyTerminalLeaseIdentity(job, request.LeaseId, request.ExecutionGrant);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        EnsureJobNotTerminal(job);
        VerifyLease(job, request.LeaseId, request.ExecutionGrant, now);
        var run = await context.ActionRuns.SingleAsync(item => item.Id == job.ActionRunId, cancellationToken);
        job.Status = "failed";
        job.CompletedAt = now;
        job.LeaseExpiresAt = null;
        job.ProgressJson = Serialize(new { phase = "failed", percentage = 100, code = request.Error.Code });
        run.Status = "failed";
        run.TargetResultsJson = Serialize(new[]
        {
            new TargetResultDto(
                run.TargetId,
                "providerFailed",
                request.Error.SafeMessage,
                request.ProviderRequestIds)
        });
        run.ValidationJson = Serialize(new { state = "notRun", reason = request.Error.Code });
        run.CompletedAt = now;
        context.AuditEvents.Add(CreateAudit(
            job.TenantId,
            run.ActorId,
            "ActionExecutionFailed",
            "identity.user",
            run.TargetId.ToString("D"),
            run.CorrelationId,
            request.Error.SafeMessage,
            new { actionRunId = run.Id, jobId = job.Id, request.Error.Code, request.Error.Category },
            now));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RequestActionRunCancellationAsync(
        Guid tenantId,
        Guid actionRunId,
        DateTimeOffset requestedAt,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var run = await context.ActionRuns.SingleAsync(
            item => item.TenantId == tenantId && item.Id == actionRunId,
            cancellationToken);
        run.Status = "cancelRequested";
        var job = await context.Jobs.SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.ActionRunId == actionRunId,
            cancellationToken);
        // Een geleasede of lopende job leest de aanvraag zelf op zijn eigen
        // cancellationpunt; een nog niet geclaimde job krijgt de markering hier,
        // zodat de claim er niet ongemerkt langs kan lopen.
        if (job is not null && job.Status is "queued" or "leased" or "running")
        {
            job.Status = "cancelRequested";
        }

        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RetryActionRunValidationAsync(
        Guid tenantId,
        Guid actionRunId,
        DateTimeOffset requestedAt,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var run = await context.ActionRuns.SingleAsync(
            item => item.TenantId == tenantId && item.Id == actionRunId,
            cancellationToken);
        var job = await context.Jobs.SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.ActionRunId == actionRunId,
            cancellationToken)
            ?? throw Problem(
                409,
                "actionRun.validationNotRetryable",
                "Validatie niet herhaalbaar",
                "Er is geen uitvoeringsjob waarvan de waarneming opnieuw kan worden geprobeerd.");

        // Uitsluitend het waarnemingsvenster gaat open. ProviderAcceptedAt blijft
        // staan, zodat elke laag blijft zien dat de providercall al is gedaan en
        // niets die write opnieuw kan uitvoeren.
        job.Status = "waitingExternal";
        job.ValidationAttempts = 0;
        job.ValidationDeadlineAt = PendingExternalValidationPolicy.Deadline(requestedAt);
        job.NextAttemptAt = requestedAt;
        job.CompletedAt = null;
        job.ProgressJson = Serialize(new
        {
            phase = "validationRetryRequested",
            percentage = 70,
            requestedAt,
            providerCallWasStarted = true,
            providerAcceptedAt = job.ProviderAcceptedAt,
            automaticWriteReplayBlocked = true
        });
        ClearActiveLease(job);
        run.Status = "pendingExternal";
        run.CompletedAt = null;
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<CancellationStateDto> GetCancellationStateAsync(
        Guid jobId,
        string leaseId,
        string executionGrant,
        CancellationToken cancellationToken)
    {
        var job = await context.Jobs
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == jobId, cancellationToken)
            ?? throw Problem(409, "job.notFound", "Job niet gevonden", "De lease is niet geldig.");
        VerifyLease(job, leaseId, executionGrant, DateTimeOffset.UtcNow);
        var runStatus = await context.ActionRuns
            .AsNoTracking()
            .Where(item => item.Id == job.ActionRunId)
            .Select(item => item.Status)
            .SingleAsync(cancellationToken);
        var requested = job.Status == "cancelRequested" || runStatus == "cancelRequested";
        return new CancellationStateDto(
            requested,
            null,
            requested ? "Cancellation is aangevraagd; stop vóór een volgende providercall." : null);
    }















    private async Task AddSyncRunAsyncCoreAsync(
        InventorySyncRun run,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var activeExists = await context.InventorySyncRuns.AnyAsync(
            item => item.TenantId == run.TenantId
                    && item.ProviderCode == run.ProviderCode
                    && item.Scope == run.Scope
                    && (item.Status == "queued"
                        || item.Status == "running"
                        || item.Status == "cancelRequested"),
            cancellationToken);
        if (activeExists)
        {
            throw Problem(409, "inventory.syncConflict", "Sync al actief", "Er is al een actieve sync voor deze scope.");
        }

        context.InventorySyncRuns.Add(run);
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }











    private async Task UpsertRelationshipAsync(
        InventorySyncRun run,
        Guid sourceId,
        Guid targetId,
        string relationshipType,
        string projectionType,
        string coverage,
        string? coverageReason,
        IReadOnlyDictionary<string, object?> properties,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var relationship = await context.ManagedRelationships.SingleOrDefaultAsync(
            item => item.TenantId == run.TenantId
                && item.ProviderCode == run.ProviderCode
                && item.SourceObjectId == sourceId
                && item.TargetObjectId == targetId
                && item.RelationshipType == relationshipType
                && item.ProjectionType == projectionType,
            cancellationToken);
        if (relationship is null)
        {
            relationship = new ManagedRelationship
            {
                Id = DeterministicGuid.Create($"mcop:relationship:{run.TenantId:D}:{sourceId:D}:{targetId:D}:{relationshipType}:{projectionType}"),
                TenantId = run.TenantId,
                ProviderCode = run.ProviderCode,
                SourceObjectId = sourceId,
                TargetObjectId = targetId,
                RelationshipType = relationshipType,
                ProjectionType = projectionType,
                Coverage = coverage,
                PropertiesJson = "{}"
            };
            context.ManagedRelationships.Add(relationship);
        }

        relationship.Coverage = coverage;
        relationship.CoverageReason = coverageReason;
        relationship.PropertiesJson = Serialize(properties);
        relationship.LastSyncRunId = run.Id;
        relationship.CollectedAt = now;
        relationship.FreshUntil = now.AddMinutes(await FreshnessMinutesAsync(cancellationToken));
        relationship.DeletedAt = null;
    }








    private async Task<IdentityActionJobData?> ClaimNextIdentityActionJobAsyncCoreAsync(
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var candidateQuery = context.Jobs
            .Where(item => item.JobType == "dotnetProviderOperation"
                && (item.Status == "queued" || item.Status == "waitingExternal"));
        Job? job;
        if (context.Database.IsSqlite())
        {
            // SQLite cannot translate ordering/comparison for DateTimeOffset. Scan stable,
            // bounded pages client-side so a large set of not-yet-due validations cannot
            // hide a later due job behind an arbitrary Take limit.
            const int scanPageSize = 256;
            Guid? selectedId = null;
            DateTimeOffset? selectedDueAt = null;
            DateTimeOffset? selectedCreatedAt = null;
            for (var offset = 0; ; offset += scanPageSize)
            {
                var page = await candidateQuery
                    .AsNoTracking()
                    .OrderBy(item => item.Id)
                    .Skip(offset)
                    .Take(scanPageSize)
                    .Select(item => new
                    {
                        item.Id,
                        item.Status,
                        item.CreatedAt,
                        item.NextAttemptAt,
                        item.ValidationDeadlineAt
                    })
                    .ToListAsync(cancellationToken);
                foreach (var candidate in page)
                {
                    if (candidate.Status != "queued"
                        && candidate.ValidationDeadlineAt > now
                        && candidate.NextAttemptAt is not null
                        && candidate.NextAttemptAt > now)
                    {
                        continue;
                    }

                    var validationDueAt = candidate.NextAttemptAt is null
                        ? candidate.ValidationDeadlineAt
                        : candidate.ValidationDeadlineAt is null
                            ? candidate.NextAttemptAt
                            : candidate.NextAttemptAt <= candidate.ValidationDeadlineAt
                                ? candidate.NextAttemptAt
                                : candidate.ValidationDeadlineAt;
                    var dueAt = candidate.Status == "queued"
                        ? candidate.CreatedAt
                        : validationDueAt ?? candidate.CreatedAt;
                    if (selectedId is null
                        || dueAt < selectedDueAt!.Value
                        || (dueAt == selectedDueAt.Value && candidate.CreatedAt < selectedCreatedAt!.Value))
                    {
                        selectedId = candidate.Id;
                        selectedDueAt = dueAt;
                        selectedCreatedAt = candidate.CreatedAt;
                    }
                }

                if (page.Count < scanPageSize)
                {
                    break;
                }
            }

            job = selectedId is null
                ? null
                : await context.Jobs.SingleAsync(item => item.Id == selectedId, cancellationToken);
        }
        else
        {
            job = await candidateQuery
                .Where(item => item.Status == "queued"
                    || item.ValidationDeadlineAt <= now
                    || item.NextAttemptAt == null
                    || item.NextAttemptAt <= now)
                .OrderBy(item => item.Status == "waitingExternal" ? item.NextAttemptAt : item.CreatedAt)
                .ThenBy(item => item.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
        }
        if (job is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var validationOnly = job.Status == "waitingExternal";
        job.Status = validationOnly ? "validating" : "leased";
        if (validationOnly)
        {
            job.ValidationAttempts++;
        }
        else
        {
            job.Attempts++;
        }

        job.LeaseId = Guid.NewGuid().ToString("N");
        job.LeaseExpiresAt = now.Add(ActionJobLeaseDuration);
        job.WorkerId = workerId;
        job.ExecutionGrantHash = null;
        job.ProgressJson = Serialize(new
        {
            phase = validationOnly ? "validatingExternalState" : "preExecutionChecks",
            percentage = validationOnly ? 80 : 10,
            leasedAt = now,
            leaseExpiresAt = job.LeaseExpiresAt,
            validationAttempt = validationOnly ? job.ValidationAttempts : (int?)null,
            validationDeadlineAt = validationOnly ? job.ValidationDeadlineAt : null
        });
        var run = await context.ActionRuns.SingleAsync(item => item.Id == job.ActionRunId, cancellationToken);
        if (!validationOnly)
        {
            run.Status = "running";
        }
        var preview = await context.ActionPreviews.SingleAsync(item => item.Id == run.PreviewId, cancellationToken);
        var target = await context.ManagedObjects.SingleAsync(
            item => item.TenantId == job.TenantId && item.Id == run.TargetId,
            cancellationToken);
        var tenant = await context.Tenants.AsNoTracking().SingleAsync(
            item => item.Id == job.TenantId,
            cancellationToken);
        var actor = await context.PlatformUsers.AsNoTracking().SingleAsync(
            item => item.Id == run.ActorId,
            cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new IdentityActionJobData(job, run, preview, target, tenant, actor);
    }


    private async Task RecoverInterruptedIdentityActionJobsAsyncCoreAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var active = await context.Jobs
            .Where(item => item.JobType == "dotnetProviderOperation"
                && (item.Status == "leased"
                    || item.Status == "running"
                    || item.Status == "validating"
                    || item.Status == "cancelRequested")
                && item.LeaseExpiresAt != null)
            .ToListAsync(cancellationToken);
        foreach (var job in active.Where(item => item.LeaseExpiresAt <= now))
        {
            var run = await context.ActionRuns.SingleAsync(
                item => item.Id == job.ActionRunId,
                cancellationToken);
            if (job.Status == "validating")
            {
                if (PendingExternalValidationPolicy.IsExhausted(job, now))
                {
                    FinalizePendingExternalValidationUnknown(
                        job,
                        run,
                        PendingExternalValidationPolicy.RequiresManualIntervention(
                            run.ActionCode,
                            "validationLeaseRecoveryExhausted"),
                        "validationLeaseRecoveryExhausted",
                        "De begrensde validatie kon na een workeronderbreking niet betrouwbaar worden afgerond.",
                        now);
                    context.AuditEvents.Add(CreateAudit(
                        job.TenantId,
                        run.ActorId,
                        "ActionValidationRecoveryExhausted",
                        null,
                        run.TargetId.ToString("D"),
                        run.CorrelationId,
                        "De read-only validatielease is uitgeput; de providerwrite wordt niet herhaald.",
                        new { actionRunId = run.Id, jobId = job.Id, job.ValidationAttempts },
                        now));
                }
                else
                {
                    job.Status = "waitingExternal";
                    job.NextAttemptAt = now;
                    job.ProgressJson = Serialize(new
                    {
                        phase = "validationLeaseRecovered",
                        percentage = 70,
                        recoveredAt = now,
                        job.ValidationAttempts,
                        automaticWriteReplayBlocked = true
                    });
                    ClearActiveLease(job);
                    run.Status = "pendingExternal";
                    context.AuditEvents.Add(CreateAudit(
                        job.TenantId,
                        run.ActorId,
                        "ActionValidationLeaseRecovered",
                        null,
                        run.TargetId.ToString("D"),
                        run.CorrelationId,
                        "De verlopen read-only validatielease is veilig hervat zonder providerwrite.",
                        new { actionRunId = run.Id, jobId = job.Id, job.ValidationAttempts },
                        now));
                }

                continue;
            }

            if (job.Status == "leased" && job.Attempts < MaximumActionJobAttempts)
            {
                job.Status = "queued";
                job.ProgressJson = Serialize(new
                {
                    phase = "recoveredBeforeProviderCall",
                    percentage = 0,
                    recoveredAt = now,
                    job.Attempts
                });
                ClearActiveLease(job);
                run.Status = "queued";
                var payload = Serialize(new
                {
                    code = "jobLeaseExpiredBeforeExecution",
                    recoveredAt = now,
                    job.Attempts
                });
                context.JobEvents.Add(new JobEvent
                {
                    Id = Guid.NewGuid(),
                    JobId = job.Id,
                    Sequence = await NextJobSequenceAsync(job.Id, cancellationToken),
                    Kind = "diagnostic",
                    PayloadJson = payload,
                    PayloadHash = Hash(payload),
                    OccurredAt = now
                });
                context.AuditEvents.Add(CreateAudit(
                    job.TenantId,
                    run.ActorId,
                    "JobLeaseExpiredBeforeExecution",
                    null,
                    run.TargetId.ToString("D"),
                    run.CorrelationId,
                    "De verlopen .NET-providerjoblease is vóór de providercall veilig herqueued.",
                    new { actionRunId = run.Id, jobId = job.Id, job.Attempts },
                    now));
                continue;
            }

            if (job.Status == "leased")
            {
                MarkIdentityPreExecutionRecoveryExhausted(job, run, now);
                context.AuditEvents.Add(CreateAudit(
                    job.TenantId,
                    run.ActorId,
                    "JobRecoveryExhausted",
                    null,
                    run.TargetId.ToString("D"),
                    run.CorrelationId,
                    "De providerjob bereikte de retrygrens zonder dat een providercall gestart was.",
                    new { actionRunId = run.Id, jobId = job.Id, job.Attempts },
                    now));
                continue;
            }

            MarkIdentityOutcomeUnknown(
                job,
                run,
                "providerOutcomeUnknownAfterWorkerInterruption",
                "De workerlease verliep nadat een provider-effect mogelijk was; de muterende call wordt niet herhaald.",
                now);
            var outcomePayload = Serialize(new
            {
                code = "providerOutcomeUnknownAfterWorkerInterruption",
                providerCallWasStarted = true,
                recovery = "manualValidationRequired"
            });
            context.JobEvents.Add(new JobEvent
            {
                Id = Guid.NewGuid(),
                JobId = job.Id,
                Sequence = await NextJobSequenceAsync(job.Id, cancellationToken),
                Kind = "error",
                PayloadJson = outcomePayload,
                PayloadHash = Hash(outcomePayload),
                OccurredAt = now
            });
            context.AuditEvents.Add(CreateAudit(
                job.TenantId,
                run.ActorId,
                "ActionOutcomeUnknown",
                null,
                run.TargetId.ToString("D"),
                run.CorrelationId,
                "Provideruitkomst is onbekend na workeronderbreking; handmatige validatie is vereist.",
                new
                {
                    actionRunId = run.Id,
                    jobId = job.Id,
                    code = "providerOutcomeUnknownAfterWorkerInterruption",
                    providerCallWasStarted = true
                },
                now));
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }


    private async Task MarkIdentityActionProviderCallStartedAsyncCoreAsync(
        Guid jobId,
        string leaseId,
        string capabilityCode,
        bool mutating,
        long liveProviderVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var job = await context.Jobs.SingleAsync(item => item.Id == jobId, cancellationToken);
        VerifyInternalLease(job, leaseId, now, "leased");
        var run = await context.ActionRuns.SingleAsync(
            item => item.Id == job.ActionRunId,
            cancellationToken);
        var preview = await context.ActionPreviews.SingleAsync(
            item => item.Id == run.PreviewId,
            cancellationToken);
        var target = await context.ManagedObjects.SingleAsync(
            item => item.TenantId == job.TenantId && item.Id == run.TargetId,
            cancellationToken);
        await EnsureActionExecutionAuthorizedAsync(
            job,
            run,
            preview,
            target,
            capabilityCode,
            mutating,
            now,
            cancellationToken);

        using var parameters = JsonDocument.Parse(job.ParametersJson);
        var expectedProviderVersion = parameters.RootElement
            .GetProperty("expectedProviderVersion")
            .GetInt64();
        if (target.ProviderVersion != expectedProviderVersion
            || liveProviderVersion != expectedProviderVersion)
        {
            throw Problem(
                409,
                "provider.concurrentChange",
                "Providerstate gewijzigd",
                "De live providerstate wijkt af van de bevestigde preview; de write is niet gestart.");
        }

        job.Status = "running";
        job.LeaseExpiresAt = now.Add(ActionJobLeaseDuration);
        job.ProgressJson = Serialize(new
        {
            phase = "providerCallStarted",
            percentage = 30,
            providerCallStartedAt = now,
            leaseExpiresAt = job.LeaseExpiresAt
        });
        context.AuditEvents.Add(CreateAudit(
            job.TenantId,
            run.ActorId,
            "ActionPreExecutionAuthorized",
            target.ObjectType,
            target.Id.ToString("D"),
            run.CorrelationId,
            "Actuele actor-, grant-, capability-, mode-, protection- en previewbinding zijn vlak vóór de providercall herbevestigd.",
            new { actionRunId = run.Id, jobId = job.Id, capabilityCode, mutating },
            now));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }




    private async Task CompleteIdentityActionJobAsyncCoreAsync(
        Guid jobId,
        string leaseId,
        ProviderIdentityActionResult result,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var job = await context.Jobs.SingleAsync(item => item.Id == jobId, cancellationToken);
        if (job.Status is "succeeded" or "waitingExternal")
        {
            VerifyInternalCompletionIdentity(job, leaseId);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        EnsureJobNotTerminal(job);
        VerifyInternalLease(job, leaseId, now, "running");

        var run = await context.ActionRuns.SingleAsync(item => item.Id == job.ActionRunId, cancellationToken);
        var preview = await context.ActionPreviews.SingleAsync(item => item.Id == run.PreviewId, cancellationToken);
        var target = await context.ManagedObjects.SingleAsync(
            item => item.TenantId == job.TenantId && item.Id == run.TargetId,
            cancellationToken);
        ApplyProviderObject(await FreshnessMinutesAsync(cancellationToken), target, result.Target, now);
        await SynchronizeLiveRelationshipsAsync(
            job.TenantId,
            job.Provider,
            target,
            result.Relationships,
            now,
            cancellationToken);
        if (result.Licensing is not null)
        {
            await UpsertLicenseDataAsync(
                job.TenantId,
                job.Provider,
                result.Licensing.Skus,
                result.Licensing.Assignments,
                now,
                null,
                cancellationToken);
            await MarkMissingUserLicenseAssignmentsAsync(
                job.TenantId,
                job.Provider,
                result.Licensing.User.ExternalId,
                result.Licensing.Assignments,
                now,
                cancellationToken);
        }

        var pendingExternal = result.ValidationState == "pendingExternal";
        job.Status = pendingExternal ? "waitingExternal" : "succeeded";
        job.ProviderAcceptedAt ??= now;
        job.NextAttemptAt = pendingExternal
            ? now.Add(PendingExternalValidationPolicy.InitialDelay)
            : null;
        job.ValidationDeadlineAt = pendingExternal
            ? PendingExternalValidationPolicy.Deadline(job.ProviderAcceptedAt.Value)
            : null;
        job.ValidationAttempts = 0;
        job.ProgressJson = pendingExternal
            ? Serialize(new
            {
                phase = "waitingExternalValidation",
                percentage = 70,
                acceptedAt = job.ProviderAcceptedAt,
                nextAttemptAt = job.NextAttemptAt,
                validationDeadlineAt = job.ValidationDeadlineAt,
                automaticWriteReplayBlocked = true
            })
            : Serialize(new { phase = "validated", percentage = 100 });
        job.CompletedAt = pendingExternal ? null : now;
        job.LeaseExpiresAt = null;
        run.Status = pendingExternal ? "pendingExternal" : "succeeded";
        run.TargetResultsJson = Serialize(new[]
        {
            new TargetResultDto(
                target.Id,
                result.Status,
                result.ValidationExplanation,
                result.ProviderRequestIds)
        });
        run.ValidationJson = Serialize(new
        {
            state = result.ValidationState,
            explanation = result.ValidationExplanation,
            providerVersion = result.Target.ProviderVersion,
            validatedAt = pendingExternal ? (DateTimeOffset?)null : now,
            acceptedAt = job.ProviderAcceptedAt,
            nextAttemptAt = job.NextAttemptAt,
            validationDeadlineAt = job.ValidationDeadlineAt,
            automaticWriteReplayBlocked = pendingExternal
        });
        run.CompletedAt = pendingExternal ? null : now;
        preview.ConsumedAt = now;
        preview.Status = "consumed";

        var resultPayload = Serialize(new
        {
            status = result.Status,
            validation = result.ValidationState,
            targetId = target.Id,
            providerRequestIds = result.ProviderRequestIds
        });
        context.JobEvents.Add(new JobEvent
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            Sequence = await NextJobSequenceAsync(job.Id, cancellationToken),
            Kind = "result",
            PayloadJson = resultPayload,
            PayloadHash = Hash(resultPayload),
            OccurredAt = now
        });
        context.ChangeRecords.Add(new ChangeRecord
        {
            Id = Guid.NewGuid(),
            TenantId = job.TenantId,
            ActorId = run.ActorId,
            ActionRunId = run.Id,
            TargetObjectId = target.Id,
            ActionCode = run.ActionCode,
            Risk = preview.Risk,
            BeforeStateJson = preview.CurrentStateJson,
            ProposedStateJson = preview.ProposedStateJson,
            AfterStateJson = Serialize(new
            {
                result.Target.Status,
                result.Target.SourceOfAuthority,
                result.Target.AccountEnabled,
                result.Target.Properties,
                result.Target.ProviderVersion
            }),
            ExecutionResult = result.Status,
            ValidationResult = result.ValidationState,
            CorrelationId = run.CorrelationId,
            CreatedAt = now
        });
        context.AuditEvents.AddRange(
            CreateAudit(
                job.TenantId,
                run.ActorId,
                "ActionExecuted",
                target.ObjectType,
                target.Id.ToString("D"),
                run.CorrelationId,
                $"{run.ActionCode} als typed .NET-provideroperation uitgevoerd.",
                new { actionRunId = run.Id, jobId = job.Id, result = result.Status, result.ProviderRequestIds },
                now),
            CreateAudit(
                job.TenantId,
                run.ActorId,
                result.ValidationState == "pendingExternal" ? "ActionValidationPending" : "ActionValidated",
                target.ObjectType,
                target.Id.ToString("D"),
                run.CorrelationId,
                result.ValidationExplanation,
                new { actionRunId = run.Id, jobId = job.Id, validation = result.ValidationState },
                now));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }


    private async Task CompleteIdentityActionValidationAsyncCoreAsync(
        Guid jobId,
        string leaseId,
        ProviderIdentityActionValidationResult result,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var job = await context.Jobs.SingleAsync(item => item.Id == jobId, cancellationToken);
        if (job.Status is "succeeded" or "deadLetter")
        {
            VerifyInternalCompletionIdentity(job, leaseId);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        EnsureJobNotTerminal(job);
        VerifyInternalLease(job, leaseId, now, "validating");
        var run = await context.ActionRuns.SingleAsync(
            item => item.Id == job.ActionRunId,
            cancellationToken);
        var target = await context.ManagedObjects.SingleAsync(
            item => item.TenantId == job.TenantId && item.Id == run.TargetId,
            cancellationToken);
        if (result.Target is not null)
        {
            ApplyProviderObject(await FreshnessMinutesAsync(cancellationToken), target, result.Target, now);
            await SynchronizeLiveRelationshipsAsync(
                job.TenantId,
                job.Provider,
                target,
                result.Relationships ?? result.Target.Relationships ?? [],
                now,
                cancellationToken);
        }

        if (result.Licensing is not null)
        {
            await UpsertLicenseDataAsync(
                job.TenantId,
                job.Provider,
                result.Licensing.Skus,
                result.Licensing.Assignments,
                now,
                null,
                cancellationToken);
            await MarkMissingUserLicenseAssignmentsAsync(
                job.TenantId,
                job.Provider,
                result.Licensing.User.ExternalId,
                result.Licensing.Assignments,
                now,
                cancellationToken);
        }

        var requestIds = ReadTargetResultProviderRequestIds(run.TargetResultsJson);
        if (result.State == "pendingExternal"
            && !PendingExternalValidationPolicy.IsExhausted(job, now))
        {
            job.Status = "waitingExternal";
            job.NextAttemptAt = PendingExternalValidationPolicy.NextAttemptAt(
                job.Id,
                job.ValidationAttempts,
                now,
                result.RetryAfterSeconds);
            job.ProgressJson = Serialize(new
            {
                phase = "waitingExternalValidation",
                percentage = 75,
                result.Code,
                job.ValidationAttempts,
                nextAttemptAt = job.NextAttemptAt,
                validationDeadlineAt = job.ValidationDeadlineAt,
                automaticWriteReplayBlocked = true
            });
            ClearActiveLease(job);
            run.Status = "pendingExternal";
            run.CompletedAt = null;
            run.TargetResultsJson = Serialize(new[]
            {
                new TargetResultDto(run.TargetId, "pendingExternal", result.Explanation, requestIds)
            });
            run.ValidationJson = Serialize(new
            {
                state = "pendingExternal",
                reason = result.Code,
                explanation = result.Explanation,
                acceptedAt = job.ProviderAcceptedAt,
                nextAttemptAt = job.NextAttemptAt,
                validationDeadlineAt = job.ValidationDeadlineAt,
                validationAttempts = job.ValidationAttempts,
                automaticWriteReplayBlocked = true
            });
            await AddIdentityValidationEventAsync(
                job,
                "validationPending",
                result.Code,
                result.Explanation,
                now,
                cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        if (result.State == "succeeded")
        {
            job.Status = "succeeded";
            job.CompletedAt = now;
            job.NextAttemptAt = null;
            job.LeaseExpiresAt = null;
            job.ProgressJson = Serialize(new
            {
                phase = "validated",
                percentage = 100,
                result.Code,
                job.ValidationAttempts,
                validatedAt = now,
                automaticWriteReplayBlocked = true
            });
            run.Status = "succeeded";
            run.CompletedAt = now;
            run.TargetResultsJson = Serialize(new[]
            {
                new TargetResultDto(run.TargetId, "succeeded", result.Explanation, requestIds)
            });
            run.ValidationJson = Serialize(new
            {
                state = "succeeded",
                reason = result.Code,
                explanation = result.Explanation,
                acceptedAt = job.ProviderAcceptedAt,
                validatedAt = now,
                validationAttempts = job.ValidationAttempts,
                automaticWriteReplayBlocked = true
            });
            await AppendIdentityValidationChangeRecordAsync(
                run,
                target,
                "succeeded",
                now,
                cancellationToken);
            await AddIdentityValidationEventAsync(
                job,
                "validationResult",
                result.Code,
                result.Explanation,
                now,
                cancellationToken);
            context.AuditEvents.Add(CreateAudit(
                job.TenantId,
                run.ActorId,
                "ActionValidated",
                target.ObjectType,
                target.Id.ToString("D"),
                run.CorrelationId,
                result.Explanation,
                new
                {
                    actionRunId = run.Id,
                    jobId = job.Id,
                    result.Code,
                    job.ValidationAttempts,
                    providerWriteReplayed = false
                },
                now));
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        if (result.State is not ("validationUnknown" or "needsManualIntervention" or "pendingExternal"))
        {
            throw Problem(
                409,
                "action.validationStateInvalid",
                "Validatiestate ongeldig",
                "De providerreadback leverde geen allowlisted validatiestate op.");
        }

        var manual = result.State == "needsManualIntervention"
            || PendingExternalValidationPolicy.RequiresManualIntervention(run.ActionCode, result.Code);
        FinalizePendingExternalValidationUnknown(
            job,
            run,
            manual,
            result.Code,
            result.Explanation,
            now);
        await AppendIdentityValidationChangeRecordAsync(
            run,
            target,
            manual ? "needsManualIntervention" : "validationUnknown",
            now,
            cancellationToken);
        await AddIdentityValidationEventAsync(
            job,
            "validationTerminal",
            result.Code,
            result.Explanation,
            now,
            cancellationToken);
        context.AuditEvents.Add(CreateAudit(
            job.TenantId,
            run.ActorId,
            manual ? "ActionNeedsManualIntervention" : "ActionValidationUnknown",
            target.ObjectType,
            target.Id.ToString("D"),
            run.CorrelationId,
            result.Explanation,
            new
            {
                actionRunId = run.Id,
                jobId = job.Id,
                result.Code,
                job.ValidationAttempts,
                providerWriteReplayed = false
            },
            now));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }


    private async Task DeferIdentityActionValidationAsyncCoreAsync(
        Guid jobId,
        string leaseId,
        string code,
        string safeMessage,
        bool retryable,
        int? retryAfterSeconds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var job = await context.Jobs.SingleAsync(item => item.Id == jobId, cancellationToken);
        if (job.Status == "deadLetter")
        {
            VerifyInternalCompletionIdentity(job, leaseId);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        EnsureJobNotTerminal(job);
        VerifyInternalLease(job, leaseId, now, "validating");
        var run = await context.ActionRuns.SingleAsync(
            item => item.Id == job.ActionRunId,
            cancellationToken);
        var exhausted = !retryable || PendingExternalValidationPolicy.IsExhausted(job, now);
        if (!exhausted)
        {
            job.Status = "waitingExternal";
            job.NextAttemptAt = PendingExternalValidationPolicy.NextAttemptAt(
                job.Id,
                job.ValidationAttempts,
                now,
                retryAfterSeconds);
            job.ProgressJson = Serialize(new
            {
                phase = "validationReadbackDeferred",
                percentage = 75,
                code,
                job.ValidationAttempts,
                nextAttemptAt = job.NextAttemptAt,
                validationDeadlineAt = job.ValidationDeadlineAt,
                automaticWriteReplayBlocked = true
            });
            ClearActiveLease(job);
            run.Status = "pendingExternal";
            run.CompletedAt = null;
            run.ValidationJson = Serialize(new
            {
                state = "pendingExternal",
                reason = code,
                explanation = safeMessage,
                acceptedAt = job.ProviderAcceptedAt,
                nextAttemptAt = job.NextAttemptAt,
                validationDeadlineAt = job.ValidationDeadlineAt,
                validationAttempts = job.ValidationAttempts,
                automaticWriteReplayBlocked = true
            });
            await AddIdentityValidationEventAsync(
                job,
                "validationDeferred",
                code,
                safeMessage,
                now,
                cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var manual = !retryable
            || PendingExternalValidationPolicy.RequiresManualIntervention(run.ActionCode, code);
        FinalizePendingExternalValidationUnknown(
            job,
            run,
            manual,
            code,
            safeMessage,
            now);
        var target = await context.ManagedObjects.SingleAsync(
            item => item.TenantId == job.TenantId && item.Id == run.TargetId,
            cancellationToken);
        await AppendIdentityValidationChangeRecordAsync(
            run,
            target,
            manual ? "needsManualIntervention" : "validationUnknown",
            now,
            cancellationToken);
        await AddIdentityValidationEventAsync(
            job,
            "validationTerminal",
            code,
            safeMessage,
            now,
            cancellationToken);
        context.AuditEvents.Add(CreateAudit(
            job.TenantId,
            run.ActorId,
            manual ? "ActionNeedsManualIntervention" : "ActionValidationUnknown",
            target.ObjectType,
            target.Id.ToString("D"),
            run.CorrelationId,
            safeMessage,
            new
            {
                actionRunId = run.Id,
                jobId = job.Id,
                code,
                job.ValidationAttempts,
                retryable,
                providerWriteReplayed = false
            },
            now));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }



    private async Task MarkIdentityActionOutcomeUnknownAsyncCoreAsync(
        Guid jobId,
        string leaseId,
        string code,
        string safeMessage,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var job = await context.Jobs.SingleAsync(item => item.Id == jobId, cancellationToken);
        if (job.Status == "deadLetter")
        {
            VerifyInternalCompletionIdentity(job, leaseId);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        EnsureJobNotTerminal(job);
        VerifyInternalLease(job, leaseId, now, "running");
        var run = await context.ActionRuns.SingleAsync(
            item => item.Id == job.ActionRunId,
            cancellationToken);
        MarkIdentityOutcomeUnknown(job, run, code, safeMessage, now);
        var payload = Serialize(new
        {
            code,
            safeMessage,
            providerCallWasStarted = true,
            recovery = "manualValidationRequired"
        });
        context.JobEvents.Add(new JobEvent
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            Sequence = await NextJobSequenceAsync(job.Id, cancellationToken),
            Kind = "error",
            PayloadJson = payload,
            PayloadHash = Hash(payload),
            OccurredAt = now
        });
        context.AuditEvents.Add(CreateAudit(
            job.TenantId,
            run.ActorId,
            "ActionOutcomeUnknown",
            null,
            run.TargetId.ToString("D"),
            run.CorrelationId,
            "De provideruitkomst kon na een mogelijk effect niet betrouwbaar worden vastgelegd; automatische herhaling is geblokkeerd.",
            new { actionRunId = run.Id, jobId = job.Id, code, providerCallWasStarted = true },
            now));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task EnsureDisableUserExternalExecutionAuthorizedAsync(
        Job job,
        ActionRun run,
        ActionPreview preview,
        ManagedObject target,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (job.JobType != "providerOperation"
            || job.OperationCode != McopConstants.MockDisableUserOperationCode
            || job.OperationVersion != McopConstants.MockDisableUserOperationVersion
            || job.TenantId != run.TenantId
            || run.TenantId != preview.TenantId
            || run.PreviewId != preview.Id
            || run.TargetId != preview.TargetId
            || run.ActionCode != McopConstants.DisableUserActionCode
            || preview.ActionCode != McopConstants.DisableUserActionCode
            || run.ActorId != preview.ActorId
            || target.Id != run.TargetId
            || target.TenantId != run.TenantId
            || preview.Status != "consumed"
            || preview.ConsumedAt is null
            || preview.ConsumedAt > preview.ExpiresAt
            || now > preview.ExpiresAt
            || !FixedEquals(run.IntentHash, Hash($"{preview.Id:D}\n{preview.Fingerprint}")))
        {
            throw Problem(
                409,
                "action.intentBindingInvalid",
                "Action-intent ongeldig",
                "External workerjob, run, preview, actor, tenant en target zijn niet exact gebonden.");
        }

        using var parameters = JsonDocument.Parse(job.ParametersJson);
        var root = parameters.RootElement;
        if (root.GetProperty("targetId").GetGuid() != target.Id
            || root.GetProperty("actorId").GetGuid() != run.ActorId
            || !string.Equals(
                root.GetProperty("externalId").GetString(),
                target.ExternalId,
                StringComparison.Ordinal)
            || !string.Equals(
                root.GetProperty("capability").GetString(),
                McopConstants.DisableUserCapability,
                StringComparison.Ordinal)
            || root.GetProperty("expectedProviderVersion").GetInt64() != target.ProviderVersion)
        {
            throw Problem(
                409,
                "action.jobContractInvalid",
                "External jobcontract ongeldig",
                "De typed external-workerparameters wijken af van de bevestigde previewstate.");
        }

        var actor = await context.PlatformUsers.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == run.ActorId,
            cancellationToken)
            ?? throw Problem(
                403,
                "authorization.actorUnavailable",
                "Actor niet meer beschikbaar",
                "De oorspronkelijke actor bestaat niet meer.");
        var roles = DeserializeStringArray(actor.RolesJson);
        if (actor.TenantId != run.TenantId
            || !roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal)
                && !roles.Contains(McopConstants.PlatformAdministratorRole, StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "authorization.roleChanged",
                "Actorrol niet meer geldig",
                "De oorspronkelijke actor heeft niet langer een toegestane beheerdersrol.");
        }

        var tenant = await context.Tenants.AsNoTracking().SingleAsync(
            item => item.Id == job.TenantId,
            cancellationToken);
        var grant = await context.TenantAccessGrants.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == job.TenantId
                && item.ActorId == run.ActorId
                && item.Status == "active",
            cancellationToken);
        if (tenant.Status != "active"
            || tenant.Mode != "change"
            || grant is null
            || grant.CustomerApprovedAt is null
            || grant.ExpiresAt is { } expiresAt && expiresAt <= now
            || !DeserializeStringArray(grant.ActionScopesJson).Contains("execute", StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "tenancy.executionContextChanged",
                "Tenantcontext blokkeert uitvoering",
                "Actieve change-modus en een geldige execute-grant zijn vlak vóór uitvoering vereist.");
        }

        var capability = await context.Capabilities.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == job.TenantId
                && item.ActorId == run.ActorId
                && item.Code == McopConstants.DisableUserCapability,
            cancellationToken);
        if (capability?.Availability != "available"
            || capability.ValidUntil is { } validUntil && validUntil <= now)
        {
            throw Problem(
                403,
                "capability.changed",
                "Capability niet meer geldig",
                capability?.Explanation ?? "user.disable ontbreekt of is verlopen.");
        }

        var providerConnection = await context.ProviderConnections.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == job.TenantId && item.ProviderCode == job.Provider,
            cancellationToken);
        if (providerConnection?.Status != "connected")
        {
            throw Problem(
                503,
                "providerUnavailable",
                "Provider blokkeert uitvoering",
                "De actuele providerverbinding is niet volledig gezond; uitvoering is fail-closed geblokkeerd.");
        }

        var protection = await GetProtectionLevelAsync(
            job.TenantId,
            target.Id,
            run.ActionCode,
            cancellationToken);
        var protectionDecision = ProtectedObjectPolicy.Evaluate(protection, bulk: false);
        var confirmation = await context.ActionConfirmations.AsNoTracking().SingleOrDefaultAsync(
            item => item.PreviewId == preview.Id && item.ActorId == run.ActorId,
            cancellationToken);
        if (target.DeletedAt is not null
            || target.SourceOfAuthority is "unknown" or "hybridOnPremises" or "external"
            || target.ExternalId == actor.DirectoryExternalId
            || protectionDecision.Blocked
            || confirmation is null
            || protectionDecision.RequiresStrongConfirmation && confirmation.Level != "strong")
        {
            throw Problem(
                409,
                "target.writeBoundaryChanged",
                "Target niet meer schrijfbaar",
                "De actuele target-, actor-, protection- of confirmationbinding blokkeert de write.");
        }
    }

    private async Task EnsureActionExecutionAuthorizedAsync(
        Job job,
        ActionRun run,
        ActionPreview preview,
        ManagedObject target,
        string capabilityCode,
        bool mutating,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (job.TenantId != run.TenantId
            || run.TenantId != preview.TenantId
            || run.PreviewId != preview.Id
            || run.TargetId != preview.TargetId
            || run.ActionCode != preview.ActionCode
            || run.ActionVersion != preview.ActionVersion
            || run.ActorId != preview.ActorId
            || target.Id != run.TargetId
            || target.TenantId != run.TenantId
            || preview.Status != "consumed"
            || preview.ConsumedAt is null
            || preview.ConsumedAt > preview.ExpiresAt
            || now > preview.ExpiresAt
            || !FixedEquals(run.IntentHash, Hash($"{preview.Id:D}\n{preview.Fingerprint}")))
        {
            throw Problem(
                409,
                "action.intentBindingInvalid",
                "Action-intent ongeldig",
                "Job, run, preview, actor, tenant en target zijn niet langer exact aan dezelfde bevestigde intent gebonden.");
        }

        using var parameters = JsonDocument.Parse(job.ParametersJson);
        var root = parameters.RootElement;
        var parameterActor = root.GetProperty("actorId").GetGuid();
        var parameterAction = root.GetProperty("actionCode").GetString();
        var parameterTarget = root.GetProperty("targetExternalId").GetString();
        var parameterTargetType = root.GetProperty("targetObjectType").GetString();
        var expectedCapability = RequiredIdentityActionCapability(
            run.ActionCode,
            target.ObjectType,
            root.GetProperty("parameters"));
        var expectedMutating = run.ActionCode != McopConstants.RefreshObjectActionCode;
        if (parameterActor != run.ActorId
            || !string.Equals(parameterAction, run.ActionCode, StringComparison.Ordinal)
            || !string.Equals(parameterTarget, target.ExternalId, StringComparison.Ordinal)
            || !string.Equals(parameterTargetType, target.ObjectType, StringComparison.Ordinal)
            || !string.Equals(capabilityCode, expectedCapability, StringComparison.Ordinal)
            || mutating != expectedMutating)
        {
            throw Problem(
                409,
                "action.jobContractInvalid",
                "Providerjobcontract ongeldig",
                "De typed jobparameters komen niet overeen met de bevestigde action-intent.");
        }

        var actor = await context.PlatformUsers.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == run.ActorId,
            cancellationToken)
            ?? throw Problem(
                403,
                "authorization.actorUnavailable",
                "Actor niet meer beschikbaar",
                "De oorspronkelijke actor bestaat niet meer; uitvoering is fail-closed geblokkeerd.");
        var roles = DeserializeStringArray(actor.RolesJson);
        if (actor.TenantId != run.TenantId
            || mutating
            && !roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal)
            && !roles.Contains(McopConstants.PlatformAdministratorRole, StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "authorization.roleChanged",
                "Actorrol niet meer geldig",
                "De oorspronkelijke actor heeft niet langer een toegestane beheerdersrol.");
        }

        var tenant = await context.Tenants.AsNoTracking().SingleAsync(
            item => item.Id == job.TenantId,
            cancellationToken);
        if (tenant.Status != "active"
            || mutating && tenant.Mode != "change")
        {
            throw Problem(
                403,
                tenant.Status != "active" ? "tenancy.inactive" : "mode.changeRequired",
                "Tenantcontext blokkeert uitvoering",
                "De tenant moet actief zijn en muterende acties vereisen actuele change-modus.");
        }

        var grant = await context.TenantAccessGrants.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == job.TenantId
                && item.ActorId == run.ActorId
                && item.Status == "active",
            cancellationToken);
        var requiredScope = mutating ? "execute" : "read";
        if (grant is null
            || grant.CustomerApprovedAt is null
            || grant.ExpiresAt is { } expiresAt && expiresAt <= now
            || !DeserializeStringArray(grant.ActionScopesJson).Contains(requiredScope, StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "tenancy.grantChanged",
                "Tenantgrant niet meer geldig",
                $"Een actieve, goedgekeurde en niet-verlopen {requiredScope}-scope is vlak vóór uitvoering vereist.");
        }

        var capability = await context.Capabilities.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == job.TenantId
                && item.ActorId == run.ActorId
                && item.Code == capabilityCode,
            cancellationToken);
        var capabilityAllowed = capability is not null
            && (mutating
                ? capability.Availability == "available"
                : capability.Availability is "available" or "readOnly")
            && (capability.ValidUntil is null || capability.ValidUntil > now);
        if (!capabilityAllowed)
        {
            throw Problem(
                403,
                "capability.changed",
                "Capability niet meer geldig",
                capability?.Explanation ?? $"Capability {capabilityCode} ontbreekt of is verlopen.");
        }

        var providerConnection = await context.ProviderConnections.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == job.TenantId && item.ProviderCode == job.Provider,
            cancellationToken);
        if (providerConnection?.Status != "connected")
        {
            throw Problem(
                503,
                "providerUnavailable",
                "Provider blokkeert uitvoering",
                "De actuele providerverbinding is niet volledig gezond; uitvoering is fail-closed geblokkeerd.");
        }

        if (target.DeletedAt is not null
            || mutating && target.SourceOfAuthority is "unknown" or "hybridOnPremises" or "external"
            || mutating
                && target.ExternalId == actor.DirectoryExternalId
                && run.ActionCode is McopConstants.DisableUserActionCode or McopConstants.EnableUserActionCode)
        {
            throw Problem(
                409,
                "target.writeBoundaryChanged",
                "Target niet meer schrijfbaar",
                "De actuele target-, bron- of actorbinding blokkeert deze providerwrite.");
        }

        var protection = await GetProtectionLevelAsync(
            job.TenantId,
            target.Id,
            run.ActionCode,
            cancellationToken);
        var protectionDecision = ProtectedObjectPolicy.Evaluate(protection, bulk: false);
        if (protectionDecision.Blocked)
        {
            throw Problem(
                409,
                "protected.objectChanged",
                "Protected-objectbeleid gewijzigd",
                "Het actuele protected-objectbeleid blokkeert de providerwrite.");
        }

        var confirmation = await context.ActionConfirmations.AsNoTracking().SingleOrDefaultAsync(
            item => item.PreviewId == preview.Id && item.ActorId == run.ActorId,
            cancellationToken);
        if (confirmation is null
            || protectionDecision.RequiresStrongConfirmation && confirmation.Level != "strong")
        {
            throw Problem(
                409,
                "confirmation.noLongerSufficient",
                "Bevestiging niet meer voldoende",
                "De actuele bescherming vereist een nieuwe sterke bevestiging en preview.");
        }

        try
        {
            using var guardrails = JsonDocument.Parse(preview.GuardrailsJson);
            if (guardrails.RootElement.TryGetProperty("blocked", out var blocked)
                && blocked.ValueKind == JsonValueKind.True)
            {
                throw Problem(
                    409,
                    "guardrail.blocked",
                    "Guardrail blokkeert uitvoering",
                    "De bevestigde preview bevat een blokkerende guardrail.");
            }
        }
        catch (JsonException)
        {
            throw Problem(
                409,
                "guardrail.evidenceInvalid",
                "Guardrailevidence ongeldig",
                "De persisted guardrailevidence kan niet veilig worden gevalideerd.");
        }
    }

    private static string RequiredIdentityActionCapability(
        string actionCode,
        string targetObjectType,
        JsonElement parameters) =>
        actionCode switch
        {
            McopConstants.DisableUserActionCode => McopConstants.DisableUserCapability,
            McopConstants.EnableUserActionCode => "user.enable",
            McopConstants.RevokeSessionsActionCode => "user.revokeSessions",
            McopConstants.SetUsageLocationActionCode => "user.profile.manage",
            McopConstants.UpdateUserProfileActionCode when parameters.TryGetProperty("managerExternalId", out _) =>
                "user.manager.manage",
            McopConstants.UpdateUserProfileActionCode => "user.profile.manage",
            McopConstants.AddGroupMemberActionCode or McopConstants.RemoveGroupMemberActionCode =>
                "group.member.manage",
            McopConstants.AssignLicenseActionCode or McopConstants.RemoveLicenseActionCode =>
                McopConstants.LicenseAssignCapability,
            McopConstants.SyncDeviceActionCode => McopConstants.DeviceSyncCapability,
            McopConstants.RestartDeviceActionCode => McopConstants.DeviceRestartCapability,
            McopConstants.StartAzureVmActionCode
                or McopConstants.DeallocateAzureVmActionCode
                or McopConstants.RestartAzureVmActionCode => McopConstants.AzureVmOperateCapability,
            "ACT-MBX-001" or "ACT-MBX-002" or "ACT-MBX-003" or "ACT-MBX-004"
                or "ACT-MBX-005" or "ACT-MBX-006" => McopConstants.MailboxDelegationManageCapability,
            "ACT-MBX-007" or "ACT-MBX-008" => McopConstants.MailboxAliasManageCapability,
            "ACT-MBX-009" => McopConstants.MailboxForwardingManageCapability,
            McopConstants.RefreshObjectActionCode when targetObjectType == "identity.group" => "group.members.read",
            McopConstants.RefreshObjectActionCode when targetObjectType == "exchange.mailbox" => McopConstants.MailboxReadCapability,
            McopConstants.RefreshObjectActionCode when targetObjectType.StartsWith("azure.", StringComparison.Ordinal) =>
                McopConstants.AzureResourceReadCapability,
            McopConstants.RefreshObjectActionCode => "user.read",
            _ => throw Problem(
                409,
                "action.capabilityContractMissing",
                "Capabilitycontract ontbreekt",
                "Deze typed action heeft geen fail-closed pre-execution capabilitybinding.")
        };

    private async Task AddIdentityValidationEventAsync(
        Job job,
        string kind,
        string code,
        string safeMessage,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var payload = Serialize(new
        {
            code,
            safeMessage,
            job.ValidationAttempts,
            job.NextAttemptAt,
            job.ValidationDeadlineAt,
            providerWriteReplayed = false
        });
        context.JobEvents.Add(new JobEvent
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            Sequence = await NextJobSequenceAsync(job.Id, cancellationToken),
            Kind = kind,
            PayloadJson = payload,
            PayloadHash = Hash(payload),
            OccurredAt = now
        });
    }

    private async Task AppendIdentityValidationChangeRecordAsync(
        ActionRun run,
        ManagedObject target,
        string validationResult,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existing = await context.ChangeRecords.AsNoTracking()
            .Where(item => item.ActionRunId == run.Id)
            .ToListAsync(cancellationToken);
        var execution = existing.OrderBy(item => item.CreatedAt).FirstOrDefault();
        var afterState = Serialize(new
        {
            target.Status,
            target.SourceOfAuthority,
            target.AccountEnabled,
            properties = JsonSerializer.Deserialize<Dictionary<string, object?>>(
                target.PropertiesJson,
                JsonOptions) ?? [],
            target.ProviderVersion,
            validatedAt = now
        });
        context.ChangeRecords.Add(new ChangeRecord
        {
            Id = Guid.NewGuid(),
            TenantId = run.TenantId,
            ActorId = run.ActorId,
            ActionRunId = run.Id,
            TargetObjectId = target.Id,
            ActionCode = run.ActionCode,
            Risk = execution?.Risk ?? "unknown",
            BeforeStateJson = execution?.AfterStateJson ?? "{}",
            ProposedStateJson = execution?.ProposedStateJson ?? "{}",
            AfterStateJson = afterState,
            ExecutionResult = "validationReadback",
            ValidationResult = validationResult,
            CorrelationId = run.CorrelationId,
            CreatedAt = now
        });
    }

    private static IReadOnlyList<string> ReadTargetResultProviderRequestIds(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array
                || document.RootElement.GetArrayLength() == 0
                || !document.RootElement[0].TryGetProperty("providerRequestIds", out var ids)
                || ids.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return ids.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Cast<string>()
                .ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void FinalizePendingExternalValidationUnknown(
        Job job,
        ActionRun run,
        bool manual,
        string code,
        string safeMessage,
        DateTimeOffset now)
    {
        var requestIds = ReadTargetResultProviderRequestIds(run.TargetResultsJson);
        job.Status = "deadLetter";
        job.CompletedAt = now;
        job.NextAttemptAt = null;
        job.LeaseExpiresAt = null;
        job.ProgressJson = Serialize(new
        {
            phase = manual ? "needsManualIntervention" : "validationUnknown",
            percentage = 100,
            code,
            job.ValidationAttempts,
            providerCallWasStarted = true,
            providerAcceptedAt = job.ProviderAcceptedAt,
            automaticWriteReplayBlocked = true
        });
        run.Status = "validationUnknown";
        run.CompletedAt = now;
        run.TargetResultsJson = Serialize(new[]
        {
            new TargetResultDto(
                run.TargetId,
                manual ? "needsManualIntervention" : "validationUnknown",
                safeMessage,
                requestIds)
        });
        run.ValidationJson = Serialize(new
        {
            state = "validationUnknown",
            disposition = manual ? "needsManualIntervention" : "validationUnknown",
            reason = code,
            explanation = safeMessage,
            acceptedAt = job.ProviderAcceptedAt,
            validationAttempts = job.ValidationAttempts,
            providerCallWasStarted = true,
            automaticRetryBlocked = true,
            automaticWriteReplayBlocked = true
        });
    }

    private static void MarkIdentityOutcomeUnknown(
        Job job,
        ActionRun run,
        string code,
        string safeMessage,
        DateTimeOffset now)
    {
        job.Status = "deadLetter";
        job.CompletedAt = now;
        job.NextAttemptAt = null;
        job.LeaseExpiresAt = null;
        job.ProgressJson = Serialize(new
        {
            phase = "needsManualIntervention",
            percentage = 100,
            code,
            providerCallWasStarted = true
        });
        run.Status = "validationUnknown";
        run.CompletedAt = now;
        run.TargetResultsJson = Serialize(new[]
        {
            new TargetResultDto(run.TargetId, "needsManualIntervention", safeMessage, [])
        });
        run.ValidationJson = Serialize(new
        {
            state = "validationUnknown",
            reason = code,
            providerCallWasStarted = true,
            automaticRetryBlocked = true
        });
    }

    private static void MarkIdentityPreExecutionRecoveryExhausted(
        Job job,
        ActionRun run,
        DateTimeOffset now)
    {
        job.Status = "deadLetter";
        job.CompletedAt = now;
        job.LeaseExpiresAt = null;
        job.ProgressJson = Serialize(new
        {
            phase = "recoveryExhausted",
            percentage = 100,
            providerCallWasStarted = false,
            job.Attempts
        });
        run.Status = "failed";
        run.CompletedAt = now;
        run.TargetResultsJson = Serialize(new[]
        {
            new TargetResultDto(
                run.TargetId,
                "providerNotStarted",
                "De providerjob kon vóór uitvoering niet veilig worden gestart.",
                [])
        });
        run.ValidationJson = Serialize(new
        {
            state = "notRun",
            reason = "jobRecoveryExhausted",
            providerCallWasStarted = false
        });
    }

    private static void VerifyInternalLease(
        Job job,
        string leaseId,
        DateTimeOffset now,
        string expectedStatus)
    {
        if (job.Status != expectedStatus
            || job.LeaseId is null
            || job.LeaseExpiresAt is null
            || job.WorkerId is null
            || !string.Equals(job.LeaseId, leaseId, StringComparison.Ordinal)
            || job.LeaseExpiresAt <= now)
        {
            throw Problem(
                409,
                "job.internalLeaseInvalid",
                "Interne joblease geweigerd",
                "De lease is verlopen, gewijzigd of niet in de verwachte uitvoeringsfase.");
        }
    }

    private static void VerifyInternalCompletionIdentity(Job job, string leaseId)
    {
        if (job.LeaseId is null || !string.Equals(job.LeaseId, leaseId, StringComparison.Ordinal))
        {
            throw Problem(
                409,
                "job.internalLeaseInvalid",
                "Interne joblease geweigerd",
                "Alleen dezelfde lease mag een idempotente terminale bevestiging herhalen.");
        }
    }

    private static void EnsureJobNotTerminal(Job job)
    {
        if (job.Status is "succeeded" or "partial" or "failed" or "deadLetter" or "cancelled")
        {
            throw Problem(
                409,
                "job.terminalImmutable",
                "Terminale job is immutable",
                "Een terminale jobstate kan niet door een late workerresponse worden overschreven.");
        }
    }

    private static void ClearActiveLease(Job job)
    {
        job.LeaseId = null;
        job.LeaseExpiresAt = null;
        job.ExecutionGrantHash = null;
        job.WorkerId = null;
    }

    private static void ApplyProviderObject(
        int freshnessMinutes,
        ManagedObject target,
        ProviderInventoryObject providerObject,
        DateTimeOffset now)
    {
        target.DisplayName = providerObject.DisplayName;
        target.CanonicalName = providerObject.CanonicalName;
        target.Status = providerObject.Removed ? "deleted" : providerObject.Status;
        target.SourceOfAuthority = providerObject.SourceOfAuthority;
        target.Risk = providerObject.Risk;
        target.Health = providerObject.Removed ? "attention" : providerObject.Health;
        target.AccountEnabled = !providerObject.Removed && providerObject.AccountEnabled;
        target.IsPrivileged = providerObject.IsPrivileged;
        target.PropertiesJson = Serialize(providerObject.Properties);
        target.ProviderVersion = providerObject.ProviderVersion;
        target.InventoryVersion++;
        target.CollectionMethod = providerObject.CollectionMethod;
        target.CoverageJson = Serialize(providerObject.Coverage ?? new Dictionary<string, string>());
        target.CollectedAt = now;
        target.FreshUntil = now.AddMinutes(freshnessMinutes);
        target.DeletedAt = providerObject.Removed ? now : null;
    }

    private async Task SynchronizeLiveRelationshipsAsync(
        Guid tenantId,
        string providerCode,
        ManagedObject source,
        IReadOnlyList<ProviderInventoryRelationship> relationships,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var directMembershipComplete = relationships.Any(item =>
            item.SourceExternalId == source.ExternalId
            && item.RelationshipType == "HAS_MEMBER"
            && item.ProjectionType == "direct"
            && item.Coverage == "complete");
        if (directMembershipComplete)
        {
            var oldDirect = await context.ManagedRelationships
                .Where(item => item.TenantId == tenantId
                    && item.SourceObjectId == source.Id
                    && item.RelationshipType == "HAS_MEMBER"
                    && item.ProjectionType == "direct"
                    && item.DeletedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var old in oldDirect)
            {
                old.DeletedAt = now;
                var inverse = await context.ManagedRelationships.SingleOrDefaultAsync(
                    item => item.TenantId == tenantId
                        && item.SourceObjectId == old.TargetObjectId
                        && item.TargetObjectId == source.Id
                        && item.RelationshipType == "MEMBER_OF"
                        && item.ProjectionType == "direct",
                    cancellationToken);
                if (inverse is not null)
                {
                    inverse.DeletedAt = now;
                }
            }
        }

        var mailboxDelegationComplete = source.ObjectType == "exchange.mailbox"
            && relationships.Any(item =>
                item.SourceExternalId == source.ExternalId
                && item.RelationshipType.StartsWith("MAILBOX_", StringComparison.Ordinal)
                && item.Coverage == "complete");
        if (mailboxDelegationComplete)
        {
            var observed = relationships
                .Where(item => item.RelationshipType.StartsWith("MAILBOX_", StringComparison.Ordinal))
                .Select(item => $"{item.RelationshipType}|{item.ProjectionType}|{item.TargetObjectType}|{item.TargetExternalId}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var oldDelegations = await context.ManagedRelationships
                .Where(item => item.TenantId == tenantId
                    && item.ProviderCode == providerCode
                    && item.SourceObjectId == source.Id
                    && item.RelationshipType.StartsWith("MAILBOX_")
                    && item.DeletedAt == null)
                .ToListAsync(cancellationToken);
            var targetIds = oldDelegations.Select(item => item.TargetObjectId).Distinct().ToArray();
            var targets = await context.ManagedObjects
                .Where(item => item.TenantId == tenantId && targetIds.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, cancellationToken);
            foreach (var old in oldDelegations)
            {
                if (!targets.TryGetValue(old.TargetObjectId, out var target)
                    || !observed.Contains(
                        $"{old.RelationshipType}|{old.ProjectionType}|{target.ObjectType}|{target.ExternalId}"))
                {
                    old.DeletedAt = now;
                }
            }
        }

        foreach (var relation in relationships)
        {
            var sourceObject = await context.ManagedObjects.SingleOrDefaultAsync(
                item => item.TenantId == tenantId
                    && item.ProviderCode == providerCode
                    && item.ExternalId == relation.SourceExternalId
                    && item.ObjectType == relation.SourceObjectType,
                cancellationToken);
            var targetObject = await context.ManagedObjects.SingleOrDefaultAsync(
                item => item.TenantId == tenantId
                    && item.ExternalId == relation.TargetExternalId
                    && item.ObjectType == relation.TargetObjectType,
                cancellationToken);
            if (sourceObject is null || targetObject is null)
            {
                continue;
            }

            await UpsertLiveRelationshipAsync(
                tenantId,
                providerCode,
                sourceObject.Id,
                targetObject.Id,
                relation.RelationshipType,
                relation.ProjectionType,
                relation.Coverage,
                relation.CoverageReason,
                relation.Properties,
                now,
                cancellationToken);
            if (relation.RelationshipType == "HAS_MEMBER")
            {
                await UpsertLiveRelationshipAsync(
                    tenantId,
                    providerCode,
                    targetObject.Id,
                    sourceObject.Id,
                    "MEMBER_OF",
                    relation.ProjectionType,
                    relation.Coverage,
                    relation.CoverageReason,
                    relation.Properties,
                    now,
                    cancellationToken);
            }
        }
    }

    private async Task UpsertLiveRelationshipAsync(
        Guid tenantId,
        string providerCode,
        Guid sourceId,
        Guid targetId,
        string type,
        string projection,
        string coverage,
        string? reason,
        IReadOnlyDictionary<string, object?> properties,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var item = await context.ManagedRelationships.SingleOrDefaultAsync(
            relation => relation.TenantId == tenantId
                && relation.ProviderCode == providerCode
                && relation.SourceObjectId == sourceId
                && relation.TargetObjectId == targetId
                && relation.RelationshipType == type
                && relation.ProjectionType == projection,
            cancellationToken);
        if (item is null)
        {
            item = new ManagedRelationship
            {
                Id = DeterministicGuid.Create($"mcop:relationship:{tenantId:D}:{sourceId:D}:{targetId:D}:{type}:{projection}"),
                TenantId = tenantId,
                ProviderCode = providerCode,
                SourceObjectId = sourceId,
                TargetObjectId = targetId,
                RelationshipType = type,
                ProjectionType = projection,
                Coverage = coverage,
                PropertiesJson = "{}"
            };
            context.ManagedRelationships.Add(item);
        }

        item.Coverage = coverage;
        item.CoverageReason = reason;
        item.PropertiesJson = Serialize(properties);
        item.CollectedAt = now;
        item.FreshUntil = now.AddMinutes(await FreshnessMinutesAsync(cancellationToken));
        item.DeletedAt = null;
    }

    private async Task<int> NextJobSequenceAsync(Guid jobId, CancellationToken cancellationToken) =>
        (await context.JobEvents
            .Where(item => item.JobId == jobId)
            .MaxAsync(item => (int?)item.Sequence, cancellationToken) ?? 0) + 1;

    private static string? ReadJsonString(string json, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }







    private async Task MarkMissingUserLicenseAssignmentsAsync(
        Guid tenantId,
        string providerCode,
        string userExternalId,
        IReadOnlyList<ProviderLicenseAssignment> observedAssignments,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var user = await context.ManagedObjects.SingleAsync(
            item => item.TenantId == tenantId
                && item.ProviderCode == providerCode
                && item.ObjectType == "identity.user"
                && item.ExternalId == userExternalId,
            cancellationToken);
        var observedKeys = observedAssignments
            .Select(item =>
                $"{item.ExternalSkuId}|{item.IsDirect}|{item.AssignedByGroupExternalId}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingAssignments = await context.UserLicenseAssignments
            .Where(item => item.TenantId == tenantId
                && item.ProviderCode == providerCode
                && item.UserObjectId == user.Id
                && item.DeletedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var item in existingAssignments)
        {
            var key = $"{item.ExternalSkuId}|{item.IsDirect}|{item.AssignedByGroupExternalId}";
            if (!observedKeys.Contains(key))
            {
                item.DeletedAt = now;
                item.CollectedAt = now;
                item.FreshUntil = now.AddMinutes(30);
                item.InventoryVersion++;
            }
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private async Task UpsertLicenseDataAsync(
        Guid tenantId,
        string providerCode,
        IReadOnlyList<ProviderLicenseSku> skus,
        IReadOnlyList<ProviderLicenseAssignment> assignments,
        DateTimeOffset now,
        Guid? syncRunId,
        CancellationToken cancellationToken)
    {
        var externalIds = assignments.Select(item => item.UserExternalId)
            .Concat(assignments
                .Where(item => item.AssignedByGroupExternalId is not null)
                .Select(item => item.AssignedByGroupExternalId!))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var objects = await context.ManagedObjects
            .Where(item => item.TenantId == tenantId
                && item.ProviderCode == providerCode
                && externalIds.Contains(item.ExternalId))
            .ToListAsync(cancellationToken);
        var objectMap = objects.ToDictionary(
            item => $"{item.ObjectType}:{item.ExternalId}",
            StringComparer.Ordinal);

        foreach (var source in skus)
        {
            var item = await context.LicenseSkus.SingleOrDefaultAsync(
                candidate => candidate.TenantId == tenantId
                    && candidate.ProviderCode == providerCode
                    && candidate.ExternalSkuId == source.ExternalSkuId,
                cancellationToken);
            if (item is null)
            {
                item = new LicenseSkuInventory
                {
                    Id = DeterministicGuid.Create($"mcop:license-sku:{tenantId:D}:{providerCode}:{source.ExternalSkuId}"),
                    TenantId = tenantId,
                    ProviderCode = providerCode,
                    ExternalSkuId = source.ExternalSkuId,
                    SkuPartNumber = source.SkuPartNumber,
                    CapabilityStatus = source.CapabilityStatus,
                    AppliesTo = source.AppliesTo,
                    ServicePlansJson = "[]"
                };
                context.LicenseSkus.Add(item);
            }

            item.SkuPartNumber = source.SkuPartNumber;
            item.CapabilityStatus = source.CapabilityStatus;
            item.AppliesTo = source.AppliesTo;
            item.EnabledUnits = source.EnabledUnits;
            item.WarningUnits = source.WarningUnits;
            item.SuspendedUnits = source.SuspendedUnits;
            item.LockedOutUnits = source.LockedOutUnits;
            item.ConsumedUnits = source.ConsumedUnits;
            item.ServicePlansJson = Serialize(source.ServicePlans);
            item.ProviderVersion = source.ProviderVersion;
            if (item.LastSyncRunId != syncRunId)
            {
                item.InventoryVersion++;
            }
            item.LastSyncRunId = syncRunId;
            item.CollectedAt = now;
            item.FreshUntil = now.AddMinutes(30);
            item.DeletedAt = source.Removed ? now : null;
        }

        foreach (var source in assignments)
        {
            if (!objectMap.TryGetValue($"identity.user:{source.UserExternalId}", out var user))
            {
                throw Problem(
                    409,
                    "license.userInventoryMissing",
                    "Licentie-inventory kon niet worden gekoppeld",
                    "Synchroniseer eerst de userinventory voor deze tenant.");
            }

            ManagedObject? group = null;
            if (source.AssignedByGroupExternalId is not null)
            {
                objectMap.TryGetValue($"identity.group:{source.AssignedByGroupExternalId}", out group);
            }

            var item = await context.UserLicenseAssignments.SingleOrDefaultAsync(
                candidate => candidate.TenantId == tenantId
                    && candidate.ProviderCode == providerCode
                    && candidate.UserObjectId == user.Id
                    && candidate.ExternalSkuId == source.ExternalSkuId
                    && candidate.IsDirect == source.IsDirect
                    && candidate.AssignedByGroupExternalId == source.AssignedByGroupExternalId,
                cancellationToken);
            if (item is null)
            {
                item = new UserLicenseAssignment
                {
                    Id = DeterministicGuid.Create(
                        $"mcop:user-license:{tenantId:D}:{providerCode}:{user.Id:D}:{source.ExternalSkuId}:{source.IsDirect}:{source.AssignedByGroupExternalId}"),
                    TenantId = tenantId,
                    ProviderCode = providerCode,
                    UserObjectId = user.Id,
                    ExternalSkuId = source.ExternalSkuId,
                    IsDirect = source.IsDirect,
                    AssignedByGroupExternalId = source.AssignedByGroupExternalId,
                    DisabledPlanIdsJson = "[]",
                    AssignmentState = "Active",
                    ServicePlanStatusesJson = "[]"
                };
                context.UserLicenseAssignments.Add(item);
            }

            item.AssignedByGroupObjectId = group?.Id;
            item.DisabledPlanIdsJson = Serialize(source.DisabledPlanIds);
            item.AssignmentState = source.AssignmentState;
            item.AssignmentError = source.AssignmentError;
            item.ServicePlanStatusesJson = Serialize(source.ServicePlanStatuses);
            item.ProviderVersion = source.ProviderVersion;
            if (item.LastSyncRunId != syncRunId)
            {
                item.InventoryVersion++;
            }
            item.LastSyncRunId = syncRunId;
            item.CollectedAt = now;
            item.FreshUntil = now.AddMinutes(30);
            item.DeletedAt = source.Removed ? now : null;
        }

        await context.SaveChangesAsync(cancellationToken);
    }


    private async Task AddBulkRunAsyncCoreAsync(
        BulkLicenseRun run,
        IReadOnlyList<BulkLicenseRow> rows,
        AuditEvent auditEvent,
        BulkImportLimits limits,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        var tenantRuns = context.BulkLicenseRuns
            .Where(item => item.TenantId == run.TenantId);
        var expiredRuns = context.Database.IsSqlite()
            ? (await tenantRuns.ToListAsync(cancellationToken))
                .Where(item => item.CreatedAt < limits.RetentionCutoff
                    && item.Status != "running"
                    && item.Status != "paused"
                    && item.Status != "awaitingResume"
                    && item.Status != "pausedThreshold")
                .ToList()
            : await tenantRuns
                .Where(item => item.CreatedAt < limits.RetentionCutoff
                    && item.Status != "running"
                    && item.Status != "paused"
                    && item.Status != "awaitingResume"
                    && item.Status != "pausedThreshold")
                .ToListAsync(cancellationToken);
        if (expiredRuns.Count > 0)
        {
            context.BulkLicenseRuns.RemoveRange(expiredRuns);
            context.AuditEvents.Add(CreateAudit(
                run.TenantId,
                run.ActorId,
                "BulkLicenseRetentionPruned",
                "bulkLicense.import",
                run.TenantId.ToString("D"),
                run.CorrelationId,
                "Verlopen bulklicentie-imports zijn volgens de begrensde retentie verwijderd.",
                new
                {
                    removedRuns = expiredRuns.Count,
                    limits.RetentionCutoff,
                    retentionDays = (limits.AppliedAt - limits.RetentionCutoff).TotalDays
                },
                limits.AppliedAt));
            await context.SaveChangesAsync(cancellationToken);
        }

        var actorRunCount = await context.BulkLicenseRuns.CountAsync(
            item => item.TenantId == run.TenantId && item.ActorId == run.ActorId,
            cancellationToken);
        var tenantRunCount = await context.BulkLicenseRuns.CountAsync(
            item => item.TenantId == run.TenantId,
            cancellationToken);
        var actorRowCount = await context.BulkLicenseRows.CountAsync(
            row => row.TenantId == run.TenantId
                && context.BulkLicenseRuns.Any(existing =>
                    existing.TenantId == run.TenantId
                    && existing.Id == row.BulkRunId
                    && existing.ActorId == run.ActorId),
            cancellationToken);
        var tenantRowCount = await context.BulkLicenseRows.CountAsync(
            row => row.TenantId == run.TenantId,
            cancellationToken);
        if (actorRunCount + 1 > limits.MaximumActorRuns
            || tenantRunCount + 1 > limits.MaximumTenantRuns
            || actorRowCount + rows.Count > limits.MaximumActorRows
            || tenantRowCount + rows.Count > limits.MaximumTenantRows)
        {
            throw new McopProblemException(
                429,
                "bulk.importQuotaExceeded",
                "Bulkimportquotum bereikt",
                "Verwijder of laat oude bulkimports verlopen voordat een nieuwe import wordt gestart.",
                new Dictionary<string, object?>
                {
                    ["maximumActorRuns"] = limits.MaximumActorRuns,
                    ["maximumTenantRuns"] = limits.MaximumTenantRuns,
                    ["maximumActorRows"] = limits.MaximumActorRows,
                    ["maximumTenantRows"] = limits.MaximumTenantRows
                });
        }

        context.BulkLicenseRuns.Add(run);
        context.BulkLicenseRows.AddRange(rows);
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }



    private async Task SaveBulkRunAsyncCoreAsync(
        BulkLicenseRun run,
        IReadOnlyList<BulkLicenseRow> rows,
        AuditEvent? auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var trackedRun = await context.BulkLicenseRuns.SingleAsync(
            item => item.TenantId == run.TenantId && item.Id == run.Id,
            cancellationToken);
        context.Entry(trackedRun).CurrentValues.SetValues(run);
        var rowIds = rows.Select(item => item.Id).ToArray();
        var trackedRows = await context.BulkLicenseRows
            .Where(item => item.TenantId == run.TenantId
                && item.BulkRunId == run.Id
                && rowIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        foreach (var row in rows)
        {
            if (trackedRows.TryGetValue(row.Id, out var tracked))
            {
                context.Entry(tracked).CurrentValues.SetValues(row);
            }
        }

        if (auditEvent is not null)
        {
            context.AuditEvents.Add(auditEvent);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private Task<ProviderConnection> GetTrackedConnectionAsync(
        Guid tenantId,
        Guid connectionId,
        CancellationToken cancellationToken) =>
        context.ProviderConnections.SingleAsync(
            item => item.TenantId == tenantId && item.Id == connectionId,
            cancellationToken);

    private static void ApplyConnectionUpdate(
        ProviderConnection connection,
        ProviderConnectionUpdate update)
    {
        connection.AuthMode = update.AuthMode;
        connection.Status = update.Status;
        connection.ConfigurationJson = update.ConfigurationJson;
        connection.HealthJson = update.HealthJson;
        connection.ModuleOrApiVersionsJson = update.ModuleOrApiVersionsJson;
        connection.LastHealthAt = update.LastHealthAt;
        connection.LastSuccessAt = update.LastSuccessAt;
        connection.UpdatedAt = update.UpdatedAt;
        connection.RowVersion++;
    }

    private async Task ApplyInventoryScopeHealthAsync(
        InventorySyncRun run,
        InventoryScopeHealthUpdate update,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var connection = await context.ProviderConnections.SingleOrDefaultAsync(
            item => item.TenantId == run.TenantId && item.ProviderCode == run.ProviderCode,
            cancellationToken);
        if (connection is null)
        {
            return;
        }

        var providerConnectivity = ReadProviderConnectivity(connection.HealthJson) ?? connection.Status;
        var providerDiagnostics = ReadProviderDiagnostics(connection.HealthJson);

        var scopeHealth = await context.ProviderInventoryScopeHealth.SingleOrDefaultAsync(
            item => item.TenantId == run.TenantId
                && item.ProviderConnectionId == connection.Id
                && item.Scope == run.Scope,
            cancellationToken);
        if (scopeHealth is null)
        {
            scopeHealth = new ProviderInventoryScopeHealth
            {
                Id = DeterministicGuid.Create($"mcop:provider-scope-health:{run.TenantId:D}:{connection.Id:D}:{run.Scope}"),
                TenantId = run.TenantId,
                ProviderConnectionId = connection.Id,
                ProviderCode = run.ProviderCode,
                Scope = run.Scope,
                ConnectivityStatus = update.ConnectivityStatus,
                HealthStatus = update.HealthStatus,
                DiagnosticsJson = "[]",
                LastRunId = run.Id,
                LastCheckedAt = now,
                RowVersion = 1
            };
            context.ProviderInventoryScopeHealth.Add(scopeHealth);
        }
        else
        {
            scopeHealth.ConnectivityStatus = update.ConnectivityStatus;
            scopeHealth.HealthStatus = update.HealthStatus;
            scopeHealth.LastRunId = run.Id;
            scopeHealth.LastCheckedAt = now;
            scopeHealth.RowVersion++;
        }

        scopeHealth.DiagnosticsJson = Serialize(new[] { update.Diagnostic[..Math.Min(update.Diagnostic.Length, 1000)] });
        if (update.ConnectivityStatus == "connected")
        {
            scopeHealth.LastSuccessAt = now;
        }
        else
        {
            scopeHealth.LastFailureAt = now;
        }

        await context.SaveChangesAsync(cancellationToken);
        var scopes = await context.ProviderInventoryScopeHealth.AsNoTracking()
            .Where(item => item.TenantId == run.TenantId && item.ProviderConnectionId == connection.Id)
            .OrderBy(item => item.Scope)
            .ToListAsync(cancellationToken);
        ApplyProviderHealthAggregate(
            connection,
            scopes,
            providerConnectivity,
            providerDiagnostics,
            now,
            incrementVersion: true);
    }

    private async Task OverlayInventoryScopeHealthAsync(
        ProviderConnection connection,
        ProviderConnectionUpdate connectionUpdate,
        CancellationToken cancellationToken)
    {
        var scopes = await context.ProviderInventoryScopeHealth.AsNoTracking()
            .Where(item => item.TenantId == connection.TenantId && item.ProviderConnectionId == connection.Id)
            .OrderBy(item => item.Scope)
            .ToListAsync(cancellationToken);
        if (scopes.Count == 0)
        {
            return;
        }

        ApplyProviderHealthAggregate(
            connection,
            scopes,
            connectionUpdate.Status,
            ReadProviderDiagnostics(connectionUpdate.HealthJson),
            connectionUpdate.UpdatedAt,
            incrementVersion: false);
    }

    private static void ApplyProviderHealthAggregate(
        ProviderConnection connection,
        IReadOnlyList<ProviderInventoryScopeHealth> scopes,
        string providerConnectivity,
        IReadOnlyList<string> providerDiagnostics,
        DateTimeOffset now,
        bool incrementVersion)
    {
        var hasScopeFailure = scopes.Any(item => item.ConnectivityStatus is "degraded" or "unavailable");
        connection.Status = providerConnectivity switch
        {
            "notConfigured" or "connecting" or "reauthenticationRequired" or "incompatible" or "disabled" =>
                providerConnectivity,
            "unavailable" => "unavailable",
            "degraded" => "degraded",
            "connected" when hasScopeFailure => "degraded",
            "connected" => "connected",
            _ when hasScopeFailure => "degraded",
            _ => providerConnectivity
        };

        var normalizedProviderDiagnostics = providerDiagnostics
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item[..Math.Min(item.Length, 1000)])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        var diagnostics = normalizedProviderDiagnostics
            .Concat(scopes.SelectMany(item => DeserializeStringArray(item.DiagnosticsJson)
                .Select(diagnostic => $"{item.Scope}: {diagnostic}")))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        connection.HealthJson = JsonSerializer.Serialize(
            new
            {
                providerConnectivity,
                providerDiagnostics = normalizedProviderDiagnostics,
                diagnostics,
                inventoryScopes = scopes.Select(item => new
                {
                    scope = item.Scope,
                    connectivity = item.ConnectivityStatus,
                    health = item.HealthStatus,
                    diagnostics = DeserializeStringArray(item.DiagnosticsJson),
                    item.LastCheckedAt,
                    item.LastSuccessAt,
                    item.LastFailureAt,
                    item.LastRunId
                }).ToArray()
            },
            JsonOptions);
        var latestScopeHealth = scopes.Max(item => item.LastCheckedAt);
        if (connection.LastHealthAt is null || latestScopeHealth > connection.LastHealthAt)
        {
            connection.LastHealthAt = latestScopeHealth;
        }

        var latestScopeSuccess = scopes.Max(item => item.LastSuccessAt);
        if (latestScopeSuccess is not null
            && (connection.LastSuccessAt is null || latestScopeSuccess > connection.LastSuccessAt))
        {
            connection.LastSuccessAt = latestScopeSuccess;
        }

        if (now > connection.UpdatedAt)
        {
            connection.UpdatedAt = now;
        }

        if (incrementVersion)
        {
            connection.RowVersion++;
        }
    }

    private static string? ReadProviderConnectivity(string healthJson)
    {
        try
        {
            using var document = JsonDocument.Parse(healthJson);
            return document.RootElement.TryGetProperty("providerConnectivity", out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> ReadProviderDiagnostics(string healthJson)
    {
        try
        {
            using var document = JsonDocument.Parse(healthJson);
            var root = document.RootElement;
            var property = root.TryGetProperty("providerDiagnostics", out var providerDiagnostics)
                ? providerDiagnostics
                : root.TryGetProperty("diagnostics", out var diagnostics)
                    ? diagnostics
                    : default;
            return property.ValueKind == JsonValueKind.Array
                ? property.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString())
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item!)
                    .ToArray()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task RenewInventoryLeaseAsync(
        InventorySyncRun run,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (run.LeaseId is null || string.IsNullOrWhiteSpace(run.LeaseOwner))
        {
            throw Problem(
                409,
                "inventory.leaseInvalid",
                "Inventorylease geweigerd",
                "De inventoryrun bevat geen geldige lease-identiteit.");
        }

        var leaseQuery = context.InventorySyncRuns.Where(item =>
            item.TenantId == run.TenantId
            && item.Id == run.Id
            && item.LeaseId == run.LeaseId
            && item.LeaseOwner == run.LeaseOwner
            && (item.Status == "running" || item.Status == "cancelRequested"));
        if (context.Database.IsSqlite())
        {
            var current = await leaseQuery.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            if (current is null)
            {
                throw Problem(
                    409,
                    "inventory.leaseInvalid",
                    "Inventorylease geweigerd",
                    "De lease is gewijzigd of hoort bij een andere inventoryworker.");
            }

            VerifyInventoryLease(current, run, now);
            leaseQuery = leaseQuery.Where(item => item.LeaseExpiresAt == current.LeaseExpiresAt);
        }
        else
        {
            leaseQuery = leaseQuery.Where(item => item.LeaseExpiresAt != null && item.LeaseExpiresAt > now);
        }

        var expiresAt = now.Add(InventoryRunDurabilityPolicy.LeaseDuration);
        var affected = await leaseQuery.ExecuteUpdateAsync(
            setters => setters
                .SetProperty(item => item.HeartbeatAt, now)
                .SetProperty(item => item.LeaseExpiresAt, expiresAt),
            cancellationToken);
        if (affected != 1)
        {
            throw Problem(
                409,
                "inventory.leaseInvalid",
                "Inventorylease geweigerd",
                "De lease is verlopen, gewijzigd of hoort bij een andere inventoryworker.");
        }

        run.HeartbeatAt = now;
        run.LeaseExpiresAt = expiresAt;
    }

    private static void VerifyInventoryLease(
        InventorySyncRun persisted,
        InventorySyncRun claimed,
        DateTimeOffset now)
    {
        if (persisted.Status is not ("running" or "cancelRequested")
            || persisted.LeaseId is null
            || claimed.LeaseId is null
            || persisted.LeaseExpiresAt is null
            || persisted.LeaseExpiresAt <= now
            || !SameInventoryLease(persisted, claimed))
        {
            throw Problem(
                409,
                "inventory.leaseInvalid",
                "Inventorylease geweigerd",
                "De lease is verlopen, gewijzigd of hoort bij een andere inventoryworker.");
        }
    }

    private static bool SameInventoryLease(InventorySyncRun persisted, InventorySyncRun claimed) =>
        persisted.LeaseId == claimed.LeaseId
        && !string.IsNullOrWhiteSpace(persisted.LeaseOwner)
        && string.Equals(persisted.LeaseOwner, claimed.LeaseOwner, StringComparison.Ordinal);

    private static bool IsTerminalInventoryStatus(string status) =>
        status is "succeeded" or "partiallySucceeded" or "failed" or "cancelled";

    private static bool IsInventoryLeaseUniquenessConflict(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
        || exception is SqliteException { SqliteErrorCode: 19 }
        || exception is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } }
        || exception is DbUpdateException { InnerException: SqliteException { SqliteErrorCode: 19 } };

    private static IReadOnlyList<NormalizedProviderError> DeserializeErrors(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<NormalizedProviderError[]>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> DeserializeStringArray(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void VerifyLease(
        Job job,
        string leaseId,
        string executionGrant,
        DateTimeOffset now)
    {
        if (job.Status is not ("leased" or "running" or "cancelRequested")
            || job.LeaseId is null
            || job.ExecutionGrantHash is null
            || job.LeaseExpiresAt is null
            || !string.Equals(job.LeaseId, leaseId, StringComparison.Ordinal)
            || job.LeaseExpiresAt <= now
            || !FixedEquals(job.ExecutionGrantHash, Hash(executionGrant)))
        {
            throw Problem(
                409,
                "worker.leaseInvalid",
                "Joblease geweigerd",
                "De lease is verlopen, gewijzigd of hoort bij een andere worker.");
        }
    }

    private static void VerifyTerminalLeaseIdentity(
        Job job,
        string leaseId,
        string executionGrant)
    {
        if (job.LeaseId is null
            || job.ExecutionGrantHash is null
            || !string.Equals(job.LeaseId, leaseId, StringComparison.Ordinal)
            || !FixedEquals(job.ExecutionGrantHash, Hash(executionGrant)))
        {
            throw Problem(
                409,
                "worker.leaseInvalid",
                "Joblease geweigerd",
                "Alleen dezelfde lease mag een idempotente terminale bevestiging herhalen.");
        }
    }

    private static AuditEvent CreateAudit(
        Guid tenantId,
        Guid? actorId,
        string eventType,
        string? targetType,
        string? targetId,
        string correlationId,
        string summary,
        object payload,
        DateTimeOffset occurredAt)
    {
        var payloadJson = Serialize(payload);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = actorId,
            OccurredAt = occurredAt,
            EventType = eventType,
            TargetType = targetType,
            TargetId = targetId,
            CorrelationId = correlationId,
            Classification = "internal",
            Summary = summary,
            PayloadJson = payloadJson,
            PayloadHash = Hash(payloadJson)
        };
    }

    private static bool FixedEquals(string left, string right) =>
        left.Length == right.Length
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(left),
            Encoding.UTF8.GetBytes(right));

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static McopProblemException Problem(int status, string code, string title, string detail) =>
        new(status, code, title, detail);
}
