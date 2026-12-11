using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public sealed class EfWorkflowStore(McopDbContext context) : IWorkflowStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> TerminalRunStatuses =
        new(["succeeded", "failed", "partiallySucceeded", "cancelled", "needsManualIntervention"], StringComparer.Ordinal);

    public async Task EnsureDefinitionsAsync(CancellationToken cancellationToken)
    {
        foreach (var model in M7WorkflowCatalog.Definitions)
        {
            var existing = await context.WorkflowDefinitions.SingleOrDefaultAsync(
                item => item.Code == model.Code && item.Version == model.Version,
                cancellationToken);
            var definitionJson = M7WorkflowCatalog.Serialize(model);
            var definitionHash = M7WorkflowCatalog.Hash(model);
            if (existing is null)
            {
                context.WorkflowDefinitions.Add(new WorkflowDefinition
                {
                    Id = DeterministicGuid.Create($"mcop:workflow-definition:{model.Code}:v{model.Version}"),
                    Code = model.Code,
                    Version = model.Version,
                    Name = model.Name,
                    Risk = model.Risk,
                    Availability = model.Availability,
                    DefinitionJson = definitionJson,
                    DefinitionHash = definitionHash,
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
            else if (!FixedEquals(existing.DefinitionHash, definitionHash)
                || !JsonSemanticallyEquals(existing.DefinitionJson, definitionJson))
            {
                throw new InvalidOperationException(
                    $"Immutable workflowdefinition {model.Code} v{model.Version} wijkt af. Publiceer een nieuwe versie.");
            }
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static bool JsonSemanticallyEquals(string left, string right)
    {
        try
        {
            return JsonNode.DeepEquals(JsonNode.Parse(left), JsonNode.Parse(right));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<WorkflowDefinition>> ListDefinitionsAsync(
        CancellationToken cancellationToken) =>
        await context.WorkflowDefinitions.AsNoTracking()
            .OrderBy(item => item.Code)
            .ThenBy(item => item.Version)
            .ToListAsync(cancellationToken);

    public Task<WorkflowDefinition?> GetDefinitionAsync(
        string code,
        int version,
        CancellationToken cancellationToken) =>
        context.WorkflowDefinitions.AsNoTracking().SingleOrDefaultAsync(
            item => item.Code == code && item.Version == version,
            cancellationToken);

    public async Task<WorkflowPreflightData> InspectAsync(
        Guid tenantId,
        string workflowCode,
        IReadOnlyDictionary<string, JsonElement> input,
        CancellationToken cancellationToken)
    {
        var connections = await context.ProviderConnections.AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .ToListAsync(cancellationToken);
        var providerStatuses = connections
            .GroupBy(item => item.ProviderCode, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(item => item.LastHealthAt).First().Status,
                StringComparer.Ordinal);

        ManagedObject? target = null;
        ManagedObject? mailbox = null;
        ManagedObject? duplicate = null;
        BulkLicenseRun? bulkRun = null;
        IReadOnlyList<ManagedRelationship> relationships = [];
        IReadOnlyList<UserLicenseAssignment> assignments = [];
        var groupIds = ReadGuidArray(input, "groupObjectIds");
        var skuIds = ReadStringArray(input, "licenseSkuIds");

        if (workflowCode == McopConstants.OnboardingWorkflowCode)
        {
            var upn = ReadString(input, "userPrincipalName");
            if (!string.IsNullOrWhiteSpace(upn))
            {
                duplicate = await context.ManagedObjects.AsNoTracking().SingleOrDefaultAsync(
                    item => item.TenantId == tenantId
                        && item.ObjectType == "identity.user"
                        && item.DeletedAt == null
                        && item.CanonicalName == upn,
                    cancellationToken);
            }
        }
        else if (workflowCode == McopConstants.OffboardingWorkflowCode
            && ReadGuid(input, "userObjectId") is Guid userId)
        {
            target = await context.ManagedObjects.AsNoTracking().SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.Id == userId,
                cancellationToken);
            relationships = await context.ManagedRelationships.AsNoTracking()
                .Where(item => item.TenantId == tenantId
                    && item.DeletedAt == null
                    && (item.SourceObjectId == userId || item.TargetObjectId == userId))
                .ToListAsync(cancellationToken);
            assignments = await context.UserLicenseAssignments.AsNoTracking()
                .Where(item => item.TenantId == tenantId
                    && item.UserObjectId == userId
                    && item.DeletedAt == null)
                .ToListAsync(cancellationToken);
            var mailboxId = relationships
                .Where(item => item.RelationshipType is "HAS_MAILBOX" or "MAILBOX_OF")
                .Select(item => item.SourceObjectId == userId ? item.TargetObjectId : item.SourceObjectId)
                .FirstOrDefault();
            if (mailboxId != Guid.Empty)
            {
                mailbox = await context.ManagedObjects.AsNoTracking().SingleOrDefaultAsync(
                    item => item.TenantId == tenantId
                        && item.Id == mailboxId
                        && item.ObjectType == "exchange.mailbox"
                        && item.DeletedAt == null,
                    cancellationToken);
            }
        }
        else if (workflowCode == McopConstants.BulkLicensingWorkflowCode
            && ReadGuid(input, "bulkRunId") is Guid bulkRunId)
        {
            bulkRun = await context.BulkLicenseRuns.AsNoTracking().SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.Id == bulkRunId,
                cancellationToken);
        }

        var groups = groupIds.Count == 0
            ? []
            : await context.ManagedObjects.AsNoTracking()
                .Where(item => item.TenantId == tenantId
                    && groupIds.Contains(item.Id)
                    && item.ObjectType == "identity.group"
                    && item.DeletedAt == null)
                .OrderBy(item => item.ExternalId)
                .ToListAsync(cancellationToken);
        var skus = skuIds.Count == 0
            ? []
            : await context.LicenseSkus.AsNoTracking()
                .Where(item => item.TenantId == tenantId
                    && skuIds.Contains(item.ExternalSkuId)
                    && item.DeletedAt == null)
                .OrderBy(item => item.ExternalSkuId)
                .ToListAsync(cancellationToken);
        return new WorkflowPreflightData(
            target,
            mailbox,
            duplicate,
            groups,
            skus,
            relationships,
            assignments,
            bulkRun,
            providerStatuses);
    }

    public Task SavePreviewAsync(
        WorkflowPreview preview,
        AuditEvent audit,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => SavePreviewAsyncCoreAsync(preview, audit, token),
            cancellationToken);

    private async Task SavePreviewAsyncCoreAsync(
        WorkflowPreview preview,
        AuditEvent audit,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        context.WorkflowPreviews.Add(preview);
        context.AuditEvents.Add(audit);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<WorkflowPreview?> GetPreviewAsync(
        Guid tenantId,
        Guid previewId,
        CancellationToken cancellationToken) =>
        context.WorkflowPreviews.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Id == previewId,
            cancellationToken);

    public async Task<bool> IsPreviewCurrentAsync(
        WorkflowPreview preview,
        CancellationToken cancellationToken)
    {
        var definition = await context.WorkflowDefinitions.AsNoTracking().SingleAsync(
            item => item.Id == preview.WorkflowDefinitionId,
            cancellationToken);
        var input = DeserializeElements(preview.InputJson);
        var current = await InspectAsync(preview.TenantId, definition.Code, input, cancellationToken);
        using var snapshot = JsonDocument.Parse(preview.SnapshotJson);
        var root = snapshot.RootElement;
        if (definition.Code == McopConstants.OnboardingWorkflowCode)
        {
            return current.Duplicate is null
                && ProvidersMatch(root, current.ProviderStatuses)
                && CollectionVersionsMatch(root, "groups", current.Groups.Select(item => (item.Id, item.ProviderVersion)))
                && SkuVersionsMatch(root, current.Skus);
        }

        if (definition.Code == McopConstants.OffboardingWorkflowCode)
        {
            return ObjectVersionMatches(root, "target", current.Target)
                && ObjectVersionMatches(root, "mailbox", current.Mailbox)
                && ProvidersMatch(root, current.ProviderStatuses);
        }

        if (definition.Code == McopConstants.BulkLicensingWorkflowCode)
        {
            if (!root.TryGetProperty("bulkRun", out var bulk)
                || bulk.ValueKind != JsonValueKind.Object
                || current.BulkRun is null)
            {
                return false;
            }

            return bulk.GetProperty("id").GetGuid() == current.BulkRun.Id
                && string.Equals(
                    bulk.GetProperty("status").GetString(),
                    current.BulkRun.Status,
                    StringComparison.Ordinal)
                && string.Equals(
                    bulk.GetProperty("previewFingerprint").GetString(),
                    current.BulkRun.PreviewFingerprint,
                    StringComparison.Ordinal);
        }

        return false;
    }

    public async Task<WorkflowAggregateData?> FindRunByIdempotencyAsync(
        Guid tenantId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var run = await context.WorkflowRuns.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.IdempotencyKey == idempotencyKey,
            cancellationToken);
        return run is null ? null : await AggregateAsync(run, cancellationToken);
    }

    public Task<WorkflowAggregateData> CommitRunAsync(
        WorkflowRun run,
        WorkflowConfirmation confirmation,
        IReadOnlyList<WorkflowStepRun> steps,
        IReadOnlyList<AuditEvent> audits,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => CommitRunAsyncCoreAsync(run, confirmation, steps, audits, token),
            cancellationToken);

    private async Task<WorkflowAggregateData> CommitRunAsyncCoreAsync(
        WorkflowRun run,
        WorkflowConfirmation confirmation,
        IReadOnlyList<WorkflowStepRun> steps,
        IReadOnlyList<AuditEvent> audits,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var preview = await context.WorkflowPreviews.SingleAsync(
            item => item.TenantId == run.TenantId && item.Id == run.PreviewId,
            cancellationToken);
        if (preview.ConsumedAt is not null)
        {
            throw new McopProblemException(
                409,
                "workflow.previewConsumed",
                "Workflowpreview al gebruikt",
                "Maak een nieuwe preview.");
        }

        preview.ConsumedAt = run.CreatedAt;
        preview.Status = "consumed";
        context.WorkflowRuns.Add(run);
        context.WorkflowConfirmations.Add(confirmation);
        context.WorkflowStepRuns.AddRange(steps);
        context.AuditEvents.AddRange(audits);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new WorkflowAggregateData(
            await context.WorkflowDefinitions.AsNoTracking().SingleAsync(
                item => item.Id == run.WorkflowDefinitionId,
                cancellationToken),
            run,
            steps);
    }

    public async Task<WorkflowAggregateData?> GetRunAsync(
        Guid tenantId,
        Guid runId,
        CancellationToken cancellationToken)
    {
        var run = await context.WorkflowRuns.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Id == runId,
            cancellationToken);
        return run is null ? null : await AggregateAsync(run, cancellationToken);
    }

    public async Task<WorkflowAggregateData> RequestCancellationAsync(
        Guid tenantId,
        Guid actorId,
        Guid runId,
        string reason,
        string correlationId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var run = await RequiredOwnedRunAsync(
                tenantId,
                actorId,
                runId,
                cancellationToken);
            if (TerminalRunStatuses.Contains(run.Status))
            {
                return await AggregateAsync(run, cancellationToken);
            }

            run.Status = "cancelRequested";
            run.CancellationReason = reason;
            run.CancellationRequestedAt = now;
            run.UpdatedAt = now;
            run.RowVersion++;
            context.AuditEvents.Add(Audit(
                tenantId,
                actorId,
                "WorkflowCancellationRequested",
                runId,
                correlationId,
                "Workflowcancellation is aangevraagd; actieve typed operation wordt eerst begrensd afgerond.",
                new { workflowRunId = runId, reason },
                now));
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return await AggregateAsync(run, cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                context.ChangeTracker.Clear();
                if (attempt == 3)
                {
                    break;
                }
            }
        }

        throw new McopProblemException(
            409,
            "workflow.concurrentUpdate",
            "Workflow gelijktijdig gewijzigd",
            "De worker wijzigde deze run gelijktijdig; laad de actuele status en probeer opnieuw.");
    }

    public Task<WorkflowAggregateData> ResumeAsync(
        Guid tenantId,
        Guid actorId,
        Guid runId,
        string reason,
        IReadOnlyDictionary<string, JsonElement>? checkpointInput,
        string correlationId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => ResumeAsyncCoreAsync(tenantId, actorId, runId, reason, checkpointInput, correlationId, now, token),
            cancellationToken);

    private async Task<WorkflowAggregateData> ResumeAsyncCoreAsync(
        Guid tenantId,
        Guid actorId,
        Guid runId,
        string reason,
        IReadOnlyDictionary<string, JsonElement>? checkpointInput,
        string correlationId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var run = await RequiredOwnedRunAsync(tenantId, actorId, runId, cancellationToken);
        if (run.Status != "waiting")
        {
            throw new McopProblemException(
                409,
                "workflow.resumeStateInvalid",
                "Workflow niet hervatbaar",
                "Alleen een niet-terminale, expliciet wachtende workflow kan worden hervat.");
        }

        var steps = await context.WorkflowStepRuns
            .Where(item => item.TenantId == tenantId && item.WorkflowRunId == runId)
            .OrderBy(item => item.Sequence)
            .ToListAsync(cancellationToken);
        var resumable = steps.FirstOrDefault(item => item.Status is "waiting" or "failed");
        if (resumable is null)
        {
            throw new McopProblemException(
                409,
                "workflow.noResumableStep",
                "Geen hervatbare stap",
                "De workflow bevat geen wachtende of mislukte stap.");
        }

        resumable.Status = "pending";
        resumable.ErrorCode = null;
        resumable.SafeMessage = $"Handmatig hervat: {reason}";
        resumable.Retryable = false;
        resumable.NextAttemptAt = null;
        resumable.WaitingSince = null;
        resumable.ConsecutiveWaitCount = 0;
        resumable.LastWaitAuditAt = null;
        resumable.LastWaitAuditCode = null;
        resumable.LeaseExpiresAt = null;
        resumable.LastHeartbeatAt = null;
        resumable.EffectStartedAt = null;
        resumable.CompletionFingerprint = null;
        resumable.StartedAt = null;
        resumable.CompletedAt = null;
        resumable.UpdatedAt = now;
        if (checkpointInput is not null)
        {
            resumable.InputJson = Serialize(checkpointInput);
        }

        run.Status = "queued";
        run.CurrentStepId = resumable.StepId;
        run.NextAttemptAt = null;
        run.CompletedAt = null;
        run.ReportJson = "{}";
        run.ReportHash = null;
        run.UpdatedAt = now;
        run.RowVersion++;
        context.AuditEvents.Add(Audit(
            tenantId,
            actorId,
            "WorkflowResumed",
            runId,
            correlationId,
            "De herstelbare workflowstap is expliciet hervat.",
            new { workflowRunId = runId, stepId = resumable.StepId, reason },
            now));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new WorkflowAggregateData(
            await context.WorkflowDefinitions.AsNoTracking().SingleAsync(
                item => item.Id == run.WorkflowDefinitionId,
                cancellationToken),
            run,
            steps);
    }

    public Task ReconcileExpiredStepLeasesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => ReconcileExpiredStepLeasesAsyncCoreAsync(now, token),
            cancellationToken);

    private async Task ReconcileExpiredStepLeasesAsyncCoreAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        List<WorkflowStepRun> expired;
        if (context.Database.IsSqlite())
        {
            var active = await context.WorkflowStepRuns
                .Where(item => item.Status == "running" && item.LeaseExpiresAt != null)
                .Take(1000)
                .ToListAsync(cancellationToken);
            expired = active
                .Where(item => item.LeaseExpiresAt <= now)
                .OrderBy(item => item.LeaseExpiresAt)
                .Take(100)
                .ToList();
        }
        else
        {
            expired = await context.WorkflowStepRuns
                .Where(item => item.Status == "running"
                    && item.LeaseExpiresAt != null
                    && item.LeaseExpiresAt <= now)
                .OrderBy(item => item.LeaseExpiresAt)
                .Take(100)
                .ToListAsync(cancellationToken);
        }
        foreach (var step in expired)
        {
            var run = await context.WorkflowRuns.SingleAsync(
                item => item.TenantId == step.TenantId && item.Id == step.WorkflowRunId,
                cancellationToken);
            var attempt = await context.WorkflowStepAttempts.SingleOrDefaultAsync(
                item => item.WorkflowStepRunId == step.Id
                    && item.Attempt == step.Attempt
                    && item.CompletedAt == null,
                cancellationToken);
            var effectMayBeUnknown = step.Mutating && step.EffectStartedAt is not null;
            if (effectMayBeUnknown)
            {
                const string code = "workflow.stepOutcomeUnknown";
                const string message = "De workerlease verliep nadat een muterend effect mogelijk gestart was; automatische herhaling is geblokkeerd.";
                step.Status = "needsManualIntervention";
                step.ErrorCode = code;
                step.SafeMessage = message;
                step.Retryable = false;
                step.NextAttemptAt = null;
                step.CompletedAt = now;
                if (attempt is not null)
                {
                    attempt.Status = "needsManualIntervention";
                    attempt.ErrorCode = code;
                    attempt.SafeMessage = message;
                    attempt.CompletedAt = now;
                }

                var steps = await context.WorkflowStepRuns
                    .Where(item => item.WorkflowRunId == run.Id)
                    .OrderBy(item => item.Sequence)
                    .ToListAsync(cancellationToken);
                FinalizeRun(run, steps, "needsManualIntervention", now, message);
                context.AuditEvents.Add(Audit(
                    run.TenantId,
                    run.ActorId,
                    "WorkflowStepOutcomeUnknown",
                    run.Id,
                    run.CorrelationId,
                    message,
                    new
                    {
                        workflowRunId = run.Id,
                        stepId = step.StepId,
                        step.ActionCode,
                        step.Attempt,
                        step.LeaseOwner,
                        effectStartedAt = step.EffectStartedAt,
                        leaseExpiredAt = step.LeaseExpiresAt,
                        automaticRetryBlocked = true
                    },
                    now));
            }
            else
            {
                const string code = "workflow.stepLeaseExpired";
                const string message = "De workerlease verliep vóór een muterend effect; de stap wordt met begrensde backoff opnieuw aangeboden.";
                if (attempt is not null)
                {
                    attempt.Status = "interrupted";
                    attempt.ErrorCode = code;
                    attempt.SafeMessage = message;
                    attempt.CompletedAt = now;
                }

                step.ErrorCode = code;
                step.SafeMessage = message;
                step.Retryable = true;
                step.StartedAt = null;
                step.EffectStartedAt = null;
                step.CompletionFingerprint = null;
                step.WaitingSince ??= now;
                step.ConsecutiveWaitCount++;
                if (run.Status == "cancelRequested")
                {
                    step.Status = "pending";
                    step.NextAttemptAt = null;
                }
                else if (now - step.WaitingSince.Value >= WorkflowStepDurabilityPolicy.MaximumWaitElapsed)
                {
                    step.Status = "failed";
                    step.ErrorCode = "workflow.stepRecoveryTimeout";
                    step.SafeMessage = "De stap kon binnen de maximale herstelduur niet veilig vóór uitvoering worden gestart.";
                    step.Retryable = false;
                    step.NextAttemptAt = null;
                    step.CompletedAt = now;
                    if (attempt is not null)
                    {
                        attempt.Status = "failed";
                        attempt.ErrorCode = step.ErrorCode;
                        attempt.SafeMessage = step.SafeMessage;
                    }
                    var steps = await context.WorkflowStepRuns
                        .Where(item => item.WorkflowRunId == run.Id)
                        .OrderBy(item => item.Sequence)
                        .ToListAsync(cancellationToken);
                    var hasPermanentEffect = steps.Any(item =>
                        item.Status == "succeeded" && item.ActionCode is not null);
                    FinalizeRun(run, steps, hasPermanentEffect ? "partiallySucceeded" : "failed", now, step.SafeMessage);
                }
                else
                {
                    var retryAt = now.Add(Backoff(step));
                    step.Status = "waiting";
                    step.NextAttemptAt = retryAt;
                    step.CompletedAt = null;
                    run.Status = "waiting";
                    run.NextAttemptAt = retryAt;
                    run.UpdatedAt = now;
                    run.RowVersion++;
                }
            }

            step.LeaseExpiresAt = null;
            step.LastHeartbeatAt = null;
            step.UpdatedAt = now;
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<WorkflowStepClaimData?> ClaimNextStepAsync(
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => ClaimNextStepAsyncCoreAsync(workerId, now, token),
            cancellationToken);

    private async Task<WorkflowStepClaimData?> ClaimNextStepAsyncCoreAsync(
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workerId) || workerId.Length > 128)
        {
            throw new ArgumentException("Een begrensde workflowworker-ID is verplicht.", nameof(workerId));
        }

        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        // De due-filter hoort vóór de begrenzing: anders blokkeren honderd nog niet
        // opeisbare waiting-runs permanent iedere nieuwere queued run.
        List<WorkflowRun> candidates;
        if (context.Database.IsSqlite())
        {
            var candidateSet = await context.WorkflowRuns
                .Where(item => item.Status == "queued"
                    || item.Status == "running"
                    || item.Status == "waiting")
                .Take(1000)
                .ToListAsync(cancellationToken);
            candidates = candidateSet
                .Where(item => item.Status != "waiting"
                    || (item.NextAttemptAt is not null && item.NextAttemptAt <= now))
                .OrderBy(item => item.CreatedAt)
                .Take(100)
                .ToList();
        }
        else
        {
            candidates = await context.WorkflowRuns
                .Where(item => item.Status == "queued"
                    || item.Status == "running"
                    || (item.Status == "waiting"
                        && item.NextAttemptAt != null
                        && item.NextAttemptAt <= now))
                .OrderBy(item => item.CreatedAt)
                .Take(100)
                .ToListAsync(cancellationToken);
        }

        foreach (var run in candidates)
        {
            var steps = await context.WorkflowStepRuns
                .Where(item => item.WorkflowRunId == run.Id)
                .OrderBy(item => item.Sequence)
                .ToListAsync(cancellationToken);
            if (steps.All(item => item.Status is "succeeded" or "skipped"))
            {
                FinalizeRun(run, steps, "succeeded", now);
                continue;
            }

            var step = steps.FirstOrDefault(item =>
                (item.Status == "pending"
                    && (item.NextAttemptAt is null || item.NextAttemptAt <= now))
                || (item.Status == "waiting"
                    && item.NextAttemptAt is not null
                    && item.NextAttemptAt <= now));
            if (step is null)
            {
                continue;
            }

            var leaseId = Guid.NewGuid().ToString("N");
            var leaseExpiresAt = now.Add(WorkflowStepDurabilityPolicy.LeaseDuration);
            step.Status = "running";
            step.Attempt++;
            step.StartedAt = now;
            step.CompletedAt = null;
            step.NextAttemptAt = null;
            step.LeaseId = leaseId;
            step.LeaseOwner = workerId;
            step.LeaseExpiresAt = leaseExpiresAt;
            step.LastHeartbeatAt = now;
            step.EffectStartedAt = null;
            step.CompletionFingerprint = null;
            step.UpdatedAt = now;
            run.Status = "running";
            run.CurrentStepId = step.StepId;
            run.NextAttemptAt = null;
            run.UpdatedAt = now;
            run.RowVersion++;
            context.WorkflowStepAttempts.Add(new WorkflowStepAttempt
            {
                Id = Guid.NewGuid(),
                TenantId = run.TenantId,
                WorkflowRunId = run.Id,
                WorkflowStepRunId = step.Id,
                Attempt = step.Attempt,
                Status = "running",
                LeaseId = leaseId,
                LeaseOwner = workerId,
                LeaseExpiresAt = leaseExpiresAt,
                LastHeartbeatAt = now,
                EvidenceJson = "{}",
                StartedAt = now
            });
            var tenant = await context.Tenants.AsNoTracking().SingleAsync(
                item => item.Id == run.TenantId,
                cancellationToken);
            var user = await context.PlatformUsers.AsNoTracking().SingleAsync(
                item => item.TenantId == run.TenantId && item.Id == run.ActorId,
                cancellationToken);
            var definition = await context.WorkflowDefinitions.AsNoTracking().SingleAsync(
                item => item.Id == run.WorkflowDefinitionId,
                cancellationToken);
            var actor = new ActorContext(
                user.Id,
                user.DirectoryExternalId,
                user.DisplayName,
                user.Email,
                DeserializeStrings(user.RolesJson));
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            var claim = new WorkflowStepClaimData(
                definition,
                run,
                step,
                tenant,
                actor,
                leaseId,
                workerId,
                leaseExpiresAt);
            context.ChangeTracker.Clear();
            return claim;
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return null;
    }

    public Task MarkStepEffectStartedAsync(
        WorkflowStepClaimData claim,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => MarkStepEffectStartedAsyncCoreAsync(claim, now, token),
            cancellationToken);

    private async Task MarkStepEffectStartedAsyncCoreAsync(
        WorkflowStepClaimData claim,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var step = await context.WorkflowStepRuns.SingleAsync(
            item => item.TenantId == claim.Run.TenantId
                && item.WorkflowRunId == claim.Run.Id
                && item.Id == claim.Step.Id,
            cancellationToken);
        VerifyActiveLease(step, claim, now);
        if (!step.Mutating)
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        var run = await context.WorkflowRuns.SingleAsync(
            item => item.TenantId == claim.Run.TenantId && item.Id == claim.Run.Id,
            cancellationToken);
        if (run.Status == "cancelRequested")
        {
            throw Problem(
                "workflow.cancellationRequested",
                "Workflowcancellation aangevraagd",
                "De muterende workflowstap mag niet meer met uitvoering beginnen.");
        }

        if (run.Status != "running")
        {
            throw LeaseProblem();
        }

        step.EffectStartedAt ??= now;
        step.UpdatedAt = now;
        var attempt = await context.WorkflowStepAttempts.SingleAsync(
            item => item.WorkflowStepRunId == step.Id
                && item.Attempt == step.Attempt
                && item.LeaseId == claim.LeaseId,
            cancellationToken);
        attempt.EffectStartedAt ??= now;
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        context.ChangeTracker.Clear();
    }

    public Task HeartbeatStepLeaseAsync(
        WorkflowStepClaimData claim,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => HeartbeatStepLeaseAsyncCoreAsync(claim, now, token),
            cancellationToken);

    private async Task HeartbeatStepLeaseAsyncCoreAsync(
        WorkflowStepClaimData claim,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var step = await context.WorkflowStepRuns.SingleAsync(
            item => item.TenantId == claim.Run.TenantId
                && item.WorkflowRunId == claim.Run.Id
                && item.Id == claim.Step.Id,
            cancellationToken);
        VerifyActiveLease(step, claim, now);
        var run = await context.WorkflowRuns.SingleAsync(
            item => item.TenantId == claim.Run.TenantId && item.Id == claim.Run.Id,
            cancellationToken);
        if (run.Status == "cancelRequested")
        {
            throw Problem(
                "workflow.cancellationRequested",
                "Workflowcancellation aangevraagd",
                "De actieve workflowstap moet stoppen bij het eerstvolgende veilige cancellationpunt.");
        }

        if (run.Status != "running")
        {
            throw LeaseProblem();
        }

        var leaseExpiresAt = now.Add(WorkflowStepDurabilityPolicy.LeaseDuration);
        step.LeaseExpiresAt = leaseExpiresAt;
        step.LastHeartbeatAt = now;
        step.UpdatedAt = now;
        var attempt = await context.WorkflowStepAttempts.SingleAsync(
            item => item.WorkflowStepRunId == step.Id
                && item.Attempt == step.Attempt
                && item.LeaseId == claim.LeaseId,
            cancellationToken);
        attempt.LeaseExpiresAt = leaseExpiresAt;
        attempt.LastHeartbeatAt = now;
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<bool> CompleteStepAsync(
        WorkflowStepClaimData claim,
        WorkflowStepOutcome outcome,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => CompleteStepAsyncCoreAsync(claim, outcome, now, token),
            cancellationToken);

    private async Task<bool> CompleteStepAsyncCoreAsync(
        WorkflowStepClaimData claim,
        WorkflowStepOutcome outcome,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var run = await context.WorkflowRuns.SingleAsync(
            item => item.TenantId == claim.Run.TenantId && item.Id == claim.Run.Id,
            cancellationToken);
        var step = await context.WorkflowStepRuns.SingleAsync(
            item => item.TenantId == run.TenantId
                && item.Id == claim.Step.Id
                && item.WorkflowRunId == run.Id,
            cancellationToken);
        var completionFingerprint = OutcomeFingerprint(outcome);
        if (step.Status != "running")
        {
            if (string.Equals(step.LeaseId, claim.LeaseId, StringComparison.Ordinal)
                && string.Equals(step.CompletionFingerprint, completionFingerprint, StringComparison.Ordinal))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            if (step.CompletionFingerprint is not null
                && string.Equals(step.LeaseId, claim.LeaseId, StringComparison.Ordinal))
            {
                throw Problem(
                    "workflow.stepCompletionConflict",
                    "Workflowstap al anders afgerond",
                    "Dezelfde lease kan niet met een afwijkende uitkomst worden afgerond.");
            }

            throw LeaseProblem();
        }

        if (run.Status != "running" && run.Status != "cancelRequested")
        {
            throw LeaseProblem();
        }

        VerifyActiveLease(step, claim, now);

        var evidenceJson = Serialize(outcome.Evidence);
        var attempt = await context.WorkflowStepAttempts.SingleAsync(
            item => item.WorkflowStepRunId == step.Id
                && item.Attempt == step.Attempt
                && item.LeaseId == claim.LeaseId,
            cancellationToken);
        attempt.Status = outcome.Status;
        attempt.ErrorCode = outcome.ErrorCode;
        attempt.SafeMessage = outcome.SafeMessage;
        attempt.EvidenceJson = evidenceJson;
        attempt.CompletedAt = now;
        attempt.CompletionFingerprint = completionFingerprint;
        step.OutputJson = evidenceJson;
        step.SafeMessage = outcome.SafeMessage;
        step.ErrorCode = outcome.ErrorCode;
        step.Retryable = outcome.Retryable;
        step.CompletionFingerprint = completionFingerprint;
        step.LeaseExpiresAt = null;
        step.UpdatedAt = now;
        MergeState(run, outcome.StatePatch);

        if (outcome.Status is "succeeded" or "skipped")
        {
            step.Status = outcome.Status;
            step.CompletedAt = now;
            step.NextAttemptAt = null;
            step.WaitingSince = null;
            step.ConsecutiveWaitCount = 0;
            run.Status = run.Status == "cancelRequested" ? "cancelRequested" : "queued";
            run.NextAttemptAt = null;
        }
        else if (run.Status == "cancelRequested" && outcome.Status is "waiting" or "paused")
        {
            var manual = step.Mutating && step.EffectStartedAt is not null;
            step.Status = manual ? "needsManualIntervention" : "cancelled";
            step.SafeMessage = manual
                ? "Cancellation werd tijdens een mogelijk muterend effect aangevraagd; handmatige validatie is vereist."
                : "De niet-muterende workflowstap stopte op het veilige cancellationpunt.";
            step.ErrorCode = "workflow.cancellationRequested";
            step.Retryable = false;
            step.NextAttemptAt = null;
            step.CompletedAt = now;
            attempt.Status = step.Status;
            attempt.ErrorCode = step.ErrorCode;
            attempt.SafeMessage = step.SafeMessage;
            if (manual)
            {
                var steps = await context.WorkflowStepRuns
                    .Where(item => item.WorkflowRunId == run.Id)
                    .OrderBy(item => item.Sequence)
                    .ToListAsync(cancellationToken);
                FinalizeRun(run, steps, "needsManualIntervention", now, step.SafeMessage);
            }
            else
            {
                run.NextAttemptAt = null;
            }
        }
        else if (outcome.Status == "paused")
        {
            step.Status = "waiting";
            step.NextAttemptAt = null;
            step.CompletedAt = now;
            run.Status = "waiting";
            run.NextAttemptAt = null;
        }
        else if (outcome.Status == "needsManualIntervention")
        {
            step.Status = "needsManualIntervention";
            step.Retryable = false;
            step.NextAttemptAt = null;
            step.CompletedAt = now;
            var steps = await context.WorkflowStepRuns
                .Where(item => item.WorkflowRunId == run.Id)
                .OrderBy(item => item.Sequence)
                .ToListAsync(cancellationToken);
            FinalizeRun(
                run,
                steps,
                "needsManualIntervention",
                now,
                outcome.SafeMessage ?? "De muterende uitkomst moet handmatig worden gevalideerd.");
        }
        else if (outcome.Status == "cancelled" && run.Status == "cancelRequested")
        {
            step.Status = "cancelled";
            step.SafeMessage = outcome.SafeMessage ?? "De niet-muterende workflowstap stopte op het veilige cancellationpunt.";
            step.ErrorCode = outcome.ErrorCode ?? "workflow.cancellationRequested";
            step.Retryable = false;
            step.NextAttemptAt = null;
            step.CompletedAt = now;
            run.NextAttemptAt = null;
        }
        else if (outcome.Status == "waiting"
            || (outcome.Status == "failed" && outcome.Retryable && step.Attempt < 3))
        {
            step.WaitingSince ??= step.StartedAt ?? now;
            if (now - step.WaitingSince.Value >= WorkflowStepDurabilityPolicy.MaximumWaitElapsed)
            {
                var manual = step.Mutating && step.EffectStartedAt is not null;
                step.Status = manual ? "needsManualIntervention" : "failed";
                step.ErrorCode = manual ? "workflow.mutatingWaitOutcomeUnknown" : "workflow.waitTimeout";
                step.SafeMessage = manual
                    ? "De muterende suboperation bereikte geen terminale bevestiging binnen de maximale wachttijd; automatische herhaling is geblokkeerd."
                    : "De wachtstap bereikte geen terminale bevestiging binnen de maximale wachttijd.";
                step.Retryable = false;
                step.NextAttemptAt = null;
                step.CompletedAt = now;
                attempt.Status = step.Status;
                attempt.ErrorCode = step.ErrorCode;
                attempt.SafeMessage = step.SafeMessage;
                var steps = await context.WorkflowStepRuns
                    .Where(item => item.WorkflowRunId == run.Id)
                    .OrderBy(item => item.Sequence)
                    .ToListAsync(cancellationToken);
                var hasPermanentEffect = steps.Any(item =>
                    item.Status == "succeeded" && item.ActionCode is not null);
                FinalizeRun(
                    run,
                    steps,
                    manual ? "needsManualIntervention" : hasPermanentEffect ? "partiallySucceeded" : "failed",
                    now,
                    step.SafeMessage);
            }
            else
            {
                step.ConsecutiveWaitCount++;
                var retryAt = now.Add(Backoff(step, outcome.RetryAfter));
                step.Status = "waiting";
                step.NextAttemptAt = retryAt;
                step.CompletedAt = null;
                run.Status = "waiting";
                run.NextAttemptAt = retryAt;
            }
        }
        else
        {
            step.Status = "failed";
            step.CompletedAt = now;
            var steps = await context.WorkflowStepRuns
                .Where(item => item.WorkflowRunId == run.Id)
                .OrderBy(item => item.Sequence)
                .ToListAsync(cancellationToken);
            var hasPermanentEffect = steps.Any(item =>
                item.Status == "succeeded" && item.ActionCode is not null);
            FinalizeRun(
                run,
                steps,
                hasPermanentEffect ? "partiallySucceeded" : "failed",
                now,
                outcome.SafeMessage);
        }

        run.CurrentStepId = step.StepId;
        run.UpdatedAt = now;
        run.RowVersion++;
        var effectiveStatus = step.Status;
        var coalescedWait = step.Status == "waiting" && outcome.Status == "waiting";
        var shouldAudit = !coalescedWait
            || step.LastWaitAuditAt is null
            || !string.Equals(step.LastWaitAuditCode, outcome.ErrorCode, StringComparison.Ordinal)
            || now - step.LastWaitAuditAt.Value >= WorkflowStepDurabilityPolicy.WaitAuditInterval;
        if (shouldAudit)
        {
            if (coalescedWait)
            {
                step.LastWaitAuditAt = now;
                step.LastWaitAuditCode = outcome.ErrorCode;
            }

            context.AuditEvents.Add(Audit(
                run.TenantId,
                run.ActorId,
                effectiveStatus is "succeeded" or "skipped"
                    ? "WorkflowStepCompleted"
                    : effectiveStatus == "needsManualIntervention"
                        ? "WorkflowStepOutcomeUnknown"
                        : effectiveStatus == "cancelled"
                            ? "WorkflowStepCancelled"
                            : effectiveStatus is "waiting" or "paused"
                                ? "WorkflowStepWaiting"
                                : "WorkflowStepFailed",
                run.Id,
                run.CorrelationId,
                step.SafeMessage ?? $"Workflowstap {step.StepId} werd {effectiveStatus}.",
                new
                {
                    workflowRunId = run.Id,
                    stepId = step.StepId,
                    step.ActionCode,
                    step.Attempt,
                    status = effectiveStatus,
                    step.ErrorCode,
                    step.Retryable,
                    step.NextAttemptAt,
                    automaticRetryBlocked = effectiveStatus == "needsManualIntervention"
                },
                now));
        }
        await context.SaveChangesAsync(cancellationToken);

        if (run.Status == "queued")
        {
            var allSteps = await context.WorkflowStepRuns
                .Where(item => item.WorkflowRunId == run.Id)
                .OrderBy(item => item.Sequence)
                .ToListAsync(cancellationToken);
            if (allSteps.All(item => item.Status is "succeeded" or "skipped"))
            {
                FinalizeRun(run, allSteps, "succeeded", now);
                await context.SaveChangesAsync(cancellationToken);
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task HandlePendingCancellationAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var runs = await context.WorkflowRuns
            .Where(item => item.Status == "cancelRequested")
            .Take(100)
            .ToListAsync(cancellationToken);
        foreach (var run in runs)
        {
            var steps = await context.WorkflowStepRuns
                .Where(item => item.WorkflowRunId == run.Id)
                .OrderBy(item => item.Sequence)
                .ToListAsync(cancellationToken);
            if (steps.Any(item => item.Status == "running"))
            {
                continue;
            }

            foreach (var step in steps.Where(item => item.Status is "pending" or "waiting"))
            {
                step.Status = "cancelled";
                step.SafeMessage = "Niet gestart wegens expliciete workflowcancellation.";
                step.NextAttemptAt = null;
                step.CompletedAt = now;
                step.UpdatedAt = now;
            }

            FinalizeRun(
                run,
                steps,
                "cancelled",
                now,
                "Niet-gestarte stappen zijn geannuleerd; permanente containmentstappen zijn niet blind teruggedraaid.");
            context.AuditEvents.Add(Audit(
                run.TenantId,
                run.ActorId,
                "WorkflowCancelled",
                run.Id,
                run.CorrelationId,
                "Workflow is gecontroleerd geannuleerd en bevat een herstelrapport.",
                new
                {
                    workflowRunId = run.Id,
                    run.CancellationReason,
                    permanentSteps = steps.Where(item => item.Status == "succeeded" && item.ActionCode is not null)
                        .Select(item => item.StepId)
                },
                now));
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<WorkflowReportData?> GetReportAsync(
        Guid tenantId,
        Guid runId,
        CancellationToken cancellationToken)
    {
        var aggregate = await GetRunAsync(tenantId, runId, cancellationToken);
        if (aggregate is null || aggregate.Run.ReportHash is null)
        {
            return null;
        }

        return new WorkflowReportData(
            aggregate.Definition,
            aggregate.Run,
            aggregate.Steps,
            DeserializeDictionary(aggregate.Run.ReportJson));
    }

    private async Task<WorkflowAggregateData> AggregateAsync(
        WorkflowRun run,
        CancellationToken cancellationToken) =>
        new(
            await context.WorkflowDefinitions.AsNoTracking().SingleAsync(
                item => item.Id == run.WorkflowDefinitionId,
                cancellationToken),
            run,
            await context.WorkflowStepRuns.AsNoTracking()
                .Where(item => item.TenantId == run.TenantId && item.WorkflowRunId == run.Id)
                .OrderBy(item => item.Sequence)
                .ToListAsync(cancellationToken));

    private async Task<WorkflowRun> RequiredOwnedRunAsync(
        Guid tenantId,
        Guid actorId,
        Guid runId,
        CancellationToken cancellationToken)
    {
        var run = await context.WorkflowRuns.SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Id == runId,
            cancellationToken)
            ?? throw new McopProblemException(
                404,
                "workflow.runNotFound",
                "Workflowrun niet gevonden",
                "De run bestaat niet in de actieve tenant.");
        if (run.ActorId != actorId)
        {
            throw new McopProblemException(
                403,
                "workflow.actorMismatch",
                "Workflowrun niet van deze actor",
                "Start zelf een nieuwe workflowrun.");
        }

        return run;
    }

    private static void MergeState(
        WorkflowRun run,
        IReadOnlyDictionary<string, object?> patch)
    {
        var state = DeserializeDictionary(run.StateJson)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        foreach (var item in patch)
        {
            state[item.Key] = item.Value;
        }

        run.StateJson = Serialize(state);
    }

    private static void FinalizeRun(
        WorkflowRun run,
        IReadOnlyList<WorkflowStepRun> steps,
        string status,
        DateTimeOffset now,
        string? terminalMessage = null)
    {
        run.Status = status;
        run.NextAttemptAt = null;
        run.CompletedAt = now;
        run.UpdatedAt = now;
        var unresolved = steps
            .Where(item => item.Status is "failed" or "cancelled" or "waiting" or "needsManualIntervention")
            .Select(item => $"{item.StepId}: {item.SafeMessage ?? item.ErrorCode ?? item.Status}")
            .ToList();
        if (!string.IsNullOrWhiteSpace(terminalMessage))
        {
            unresolved.Add(terminalMessage);
        }

        var state = DeserializeDictionary(run.StateJson);
        var configuredCompensation = state.TryGetValue("compensationCandidates", out var configured)
            && configured is JsonElement { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item!)
                .ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var permanentSteps = steps
            .Where(item => item.Status == "succeeded" && item.ActionCode is not null)
            .Select(item => item.StepId)
            .ToArray();
        var compensationCandidates = permanentSteps
            .Where(configuredCompensation.Contains)
            .ToArray();
        var remainingSteps = steps
            .Where(item => item.Status is "pending" or "waiting" or "cancelled")
            .Select(item => item.StepId)
            .ToArray();
        var report = new
        {
            summary = new
            {
                workflowRunId = run.Id,
                status,
                succeeded = steps.Count(item => item.Status == "succeeded"),
                skipped = steps.Count(item => item.Status == "skipped"),
                failed = steps.Count(item => item.Status == "failed"),
                cancelled = steps.Count(item => item.Status == "cancelled"),
                needsManualIntervention = steps.Count(item => item.Status == "needsManualIntervention"),
                permanentSteps,
                compensationCandidates,
                remainingSteps,
                hardDelete = false,
                mailboxContentAccessed = false,
                secretMaterialPersisted = false,
                automaticRemediation = false
            },
            steps = steps.Select(item => new
            {
                id = item.StepId,
                item.Type,
                item.ActionCode,
                item.Status,
                item.Attempt,
                item.ErrorCode,
                item.SafeMessage,
                item.StartedAt,
                item.CompletedAt
            }),
            unresolvedItems = unresolved,
            generatedAt = now
        };
        run.ReportJson = Serialize(report);
        run.ReportHash = Hash(run.ReportJson);
    }

    private static void VerifyActiveLease(
        WorkflowStepRun step,
        WorkflowStepClaimData claim,
        DateTimeOffset now)
    {
        if (step.Status != "running"
            || step.Attempt != claim.Step.Attempt
            || step.LeaseId is null
            || step.LeaseOwner is null
            || step.LeaseExpiresAt is null
            || !string.Equals(step.LeaseId, claim.LeaseId, StringComparison.Ordinal)
            || !string.Equals(step.LeaseOwner, claim.LeaseOwner, StringComparison.Ordinal)
            || step.LeaseExpiresAt <= now)
        {
            throw LeaseProblem();
        }
    }

    private static TimeSpan Backoff(
        WorkflowStepRun step,
        TimeSpan? requested = null)
    {
        var minimumMs = WorkflowStepDurabilityPolicy.MinimumBackoff.TotalMilliseconds;
        var maximumMs = WorkflowStepDurabilityPolicy.MaximumBackoff.TotalMilliseconds;
        var requestedMs = Math.Clamp(
            (requested ?? WorkflowStepDurabilityPolicy.MinimumBackoff).TotalMilliseconds,
            minimumMs,
            maximumMs);
        var exponent = Math.Min(Math.Max(step.ConsecutiveWaitCount - 1, 0), 10);
        var exponentialMs = Math.Min(maximumMs, requestedMs * Math.Pow(2, exponent));
        var jitterBytes = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{step.Id:N}:{step.ConsecutiveWaitCount}"));
        var jitter = BitConverter.ToUInt32(jitterBytes, 0) / (double)uint.MaxValue;
        return TimeSpan.FromMilliseconds(Math.Min(maximumMs, exponentialMs * (1d + jitter * 0.2d)));
    }

    private static string OutcomeFingerprint(WorkflowStepOutcome outcome) =>
        Hash(Serialize(new
        {
            outcome.Status,
            outcome.Evidence,
            outcome.StatePatch,
            outcome.SafeMessage,
            outcome.ErrorCode,
            outcome.Retryable,
            retryAfterTicks = outcome.RetryAfter?.Ticks
        }));

    private static McopProblemException LeaseProblem() =>
        Problem(
            "workflow.stepLeaseInvalid",
            "Workflowlease ongeldig",
            "De workflowstaplease is verlopen, vervangen of hoort bij een andere workerattempt.");

    private static McopProblemException Problem(string code, string title, string detail) =>
        new(409, code, title, detail);

    private static bool ObjectVersionMatches(JsonElement root, string name, ManagedObject? current)
    {
        if (!root.TryGetProperty(name, out var saved) || saved.ValueKind == JsonValueKind.Null)
        {
            return current is null;
        }

        return current is not null
            && saved.GetProperty("id").GetGuid() == current.Id
            && saved.GetProperty("providerVersion").GetInt64() == current.ProviderVersion
            && saved.GetProperty("inventoryVersion").GetInt64() == current.InventoryVersion;
    }

    private static bool ProvidersMatch(
        JsonElement root,
        IReadOnlyDictionary<string, string> current)
    {
        if (!root.TryGetProperty("providers", out var providers)
            || providers.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var saved = providers.EnumerateObject()
            .ToDictionary(item => item.Name, item => item.Value.GetString() ?? string.Empty, StringComparer.Ordinal);
        return saved.Count == current.Count
            && saved.All(item => current.TryGetValue(item.Key, out var status)
                && string.Equals(item.Value, status, StringComparison.Ordinal));
    }

    private static bool CollectionVersionsMatch(
        JsonElement root,
        string name,
        IEnumerable<(Guid Id, long Version)> current)
    {
        if (!root.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var saved = array.EnumerateArray()
            .Select(item => (item.GetProperty("id").GetGuid(), item.GetProperty("providerVersion").GetInt64()))
            .OrderBy(item => item.Item1)
            .ToArray();
        var actual = current.OrderBy(item => item.Id).Select(item => (item.Id, item.Version)).ToArray();
        return saved.SequenceEqual(actual);
    }

    private static bool SkuVersionsMatch(JsonElement root, IReadOnlyList<LicenseSkuInventory> current)
    {
        if (!root.TryGetProperty("skus", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var saved = array.EnumerateArray()
            .Select(item => (
                item.GetProperty("externalSkuId").GetString() ?? string.Empty,
                item.GetProperty("providerVersion").GetInt64()))
            .OrderBy(item => item.Item1, StringComparer.Ordinal)
            .ToArray();
        var actual = current
            .Select(item => (item.ExternalSkuId, item.ProviderVersion))
            .OrderBy(item => item.ExternalSkuId, StringComparer.Ordinal)
            .ToArray();
        return saved.SequenceEqual(actual);
    }

    private static Guid? ReadGuid(IReadOnlyDictionary<string, JsonElement> input, string name) =>
        input.TryGetValue(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.TryGetGuid(out var result)
            ? result
            : null;

    private static string? ReadString(IReadOnlyDictionary<string, JsonElement> input, string name) =>
        input.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyList<Guid> ReadGuidArray(
        IReadOnlyDictionary<string, JsonElement> input,
        string name) =>
        input.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String && item.TryGetGuid(out _))
                .Select(item => item.GetGuid())
                .Distinct()
                .ToArray()
            : [];

    private static IReadOnlyList<string> ReadStringArray(
        IReadOnlyDictionary<string, JsonElement> input,
        string name) =>
        input.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];

    private static IReadOnlyDictionary<string, JsonElement> DeserializeElements(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, JsonOptions) ?? [];

    private static IReadOnlyDictionary<string, object?> DeserializeDictionary(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(json, JsonOptions) ?? [];

    private static IReadOnlyList<string> DeserializeStrings(string json) =>
        JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];

    private static string Serialize(object value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool FixedEquals(string left, string right) =>
        left.Length == right.Length
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private static AuditEvent Audit(
        Guid tenantId,
        Guid actorId,
        string eventType,
        Guid targetId,
        string correlationId,
        string summary,
        object payload,
        DateTimeOffset now)
    {
        var payloadJson = Serialize(payload);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = actorId,
            OccurredAt = now,
            EventType = eventType,
            TargetType = "workflow",
            TargetId = targetId.ToString("D"),
            CorrelationId = correlationId,
            Classification = "confidential",
            Summary = summary,
            PayloadJson = payloadJson,
            PayloadHash = Hash(payloadJson)
        };
    }
}
