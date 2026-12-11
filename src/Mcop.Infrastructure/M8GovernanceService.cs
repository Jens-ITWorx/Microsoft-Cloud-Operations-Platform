using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public sealed class M8GovernanceService(
    McopDbContext database,
    IMcopStore coreStore,
    IWorkflowStore workflowStore,
    IActorContextAccessor actorAccessor,
    IClock clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> EditableStatuses = new(
        ["assigned", "inProgress", "exception"],
        StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, string> ProtectionLevels =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["observe"] = "Observe",
            ["strongConfirm"] = "StrongConfirm",
            ["blockBulk"] = "BlockBulk",
            ["blockWrite"] = "BlockWrite",
            ["immutable"] = "Immutable"
        };
    private static readonly IReadOnlySet<string> ProtectableActions = new HashSet<string>(
        [
            "ACT-PLAT-001",
            "ACT-PLAT-002",
            "ACT-PLAT-003",
            "ACT-PLAT-004",
            McopConstants.DisableUserActionCode,
            McopConstants.EnableUserActionCode,
            McopConstants.RevokeSessionsActionCode,
            McopConstants.SetUsageLocationActionCode,
            McopConstants.UpdateUserProfileActionCode,
            McopConstants.AddGroupMemberActionCode,
            McopConstants.RemoveGroupMemberActionCode,
            McopConstants.AssignLicenseActionCode,
            McopConstants.RemoveLicenseActionCode,
            "ACT-MBX-001",
            "ACT-MBX-002",
            "ACT-MBX-003",
            "ACT-MBX-004",
            "ACT-MBX-005",
            "ACT-MBX-006",
            "ACT-MBX-007",
            "ACT-MBX-008",
            "ACT-MBX-009",
            "ACT-MBX-010",
            McopConstants.ConfigureMailboxForwardingActionCode,
            McopConstants.ConfigureMailboxAutoReplyActionCode,
            McopConstants.StartAzureVmActionCode,
            McopConstants.DeallocateAzureVmActionCode,
            McopConstants.RestartAzureVmActionCode,
            McopConstants.RefreshObjectActionCode,
            "ACT-SYNC-002",
            "ACT-FND-001",
            "ACT-FND-002",
            "ACT-FND-003",
            "ACT-EXPORT-001"
        ],
        StringComparer.Ordinal);

    public async Task<FindingCollectionDto> ListAsync(
        string? severity,
        string? status,
        string? filter,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        var query = database.Findings.AsNoTracking().Where(item => item.TenantId == session.Tenant.Id);
        if (!string.IsNullOrWhiteSpace(severity))
        {
            query = query.Where(item => item.Severity == severity);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(item => item.Status == status);
        }

        if (!string.IsNullOrWhiteSpace(filter))
        {
            var term = filter.Trim();
            query = query.Where(item => item.Title.Contains(term) || item.RuleCode.Contains(term));
        }

        var items = (await query.ToListAsync(cancellationToken))
            .OrderBy(item => SeverityRank(item.Severity))
            .ThenByDescending(item => item.LastDetectedAt)
            .Take(Math.Clamp(pageSize, 1, 200))
            .ToList();
        var exceptions = await LoadExceptionsAsync(session.Tenant.Id, items.Select(item => item.Id), cancellationToken);
        return new FindingCollectionDto(
            items.Select(item => Map(item, exceptions.GetValueOrDefault(item.Id))).ToArray(),
            new PageInfoDto(null, items.Count));
    }

    public async Task<FindingDto> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        var finding = await database.Findings.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == session.Tenant.Id && item.Id == id,
            cancellationToken)
            ?? throw Problem(404, "finding.notFound", "Finding niet gevonden", "De finding bestaat niet in de actieve tenant.");
        var exception = (await database.FindingExceptions.AsNoTracking()
            .Where(item => item.TenantId == session.Tenant.Id && item.FindingId == id)
            .ToListAsync(cancellationToken))
            .OrderByDescending(item => item.CreatedAt)
            .FirstOrDefault();
        return Map(finding, exception);
    }

    public async Task<FindingDto> PatchAsync(
        Guid id,
        FindingPatchDto request,
        string reasonHeader,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        var actor = actorAccessor.Current;
        var finding = await database.Findings.SingleOrDefaultAsync(
            item => item.TenantId == session.Tenant.Id && item.Id == id,
            cancellationToken)
            ?? throw Problem(404, "finding.notFound", "Finding niet gevonden", "De finding bestaat niet in de actieve tenant.");
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? reasonHeader : request.Reason;
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length is < 5 or > 1000)
        {
            throw Problem(400, "finding.reasonRequired", "Reden vereist", "Geef een reden van 5 tot 1000 tekens.");
        }

        if (request.Status is not null && !EditableStatuses.Contains(request.Status))
        {
            throw Problem(
                400,
                "finding.statusInvalid",
                "Findingstatus ongeldig",
                "Alleen assigned, inProgress en exception zijn handmatig instelbaar; resolved vereist een verse reevaluatie.");
        }

        var now = clock.UtcNow;
        finding.AssigneeId = request.AssigneeId ?? finding.AssigneeId;
        if (request.Status == "exception")
        {
            if (request.ApproverId is null
                || request.ExpiresAt is null
                || request.ExpiresAt <= now
                || request.ExpiresAt > now.AddDays(90)
                || request.CompensatingControls is not { Count: > 0 })
            {
                throw Problem(
                    400,
                    "finding.exceptionInvalid",
                    "Exception onvolledig",
                    "Owner, approver, reden, minimaal één compensating control en een vervaldatum binnen 90 dagen zijn vereist.");
            }

            var current = await database.FindingExceptions
                .Where(item => item.TenantId == session.Tenant.Id
                    && item.FindingId == finding.Id
                    && item.Status == "active")
                .ToListAsync(cancellationToken);
            foreach (var item in current)
            {
                item.Status = "superseded";
                item.UpdatedAt = now;
            }

            database.FindingExceptions.Add(new FindingException
            {
                Id = Guid.NewGuid(),
                TenantId = session.Tenant.Id,
                FindingId = finding.Id,
                OwnerId = request.AssigneeId ?? actor.PlatformUserId,
                ApproverId = request.ApproverId.Value,
                Reason = reason.Trim(),
                CompensatingControlsJson = Serialize(request.CompensatingControls),
                StartsAt = now,
                ExpiresAt = request.ExpiresAt.Value,
                ReviewAt = request.ExpiresAt.Value.AddDays(-Math.Min(7, (request.ExpiresAt.Value - now).TotalDays / 2)),
                Status = "active",
                CreatedAt = now,
                UpdatedAt = now
            });
            finding.Status = "exception";
        }
        else if (request.Status is not null)
        {
            finding.Status = request.Status;
            finding.ResolvedAt = request.Status == "resolved" ? now : null;
        }
        else if (request.AssigneeId is not null)
        {
            finding.Status = "assigned";
        }

        finding.UpdatedAt = now;
        finding.RowVersion++;
        var payload = new
        {
            findingId = finding.Id,
            finding.RuleCode,
            finding.Status,
            finding.AssigneeId,
            reason = reason.Trim(),
            exceptionExpiresAt = request.Status == "exception" ? request.ExpiresAt : null,
            automaticRemediation = false
        };
        var payloadJson = Serialize(payload);
        database.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActorId = actor.PlatformUserId,
            OccurredAt = now,
            EventType = "FindingWorkflowChanged",
            TargetType = "finding",
            TargetId = finding.Id.ToString("D"),
            CorrelationId = correlationId,
            Classification = "confidential",
            Summary = "Findingworkflowstatus is server-side gewijzigd met expliciete reden.",
            PayloadJson = payloadJson,
            PayloadHash = Hash(payloadJson)
        });
        await database.SaveChangesAsync(cancellationToken);
        return await GetAsync(id, cancellationToken);
    }

    public async Task<IReadOnlyList<ProtectedObjectDto>> ListProtectedObjectsAsync(
        CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        var rules = await database.ProtectedObjects.AsNoTracking()
            .Where(item => item.TenantId == session.Tenant.Id)
            .OrderByDescending(item => item.Immutable)
            .ThenBy(item => item.ObjectId)
            .ToListAsync(cancellationToken);
        var objectIds = rules.Select(item => item.ObjectId).ToArray();
        var objects = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == session.Tenant.Id && objectIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        return rules.Select(item =>
        {
            objects.TryGetValue(item.ObjectId, out var target);
            return new ProtectedObjectDto(
                item.Id,
                item.ObjectId,
                target?.ObjectType ?? "unknown",
                target?.DisplayName ?? "Onbekend of verwijderd object",
                ToApiProtectionLevel(item.ProtectionLevel),
                DeserializeStrings(item.BlockedActionsJson),
                item.Reason,
                item.Immutable);
        }).ToArray();
    }

    public async Task<ProtectedObjectDto> CreateProtectedObjectAsync(
        ProtectedObjectCreateDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        EnsureGovernanceAdministrator();
        var session = await SessionAsync(cancellationToken);
        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length is < 5 or > 1000)
        {
            throw Problem(400, "protectedObject.reasonInvalid", "Reden ongeldig", "Geef een reden van 5 tot 1000 tekens.");
        }

        if (!ProtectionLevels.TryGetValue(request.ProtectionLevel ?? string.Empty, out var storedLevel))
        {
            throw Problem(
                400,
                "protectedObject.levelInvalid",
                "Beschermingsniveau ongeldig",
                "Gebruik observe, strongConfirm, blockBulk, blockWrite of immutable.");
        }

        var actions = (request.BlockedActions ?? [])
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (actions.Length == 0 || actions.Any(item => !ProtectableActions.Contains(item)))
        {
            throw Problem(
                400,
                "protectedObject.actionsInvalid",
                "Actieselectie ongeldig",
                "Selecteer minimaal één geregistreerde, beschermbare actioncode.");
        }

        var target = await database.ManagedObjects.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == session.Tenant.Id
                && item.Id == request.ObjectId
                && item.DeletedAt == null,
            cancellationToken)
            ?? throw Problem(404, "protectedObject.targetNotFound", "Doel niet gevonden", "Het doel bestaat niet in de actieve tenant.");
        if (await database.ProtectedObjects.AnyAsync(
                item => item.TenantId == session.Tenant.Id && item.ObjectId == target.Id,
                cancellationToken))
        {
            throw Problem(409, "protectedObject.conflict", "Object is al beschermd", "Wijzig of verwijder eerst de bestaande regel.");
        }

        var actor = actorAccessor.Current;
        var now = clock.UtcNow;
        var rule = new ProtectedObject
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ObjectId = target.Id,
            ProtectionLevel = storedLevel,
            Reason = reason,
            BlockedActionsJson = Serialize(actions),
            Immutable = storedLevel == "Immutable"
        };
        database.ProtectedObjects.Add(rule);
        AddProtectedObjectAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "ProtectedObjectCreated",
            rule,
            correlationId,
            "Een protected-objectregel is server-side toegevoegd.",
            now);
        await database.SaveChangesAsync(cancellationToken);
        return new ProtectedObjectDto(
            rule.Id,
            rule.ObjectId,
            target.ObjectType,
            target.DisplayName,
            ToApiProtectionLevel(rule.ProtectionLevel),
            actions,
            rule.Reason,
            rule.Immutable);
    }

    public async Task DeleteProtectedObjectAsync(
        Guid id,
        string reason,
        string correlationId,
        CancellationToken cancellationToken)
    {
        EnsureGovernanceAdministrator();
        var session = await SessionAsync(cancellationToken);
        var normalizedReason = reason.Trim();
        if (normalizedReason.Length is < 5 or > 1000)
        {
            throw Problem(400, "protectedObject.reasonInvalid", "Reden ongeldig", "Geef X-Reason met 5 tot 1000 tekens.");
        }

        var rule = await database.ProtectedObjects.SingleOrDefaultAsync(
            item => item.TenantId == session.Tenant.Id && item.Id == id,
            cancellationToken)
            ?? throw Problem(404, "protectedObject.notFound", "Regel niet gevonden", "De regel bestaat niet in de actieve tenant.");
        if (rule.Immutable)
        {
            throw Problem(
                409,
                "protectedObject.immutable",
                "Immutable bescherming",
                "Deze bescherming kan niet via de normale API of UI worden verwijderd.");
        }

        var actor = actorAccessor.Current;
        var now = clock.UtcNow;
        database.ProtectedObjects.Remove(rule);
        AddProtectedObjectAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "ProtectedObjectRemoved",
            rule,
            correlationId,
            $"Een protected-objectregel is verwijderd. Reden: {normalizedReason}",
            now);
        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<WorkflowRunDto> StartHealthScanAsync(
        HealthScanRequestDto request,
        string idempotencyKey,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length is < 8 or > 128)
        {
            throw Problem(400, "idempotency.invalid", "Idempotencysleutel ongeldig", "Gebruik een unieke sleutel van 8 tot 128 tekens.");
        }

        var scopes = NormalizeScopes(request.Scope);
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var existing = await workflowStore.FindRunByIdempotencyAsync(
            session.Tenant.Id,
            idempotencyKey,
            cancellationToken);
        var input = new Dictionary<string, object?>
        {
            ["scope"] = scopes,
            ["forceRefresh"] = request.ForceRefresh
        };
        var inputJson = Serialize(input);
        var intentHash = Hash($"{McopConstants.HealthWorkflowCode}|{McopConstants.HealthWorkflowVersion}|{inputJson}");
        if (existing is not null)
        {
            if (!FixedEquals(existing.Run.IntentHash, intentHash))
            {
                throw Problem(409, "idempotency.intentMismatch", "Idempotencyconflict", "Deze sleutel hoort bij een andere healthscan.");
            }

            return MapRun(existing);
        }

        await workflowStore.EnsureDefinitionsAsync(cancellationToken);
        var definition = await workflowStore.GetDefinitionAsync(
            McopConstants.HealthWorkflowCode,
            McopConstants.HealthWorkflowVersion,
            cancellationToken)
            ?? throw Problem(500, "workflow.definitionMissing", "Healthworkflow ontbreekt", "De immutable M8-workflowdefinitie kon niet worden geladen.");
        var model = M7WorkflowCatalog.Required(definition.Code, definition.Version);
        var now = clock.UtcNow;
        var preview = new WorkflowPreview
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActorId = actor.PlatformUserId,
            WorkflowDefinitionId = definition.Id,
            InputJson = inputJson,
            SnapshotJson = Serialize(new
            {
                session.Tenant.Id,
                scopes,
                request.ForceRefresh,
                ruleCatalogVersion = 1,
                noMicrosoftWrite = true
            }),
            StepPlanJson = Serialize(model.Steps),
            ImpactJson = Serialize(new
            {
                tenantScoped = true,
                findingReconciliation = true,
                automaticRemediation = false,
                microsoftWrite = false
            }),
            WarningsJson = "[]",
            GuardrailsJson = Serialize(new
            {
                appendOnlyAudit = true,
                staleEvidenceCannotResolve = true,
                exceptionExpiryEnforced = true,
                automaticRemediation = false
            }),
            Fingerprint = Hash($"{definition.DefinitionHash}|{inputJson}|{session.Tenant.Id:D}"),
            Status = "ready",
            CorrelationId = correlationId,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(10)
        };
        database.WorkflowPreviews.Add(preview);
        await database.SaveChangesAsync(cancellationToken);

        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActorId = actor.PlatformUserId,
            WorkflowDefinitionId = definition.Id,
            PreviewId = preview.Id,
            Status = "queued",
            InputJson = inputJson,
            StateJson = Serialize(new
            {
                workflowDefinitionHash = definition.DefinitionHash,
                previewFingerprint = preview.Fingerprint,
                ruleCatalogVersion = 1,
                automaticRemediation = false,
                compensationCandidates = Array.Empty<string>()
            }),
            IdempotencyKey = idempotencyKey,
            IntentHash = intentHash,
            CorrelationId = correlationId,
            ReportJson = "{}",
            CreatedAt = now,
            UpdatedAt = now,
            RowVersion = 1
        };
        var steps = model.Steps.Select((step, index) => new WorkflowStepRun
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            WorkflowRunId = run.Id,
            StepId = step.Id,
            Type = step.Type,
            ActionCode = step.ActionCode,
            Mutating = step.Mutating,
            Status = "pending",
            Sequence = index,
            Attempt = 0,
            InputJson = "{}",
            OutputJson = "{}",
            UpdatedAt = now
        }).ToArray();
        var confirmation = new WorkflowConfirmation
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            WorkflowPreviewId = preview.Id,
            ActorId = actor.PlatformUserId,
            Level = "safeServerSideReconciliation",
            EvidenceJson = Serialize(new
            {
                explicitRequest = true,
                fingerprint = preview.Fingerprint,
                microsoftWrite = false,
                automaticRemediation = false
            }),
            ConfirmedAt = now
        };
        var aggregate = await workflowStore.CommitRunAsync(
            run,
            confirmation,
            steps,
            [
                Audit(session.Tenant.Id, actor.PlatformUserId, "HealthScanQueued", run.Id, correlationId,
                    "De persistente, tenantgescopete healthscan staat in de wachtrij.",
                    new
                    {
                        workflowRunId = run.Id,
                        workflowVersion = McopConstants.HealthWorkflowVersion,
                        scopes,
                        request.ForceRefresh,
                        microsoftWrite = false,
                        automaticRemediation = false
                    },
                    now)
            ],
            cancellationToken);
        return MapRun(aggregate);
    }

    private async Task<SessionData> SessionAsync(CancellationToken cancellationToken) =>
        await coreStore.GetSessionAsync(actorAccessor.Current.PlatformUserId, cancellationToken);

    private async Task<Dictionary<Guid, FindingException>> LoadExceptionsAsync(
        Guid tenantId,
        IEnumerable<Guid> findingIds,
        CancellationToken cancellationToken)
    {
        var ids = findingIds.ToArray();
        return (await database.FindingExceptions.AsNoTracking()
                .Where(item => item.TenantId == tenantId && ids.Contains(item.FindingId))
                .ToListAsync(cancellationToken))
            .OrderByDescending(item => item.CreatedAt)
            .GroupBy(item => item.FindingId)
            .ToDictionary(group => group.Key, group => group.First());
    }

    private static FindingDto Map(Finding finding, FindingException? exception) =>
        new(
            finding.Id,
            finding.RuleCode,
            finding.RuleVersion,
            finding.Severity,
            finding.Status,
            finding.TargetObjectId,
            finding.TargetType,
            finding.Title,
            DeserializeDictionary(finding.EvidenceJson),
            finding.Recommendation,
            finding.AssigneeId,
            exception is null
                ? null
                : new FindingExceptionDto(
                    exception.OwnerId,
                    exception.ApproverId,
                    exception.Reason,
                    DeserializeStrings(exception.CompensatingControlsJson),
                    exception.StartsAt,
                    exception.ExpiresAt,
                    exception.ReviewAt,
                    exception.Status),
            finding.DueAt,
            finding.FirstDetectedAt,
            finding.LastDetectedAt);

    private static WorkflowRunDto MapRun(WorkflowAggregateData data) =>
        new(
            data.Run.Id,
            data.Definition.Code,
            data.Definition.Version,
            data.Run.Status,
            data.Run.CurrentStepId,
            data.Steps.OrderBy(item => item.Sequence).Select(item => new WorkflowStepRunDto(
                item.StepId,
                item.Type,
                item.ActionCode,
                item.Status,
                item.Attempt,
                item.StartedAt,
                item.CompletedAt,
                item.SafeMessage,
                item.ErrorCode,
                item.Retryable)).ToArray(),
            data.Run.CreatedAt,
            data.Run.CompletedAt,
            data.Run.ReportHash is null ? null : $"/api/v1/workflow-runs/{data.Run.Id:D}/report",
            data.Run.CorrelationId);

    private static string[] NormalizeScopes(IReadOnlyList<string>? scopes)
    {
        var allowed = new HashSet<string>(
            ["identity", "groups", "licensing", "exchange", "azure", "platform"],
            StringComparer.Ordinal);
        if (scopes is null || scopes.Count == 0)
        {
            return allowed.Order().ToArray();
        }

        var result = scopes.Select(item => item.Trim().ToLowerInvariant()).Distinct().ToArray();
        if (result.Any(item => !allowed.Contains(item)))
        {
            throw Problem(400, "health.scopeInvalid", "Healthscope ongeldig", "Gebruik identity, groups, licensing, exchange, azure of platform.");
        }

        return result.Order().ToArray();
    }

    private static int SeverityRank(string severity) => severity switch
    {
        "critical" => 0,
        "high" => 1,
        "medium" => 2,
        "low" => 3,
        _ => 4
    };

    private void EnsureGovernanceAdministrator()
    {
        if (!actorAccessor.Current.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal)
            && !actorAccessor.Current.Roles.Contains("Platform Administrator", StringComparer.Ordinal))
        {
            throw Problem(403, "authorization.denied", "Geen toegang", "Alleen een Cloud of Platform Administrator beheert protected objects.");
        }
    }

    private void AddProtectedObjectAudit(
        Guid tenantId,
        Guid actorId,
        string eventType,
        ProtectedObject rule,
        string correlationId,
        string summary,
        DateTimeOffset now)
    {
        var payloadJson = Serialize(new
        {
            ruleId = rule.Id,
            rule.ObjectId,
            protectionLevel = ToApiProtectionLevel(rule.ProtectionLevel),
            blockedActions = DeserializeStrings(rule.BlockedActionsJson),
            rule.Immutable
        });
        database.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = actorId,
            OccurredAt = now,
            EventType = eventType,
            TargetType = "protectedObject",
            TargetId = rule.Id.ToString("D"),
            CorrelationId = correlationId,
            Classification = "confidential",
            Summary = summary,
            PayloadJson = payloadJson,
            PayloadHash = Hash(payloadJson)
        });
    }

    private static string ToApiProtectionLevel(string value) => value switch
    {
        "Observe" => "observe",
        "StrongConfirm" => "strongConfirm",
        "BlockBulk" => "blockBulk",
        "BlockWrite" => "blockWrite",
        "Immutable" => "immutable",
        _ => value
    };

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

    private static McopProblemException Problem(int status, string code, string title, string detail) =>
        new(status, code, title, detail);
}
