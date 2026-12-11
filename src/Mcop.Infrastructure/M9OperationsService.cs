using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public sealed record ExportDownloadFile(
    byte[] Content,
    string ContentType,
    string FileName,
    string Sha256);

public sealed class M9OperationsService(
    McopDbContext database,
    IMcopStore coreStore,
    IActorContextAccessor actorAccessor,
    IClock clock,
    OperationalExportStorage storage,
    AuditIntegrityProjectionCache integrityCache)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Levensduur van een exportartefact, uit de platformbrede instellingen.
    /// Ontbreekt of faalt die uitlezing, dan geldt de veilige default: een
    /// artefact bevat tenantgegevens en blijft liever te kort dan te lang staan.
    /// </summary>
    private async Task<int> ExportRetentionMinutesAsync(CancellationToken cancellationToken)
    {
        var configurationJson = await database.PlatformSetupStates.AsNoTracking()
            .Select(item => item.ConfigurationJson)
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(configurationJson))
        {
            return PlatformSetupService.DefaultExportRetentionMinutes;
        }

        try
        {
            using var document = JsonDocument.Parse(configurationJson);
            return document.RootElement.TryGetProperty("exportRetentionMinutes", out var value)
                && value.TryGetInt32(out var minutes)
                && minutes is >= 5 and <= 1440
                    ? minutes
                    : PlatformSetupService.DefaultExportRetentionMinutes;
        }
        catch (JsonException)
        {
            return PlatformSetupService.DefaultExportRetentionMinutes;
        }
    }
    private static readonly TimeSpan OverviewIntegrityLifetime = TimeSpan.FromMinutes(5);
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> ExportFields =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["audit"] = Set(
                "id", "sequence", "occurredAt", "eventType", "actorId", "targetType",
                "targetId", "correlationId", "classification", "summary", "payloadHash"),
            ["changes"] = Set(
                "id", "actionCode", "targetObjectId", "risk", "executionResult",
                "validationResult", "correlationId", "createdAt", "beforeState",
                "proposedState", "afterState"),
            ["jobs"] = Set(
                "id", "sourceType", "jobType", "status", "provider", "operationCode",
                "attempts", "workerId", "createdAt", "updatedAt", "completedAt",
                "correlationId"),
            ["findings"] = Set(
                "id", "ruleCode", "ruleVersion", "severity", "status", "title",
                "targetType", "targetObjectId", "dueAt", "firstDetectedAt",
                "lastDetectedAt"),
            ["workflows"] = Set(
                "id", "code", "version", "status", "currentStepId", "createdAt",
                "updatedAt", "completedAt", "correlationId")
        };

    public async Task<AuditEventCollectionDto> ListAuditEventsAsync(
        string? correlationId,
        string? eventType,
        string? classification,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: true, cancellationToken);
        ValidateWindow(from, to);
        var query = database.AuditEvents.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId);
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            query = query.Where(item => item.CorrelationId == correlationId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(eventType))
        {
            query = query.Where(item => item.EventType == eventType.Trim());
        }

        if (!string.IsNullOrWhiteSpace(classification))
        {
            query = query.Where(item => item.Classification == classification.Trim());
        }

        var take = Math.Clamp(pageSize, 1, 200);
        List<AuditEvent> events;
        if (database.Database.IsSqlite())
        {
            events = (await query.ToListAsync(cancellationToken))
                .Where(item => from is null || item.OccurredAt >= from)
                .Where(item => to is null || item.OccurredAt <= to)
                .OrderByDescending(item => item.Sequence)
                .Take(take)
                .ToList();
        }
        else
        {
            if (from is not null)
            {
                query = query.Where(item => item.OccurredAt >= from);
            }

            if (to is not null)
            {
                query = query.Where(item => item.OccurredAt <= to);
            }

            events = await query.OrderByDescending(item => item.Sequence)
                .Take(take)
                .ToListAsync(cancellationToken);
        }
        return new AuditEventCollectionDto(events.Select(MapAudit).ToArray(), new PageInfoDto(null, events.Count));
    }

    public async Task<ChangeRecordCollectionDto> ListChangeRecordsAsync(
        string? correlationId,
        string? actionCode,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: true, cancellationToken);
        ValidateWindow(from, to);
        var query = database.ChangeRecords.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId);
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            query = query.Where(item => item.CorrelationId == correlationId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(actionCode))
        {
            query = query.Where(item => item.ActionCode == actionCode.Trim());
        }

        var take = Math.Clamp(pageSize, 1, 200);
        List<ChangeRecord> records;
        if (database.Database.IsSqlite())
        {
            records = (await query.ToListAsync(cancellationToken))
                .Where(item => from is null || item.CreatedAt >= from)
                .Where(item => to is null || item.CreatedAt <= to)
                .OrderByDescending(item => item.CreatedAt)
                .Take(take)
                .ToList();
        }
        else
        {
            if (from is not null)
            {
                query = query.Where(item => item.CreatedAt >= from);
            }

            if (to is not null)
            {
                query = query.Where(item => item.CreatedAt <= to);
            }

            records = await query.OrderByDescending(item => item.CreatedAt)
                .Take(take)
                .ToListAsync(cancellationToken);
        }
        return new ChangeRecordCollectionDto(
            records.Select(MapChange).ToArray(),
            new PageInfoDto(null, records.Count));
    }

    public async Task<AuditIntegrityDto> GetAuditIntegrityAsync(CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: true, cancellationToken);
        var result = await CalculateAuditIntegrityAsync(scope.TenantId, cancellationToken);
        integrityCache.Store(scope.TenantId, result, OverviewIntegrityLifetime);
        return result;
    }

    public async Task<OperationsOverviewDto> GetOverviewAsync(CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: false, cancellationToken);
        var counts = await QueryOperationCountsAsync(scope.TenantId, cancellationToken);

        var workers = await ListWorkersInternalAsync(cancellationToken);
        var syncRuns = await ListSyncRunsInternalAsync(scope.TenantId, 8, cancellationToken);
        var workflows = await ListWorkflowRunsInternalAsync(scope.TenantId, 8, cancellationToken);
        var oldestQueued = await QueryOldestQueuedAtAsync(scope.TenantId, cancellationToken);
        var now = clock.UtcNow;
        return new OperationsOverviewDto(
            now,
            counts,
            oldestQueued,
            workers,
            syncRuns,
            workflows,
            await integrityCache.GetOrCreateAsync(
                scope.TenantId,
                now,
                OverviewIntegrityLifetime,
                token => CalculateAuditIntegrityAsync(scope.TenantId, token),
                cancellationToken));
    }

    public async Task<OperationalJobCollectionDto> ListOperationsAsync(
        string? status,
        string? sourceType,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: false, cancellationToken);
        var items = await QueryOperationsAsync(
            scope.TenantId,
            Normalize(status),
            Normalize(sourceType),
            Math.Clamp(pageSize, 1, 200),
            cancellationToken);
        return new OperationalJobCollectionDto(items, new PageInfoDto(null, items.Count));
    }

    public async Task<IReadOnlyList<SyncRunSummaryDto>> ListSyncRunsAsync(
        int pageSize,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: false, cancellationToken);
        return await ListSyncRunsInternalAsync(scope.TenantId, Math.Clamp(pageSize, 1, 200), cancellationToken);
    }

    public async Task<IReadOnlyList<WorkflowRunSummaryDto>> ListWorkflowRunsAsync(
        int pageSize,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: true, cancellationToken);
        return await ListWorkflowRunsInternalAsync(
            scope.TenantId,
            Math.Clamp(pageSize, 1, 200),
            cancellationToken);
    }

    public async Task<CorrelationTraceDto> GetCorrelationTraceAsync(
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(correlationId) || correlationId.Length > 200)
        {
            throw Problem(400, "correlation.invalid", "Ongeldige correlatie-ID", "Geef een niet-lege correlatie-ID van maximaal 200 tekens op.");
        }

        var scope = await RequireScopeAsync(auditReader: true, cancellationToken);
        var normalized = correlationId.Trim();
        var audit = await database.AuditEvents.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId && item.CorrelationId == normalized)
            .OrderBy(item => item.Sequence)
            .ToListAsync(cancellationToken);
        var changeQuery = database.ChangeRecords.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId && item.CorrelationId == normalized);
        var changes = database.Database.IsSqlite()
            ? (await changeQuery.ToListAsync(cancellationToken))
                .OrderBy(item => item.CreatedAt).ToList()
            : await changeQuery.OrderBy(item => item.CreatedAt).ToListAsync(cancellationToken);
        var operations = await QueryOperationsAsync(scope.TenantId, null, null, 500, cancellationToken);
        var matchedOperations = operations.Where(item => item.CorrelationId == normalized).ToArray();
        if (audit.Count == 0 && changes.Count == 0 && matchedOperations.Length == 0)
        {
            throw Problem(404, "correlation.notFound", "Correlatie niet gevonden", "Binnen de actieve tenant zijn geen records voor deze correlatie-ID gevonden.");
        }

        return new CorrelationTraceDto(
            normalized,
            audit.Select(MapAudit).ToArray(),
            changes.Select(MapChange).ToArray(),
            matchedOperations);
    }

    public async Task<ExportRecordDto> CreateExportAsync(
        ExportRequestDto request,
        string idempotencyKey,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: true, cancellationToken);
        RequireIdempotencyKey(idempotencyKey);
        var normalizedSelection = NormalizeSelection(request.Selection);
        var dataset = ReadDataset(normalizedSelection);
        if (!ExportFields.TryGetValue(dataset, out var allowedFields))
        {
            throw Problem(400, "export.datasetUnsupported", "Exportdataset niet ondersteund", "Kies audit, changes, jobs, findings of workflows.");
        }

        if (dataset == "jobs" && !scope.IsOperationsReader)
        {
            throw Problem(403, "authorization.roleMissing", "Onvoldoende platformrol", "De jobexport vereist Cloud Administrator of Platform Administrator.");
        }

        var format = request.Format.Trim().ToLowerInvariant();
        if (format is not ("csv" or "json"))
        {
            throw Problem(400, "export.formatUnsupported", "Exportformaat niet ondersteund", "Kies csv of json.");
        }

        var purpose = ValidatePurpose(request.Purpose);
        var fields = request.Fields is { Count: > 0 }
            ? request.Fields.Select(item => item.Trim()).Distinct(StringComparer.Ordinal).ToArray()
            : allowedFields.Order(StringComparer.Ordinal).ToArray();
        if (fields.Length == 0 || fields.Any(field => !allowedFields.Contains(field)))
        {
            throw Problem(400, "export.fieldsInvalid", "Ongeldige exportvelden", "Gebruik uitsluitend velden uit het allowlisted datasetcontract.");
        }

        var selectionJson = JsonSerializer.Serialize(normalizedSelection, JsonOptions);
        var fieldsJson = JsonSerializer.Serialize(fields, JsonOptions);
        var intentHash = Hash($"{dataset}\n{format}\n{purpose}\n{selectionJson}\n{fieldsJson}");
        var existing = await database.OperationalExports.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == scope.TenantId && item.IdempotencyKey == idempotencyKey,
            cancellationToken);
        if (existing is not null)
        {
            if (!FixedEquals(existing.IntentHash, intentHash))
            {
                throw Problem(409, "idempotency.intentMismatch", "Idempotencyconflict", "Deze idempotency-key is al gebruikt voor een andere exportintentie.");
            }

            return MapExport(existing);
        }

        return await CreateExportRecordAsync(
            scope,
            dataset,
            format,
            purpose,
            selectionJson,
            fieldsJson,
            DatasetClassification(dataset),
            "operational-v1",
            idempotencyKey,
            intentHash,
            correlationId,
            cancellationToken);
    }

    public async Task<ExportRecordDto> CreateSupportBundleAsync(
        SupportBundleRequestDto request,
        string idempotencyKey,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: false, cancellationToken);
        if (!scope.Actor.Roles.Contains(McopConstants.PlatformAdministratorRole, StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "authorization.platformAdministratorRequired",
                "Platform Administrator vereist",
                "Supportbundels bevatten vertrouwelijke platformdiagnostiek en vereisen Platform Administrator.");
        }
        RequireIdempotencyKey(idempotencyKey);
        var purpose = ValidatePurpose(request.Purpose);
        var intentHash = Hash($"supportBundle\nzip\n{purpose}");
        var existing = await database.OperationalExports.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == scope.TenantId && item.IdempotencyKey == idempotencyKey,
            cancellationToken);
        if (existing is not null)
        {
            if (!FixedEquals(existing.IntentHash, intentHash))
            {
                throw Problem(409, "idempotency.intentMismatch", "Idempotencyconflict", "Deze idempotency-key is al gebruikt voor een andere supportbundelintentie.");
            }

            return MapExport(existing);
        }

        return await CreateExportRecordAsync(
            scope,
            "supportBundle",
            "zip",
            purpose,
            """{"dataset":"supportBundle"}""",
            "[]",
            "confidential",
            "support-safe-v1",
            idempotencyKey,
            intentHash,
            correlationId,
            cancellationToken);
    }

    public async Task<ExportRecordDto> GetExportAsync(Guid id, CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: true, cancellationToken);
        var record = await database.OperationalExports.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TenantId == scope.TenantId && item.Id == id, cancellationToken)
            ?? throw Problem(404, "export.notFound", "Export niet gevonden", "Controleer de export-ID binnen de actieve tenant.");
        EnsureExportReadAuthorized(scope, record);
        return MapExport(record);
    }

    public async Task<ExportDownloadTokenDto> CreateDownloadTokenAsync(
        Guid id,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: true, cancellationToken);
        var export = await database.OperationalExports.SingleOrDefaultAsync(
            item => item.TenantId == scope.TenantId && item.Id == id,
            cancellationToken)
            ?? throw Problem(404, "export.notFound", "Export niet gevonden", "Controleer de export-ID binnen de actieve tenant.");
        EnsureExportReadAuthorized(scope, export);
        EnsureDownloadable(export);
        var rawToken = Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = clock.UtcNow;
        var expiresAt = new[] { now.AddMinutes(2), export.ExpiresAt }.Min();
        database.ExportDownloadGrants.Add(new ExportDownloadGrant
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            ExportId = export.Id,
            ActorId = scope.Actor.PlatformUserId,
            TokenHash = Hash(rawToken),
            CreatedAt = now,
            ExpiresAt = expiresAt
        });
        database.AuditEvents.Add(Audit(
            scope,
            "ExportDownloadAuthorized",
            "export",
            export.Id.ToString("D"),
            correlationId,
            "Een eenmalige, kortlevende exportdownload is geautoriseerd.",
            new { exportId = export.Id, export.Dataset, expiresAt },
            "confidential"));
        await database.SaveChangesAsync(cancellationToken);
        return new ExportDownloadTokenDto(
            export.Id,
            $"/api/v1/exports/{export.Id:D}/download",
            rawToken,
            expiresAt);
    }

    public async Task<ExportDownloadFile> DownloadAsync(
        Guid id,
        string token,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync(auditReader: true, cancellationToken);
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200)
        {
            throw Problem(403, "export.downloadDenied", "Download niet toegestaan", "De eenmalige downloadgrant ontbreekt of is ongeldig.");
        }

        var export = await database.OperationalExports.SingleOrDefaultAsync(
            item => item.TenantId == scope.TenantId && item.Id == id,
            cancellationToken)
            ?? throw Problem(404, "export.notFound", "Export niet gevonden", "Controleer de export-ID binnen de actieve tenant.");
        EnsureExportReadAuthorized(scope, export);
        EnsureDownloadable(export);
        var tokenHash = Hash(token);
        var grant = await database.ExportDownloadGrants.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == scope.TenantId
                    && item.ExportId == id
                    && item.ActorId == scope.Actor.PlatformUserId
                    && item.TokenHash == tokenHash,
            cancellationToken);
        var now = clock.UtcNow;
        if (grant is null || grant.UsedAt is not null || grant.ExpiresAt <= now)
        {
            throw Problem(403, "export.downloadDenied", "Download niet toegestaan", "De eenmalige downloadgrant is ongeldig, verlopen of al gebruikt.");
        }

        var claimed = await database.ExportDownloadGrants
            .Where(item => item.Id == grant.Id && item.UsedAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(item => item.UsedAt, now),
                cancellationToken);
        if (claimed != 1)
        {
            throw Problem(403, "export.downloadDenied", "Download niet toegestaan", "De eenmalige downloadgrant is ongeldig, verlopen of al gebruikt.");
        }

        var content = await storage.ReadAsync(export.StorageName!, cancellationToken);
        var actualHash = Hash(content);
        if (!FixedEquals(actualHash, export.Sha256!))
        {
            throw Problem(503, "export.integrityFailed", "Exportintegriteit ongeldig", "Het exportbestand wijkt af van de vastgelegde SHA-256-hash; downloaden is geblokkeerd.");
        }

        database.AuditEvents.Add(Audit(
            scope,
            "ExportDownloaded",
            "export",
            export.Id.ToString("D"),
            correlationId,
            "Een gecontroleerde export is eenmalig gedownload.",
            new { exportId = export.Id, export.Dataset, export.Sha256, export.SizeBytes },
            "confidential"));
        await database.SaveChangesAsync(cancellationToken);
        var extension = export.Format == "zip" ? "zip" : export.Format;
        return new ExportDownloadFile(
            content,
            export.ContentType!,
            $"mcop-{export.Dataset}-{export.Id:N}.{extension}",
            export.Sha256!);
    }

    private async Task<ExportRecordDto> CreateExportRecordAsync(
        RequestScope scope,
        string dataset,
        string format,
        string purpose,
        string selectionJson,
        string fieldsJson,
        string classification,
        string redactionProfile,
        string idempotencyKey,
        string intentHash,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var record = new OperationalExport
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            RequestedBy = scope.Actor.PlatformUserId,
            Dataset = dataset,
            Format = format,
            Purpose = purpose,
            SelectionJson = selectionJson,
            FieldsJson = fieldsJson,
            Classification = classification,
            RedactionProfile = redactionProfile,
            Status = "queued",
            CorrelationId = correlationId,
            IdempotencyKey = idempotencyKey,
            IntentHash = intentHash,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now.AddMinutes(await ExportRetentionMinutesAsync(cancellationToken))
        };
        database.OperationalExports.Add(record);
        database.AuditEvents.Add(Audit(
            scope,
            "ExportCreated",
            "export",
            record.Id.ToString("D"),
            correlationId,
            dataset == "supportBundle"
                ? "Een geredacteerde operationele supportbundel is aangevraagd."
                : "Een geclassificeerde, tijdgebonden export is aangevraagd.",
            new
            {
                exportId = record.Id,
                record.Dataset,
                record.Format,
                record.Classification,
                record.RedactionProfile,
                record.ExpiresAt
            },
            classification));
        await database.SaveChangesAsync(cancellationToken);
        return MapExport(record);
    }

    private async Task<RequestScope> RequireScopeAsync(
        bool auditReader,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var isAuditor = actor.Roles.Contains(McopConstants.AuditorRole, StringComparer.Ordinal);
        var isOperationsReader = actor.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal)
            || actor.Roles.Contains(McopConstants.PlatformAdministratorRole, StringComparer.Ordinal);
        if ((auditReader && !isAuditor && !isOperationsReader) || (!auditReader && !isOperationsReader))
        {
            throw Problem(403, "authorization.roleMissing", "Onvoldoende platformrol", auditReader
                ? "Deze functie vereist Auditor, Cloud Administrator of Platform Administrator."
                : "Deze functie vereist Cloud Administrator of Platform Administrator.");
        }

        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "security", "read");
        return new RequestScope(actor, session.Tenant.Id, isAuditor, isOperationsReader);
    }

    private static void EnsureExportReadAuthorized(RequestScope scope, OperationalExport export)
    {
        if (export.RequestedBy != scope.Actor.PlatformUserId)
        {
            throw Problem(
                404,
                "export.notFound",
                "Export niet gevonden",
                "Controleer de export-ID binnen de actieve tenant.");
        }

        var policy = export.Dataset switch
        {
            "audit" or "changes" or "findings" or "workflows" =>
                new ExportReadPolicy("confidential", scope.IsAuditor || scope.IsOperationsReader),
            "jobs" => new ExportReadPolicy("internal", scope.IsOperationsReader),
            "supportBundle" => new ExportReadPolicy(
                "confidential",
                scope.Actor.Roles.Contains(McopConstants.PlatformAdministratorRole, StringComparer.Ordinal)),
            _ => null
        };
        if (policy is null
            || !string.Equals(export.Classification, policy.Classification, StringComparison.Ordinal)
            || !policy.RoleAllowed)
        {
            throw Problem(
                403,
                "export.policyDenied",
                "Exporttoegang geweigerd",
                "De huidige rol en dataclassificatie autoriseren deze exportdataset niet.");
        }
    }

    private async Task<AuditIntegrityDto> CalculateAuditIntegrityAsync(
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var events = database.AuditEvents.AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .OrderBy(item => item.Sequence)
            .ThenBy(item => item.Id)
            .Select(item => new
            {
                item.Id,
                item.Sequence,
                item.PayloadJson,
                item.PayloadHash
            })
            .AsAsyncEnumerable();

        var checkedCount = 0;
        var validCount = 0;
        var invalidCount = 0;
        var duplicateSequenceCount = 0;
        var previousSequence = (long?)null;
        var currentSequenceIsDuplicate = false;
        var firstSequence = (long?)null;
        var lastSequence = (long?)null;
        var invalidEventIds = new List<Guid>(20);
        await foreach (var item in events.WithCancellation(cancellationToken))
        {
            checkedCount++;
            firstSequence ??= item.Sequence;
            lastSequence = item.Sequence;
            if (previousSequence == item.Sequence)
            {
                if (!currentSequenceIsDuplicate)
                {
                    duplicateSequenceCount++;
                    currentSequenceIsDuplicate = true;
                }
            }
            else
            {
                previousSequence = item.Sequence;
                currentSequenceIsDuplicate = false;
            }

            if (FixedEquals(item.PayloadHash, Hash(item.PayloadJson)))
            {
                validCount++;
            }
            else
            {
                invalidCount++;
                if (invalidEventIds.Count < 20)
                {
                    invalidEventIds.Add(item.Id);
                }
            }
        }

        return new AuditIntegrityDto(
            invalidCount == 0 && duplicateSequenceCount == 0 ? "healthy" : "critical",
            now,
            checkedCount,
            validCount,
            invalidCount,
            duplicateSequenceCount,
            firstSequence,
            lastSequence,
            invalidEventIds);
    }

    private async Task<IReadOnlyDictionary<string, int>> QueryOperationCountsAsync(
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        MergeCounts(counts, await database.Jobs.AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .GroupBy(item => item.Status)
            .Select(group => new StatusCount(group.Key, group.Count()))
            .ToListAsync(cancellationToken));
        MergeCounts(counts, await database.InventorySyncRuns.AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .GroupBy(item => item.Status)
            .Select(group => new StatusCount(group.Key, group.Count()))
            .ToListAsync(cancellationToken));
        MergeCounts(counts, await database.WorkflowRuns.AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .GroupBy(item => item.Status)
            .Select(group => new StatusCount(group.Key, group.Count()))
            .ToListAsync(cancellationToken));
        MergeCounts(counts, await database.OperationalExports.AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .GroupBy(item => item.Status)
            .Select(group => new StatusCount(group.Key, group.Count()))
            .ToListAsync(cancellationToken));
        return counts;
    }

    private async Task<DateTimeOffset?> QueryOldestQueuedAtAsync(
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var candidates = new[]
        {
            await OldestAsync(database.Jobs.AsNoTracking()
                .Where(item => item.TenantId == tenantId && (item.Status == "queued" || item.Status == "waiting"))
                .Select(item => item.CreatedAt), cancellationToken),
            await OldestAsync(database.InventorySyncRuns.AsNoTracking()
                .Where(item => item.TenantId == tenantId && (item.Status == "queued" || item.Status == "waiting"))
                .Select(item => item.StartedAt), cancellationToken),
            await OldestAsync(database.WorkflowRuns.AsNoTracking()
                .Where(item => item.TenantId == tenantId && (item.Status == "queued" || item.Status == "waiting"))
                .Select(item => item.CreatedAt), cancellationToken),
            await OldestAsync(database.OperationalExports.AsNoTracking()
                .Where(item => item.TenantId == tenantId && (item.Status == "queued" || item.Status == "waiting"))
                .Select(item => item.CreatedAt), cancellationToken)
        };
        return candidates.Where(item => item.HasValue).Min();
    }

    private async Task<DateTimeOffset?> OldestAsync(
        IQueryable<DateTimeOffset> query,
        CancellationToken cancellationToken)
    {
        if (database.Database.IsSqlite())
        {
            return (await query.ToListAsync(cancellationToken))
                .Select(item => (DateTimeOffset?)item)
                .Min();
        }

        return await query.Select(item => (DateTimeOffset?)item).MinAsync(cancellationToken);
    }

    private static void MergeCounts(
        IDictionary<string, int> destination,
        IEnumerable<StatusCount> source)
    {
        foreach (var item in source)
        {
            destination.TryGetValue(item.Status, out var current);
            destination[item.Status] = current + item.Count;
        }
    }

    private async Task<IReadOnlyList<OperationalJobDto>> QueryOperationsAsync(
        Guid tenantId,
        string? status,
        string? sourceType,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var take = Math.Clamp(pageSize, 1, 500);
        var result = new List<OperationalJobDto>();
        if (sourceType is null or "action")
        {
            var actionQuery = database.Jobs.AsNoTracking()
                .Where(item => item.TenantId == tenantId);
            var jobs = database.Database.IsSqlite()
                ? (await actionQuery.ToListAsync(cancellationToken))
                    .OrderByDescending(item => item.CreatedAt).Take(take).ToList()
                : await actionQuery.OrderByDescending(item => item.CreatedAt)
                    .Take(take).ToListAsync(cancellationToken);
            result.AddRange(jobs.Select(item => new OperationalJobDto(
                item.Id,
                "action",
                item.JobType,
                item.Status,
                item.Provider,
                item.OperationCode,
                item.Attempts,
                item.WorkerId,
                item.LeaseExpiresAt,
                item.CreatedAt,
                item.CompletedAt ?? item.CreatedAt,
                item.CompletedAt,
                item.CorrelationId)));
        }

        if (sourceType is null or "inventory")
        {
            var inventoryQuery = database.InventorySyncRuns.AsNoTracking()
                .Where(item => item.TenantId == tenantId);
            var runs = database.Database.IsSqlite()
                ? (await inventoryQuery.ToListAsync(cancellationToken))
                    .OrderByDescending(item => item.StartedAt).Take(take).ToList()
                : await inventoryQuery.OrderByDescending(item => item.StartedAt)
                    .Take(take).ToListAsync(cancellationToken);
            result.AddRange(runs.Select(item => new OperationalJobDto(
                item.Id,
                "inventory",
                "inventorySync",
                item.Status,
                item.ProviderCode,
                $"{item.Mode}:{item.Scope}",
                item.Attempt,
                null,
                null,
                item.StartedAt,
                item.HeartbeatAt ?? item.CompletedAt ?? item.StartedAt,
                item.CompletedAt,
                item.CorrelationId)));
        }

        if (sourceType is null or "workflow")
        {
            var workflowQuery = database.WorkflowRuns.AsNoTracking()
                .Where(item => item.TenantId == tenantId);
            var runs = database.Database.IsSqlite()
                ? (await workflowQuery.ToListAsync(cancellationToken))
                    .OrderByDescending(item => item.CreatedAt).Take(take).ToList()
                : await workflowQuery.OrderByDescending(item => item.CreatedAt)
                    .Take(take).ToListAsync(cancellationToken);
            var definitionIds = runs.Select(item => item.WorkflowDefinitionId).Distinct().ToArray();
            var definitions = await database.WorkflowDefinitions.AsNoTracking()
                .Where(item => definitionIds.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, cancellationToken);
            var runIds = runs.Select(item => item.Id).ToArray();
            var attemptCounts = await database.WorkflowStepAttempts.AsNoTracking()
                .Where(item => runIds.Contains(item.WorkflowRunId))
                .GroupBy(item => item.WorkflowRunId)
                .Select(group => new WorkflowAttemptCount(group.Key, group.Count()))
                .ToDictionaryAsync(item => item.WorkflowRunId, item => item.Count, cancellationToken);
            result.AddRange(runs.Select(item =>
            {
                var definition = definitions[item.WorkflowDefinitionId];
                return new OperationalJobDto(
                    item.Id,
                    "workflow",
                    "workflowRun",
                    item.Status,
                    null,
                    $"{definition.Code}:v{definition.Version}",
                    attemptCounts.GetValueOrDefault(item.Id),
                    null,
                    null,
                    item.CreatedAt,
                    item.UpdatedAt,
                    item.CompletedAt,
                    item.CorrelationId);
            }));
        }

        if (sourceType is null or "export")
        {
            var exportQuery = database.OperationalExports.AsNoTracking()
                .Where(item => item.TenantId == tenantId);
            var exports = database.Database.IsSqlite()
                ? (await exportQuery.ToListAsync(cancellationToken))
                    .OrderByDescending(item => item.CreatedAt).Take(take).ToList()
                : await exportQuery.OrderByDescending(item => item.CreatedAt)
                    .Take(take).ToListAsync(cancellationToken);
            result.AddRange(exports.Select(item => new OperationalJobDto(
                item.Id,
                "export",
                item.Dataset == "supportBundle" ? "supportBundle" : "export",
                item.Status,
                null,
                $"{item.Dataset}:{item.Format}",
                item.Status == "failed" ? 1 : 0,
                "api-export-worker",
                null,
                item.CreatedAt,
                item.UpdatedAt,
                item.CompletedAt,
                item.CorrelationId)));
        }

        return result
            .Where(item => status is null || item.Status == status)
            .OrderByDescending(item => item.CreatedAt)
            .Take(take)
            .ToArray();
    }

    private async Task<IReadOnlyList<WorkerHealthDto>> ListWorkersInternalAsync(
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        return (await database.WorkerInstances.AsNoTracking()
                .OrderBy(item => item.WorkerId)
                .ToListAsync(cancellationToken))
            .Select(item => new WorkerHealthDto(
                item.WorkerId,
                item.LastHeartbeatAt < now.AddMinutes(-2) ? "offline" : item.Status,
                item.LastHeartbeatAt,
                item.ImageDigest,
                item.CatalogHash,
                item.ModuleLockHash,
                item.FreeSlots))
            .ToArray();
    }

    private async Task<IReadOnlyList<SyncRunSummaryDto>> ListSyncRunsInternalAsync(
        Guid tenantId,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = database.InventorySyncRuns.AsNoTracking()
            .Where(item => item.TenantId == tenantId);
        var runs = database.Database.IsSqlite()
            ? (await query.ToListAsync(cancellationToken))
                .OrderByDescending(item => item.StartedAt).Take(pageSize).ToList()
            : await query.OrderByDescending(item => item.StartedAt)
                .Take(pageSize).ToListAsync(cancellationToken);
        return runs.Select(item => new SyncRunSummaryDto(
                item.Id,
                item.ProviderCode,
                item.Scope,
                item.Mode,
                item.Status,
                item.Attempt,
                item.StartedAt,
                item.CompletedAt,
                item.CorrelationId))
            .ToArray();
    }

    private async Task<IReadOnlyList<WorkflowRunSummaryDto>> ListWorkflowRunsInternalAsync(
        Guid tenantId,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = database.WorkflowRuns.AsNoTracking()
            .Where(item => item.TenantId == tenantId);
        var runs = database.Database.IsSqlite()
            ? (await query.ToListAsync(cancellationToken))
                .OrderByDescending(item => item.CreatedAt).Take(pageSize).ToList()
            : await query.OrderByDescending(item => item.CreatedAt)
                .Take(pageSize).ToListAsync(cancellationToken);
        var definitionIds = runs.Select(item => item.WorkflowDefinitionId).Distinct().ToArray();
        var definitions = await database.WorkflowDefinitions.AsNoTracking()
            .Where(item => definitionIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        return runs.Select(item =>
        {
            var definition = definitions[item.WorkflowDefinitionId];
            return new WorkflowRunSummaryDto(
                item.Id,
                definition.Code,
                definition.Version,
                item.Status,
                item.CurrentStepId,
                item.CreatedAt,
                item.UpdatedAt,
                item.CompletedAt,
                item.CorrelationId);
        }).ToArray();
    }

    private void EnsureDownloadable(OperationalExport export)
    {
        if (export.ExpiresAt <= clock.UtcNow)
        {
            throw Problem(410, "export.expired", "Export verlopen", "De export is verlopen en kan niet meer worden gedownload.");
        }

        if (export.Status != "ready" || string.IsNullOrWhiteSpace(export.StorageName)
            || string.IsNullOrWhiteSpace(export.ContentType) || string.IsNullOrWhiteSpace(export.Sha256))
        {
            throw Problem(409, "export.notReady", "Export niet gereed", "Wacht tot de exportstatus ready is.");
        }
    }

    private static AuditEventDto MapAudit(AuditEvent item) =>
        new(
            item.Id,
            item.Sequence,
            item.OccurredAt,
            item.EventType,
            item.ActorId,
            item.TargetType,
            item.TargetId,
            item.CorrelationId,
            item.Classification,
            item.Summary,
            item.PayloadHash,
            FixedEquals(item.PayloadHash, Hash(item.PayloadJson)) ? "valid" : "invalid");

    private static ChangeRecordDto MapChange(ChangeRecord item) =>
        new(
            item.Id,
            item.ActionCode,
            item.TargetObjectId,
            item.Risk,
            DeserializeDictionary(item.BeforeStateJson),
            DeserializeDictionary(item.ProposedStateJson),
            DeserializeDictionary(item.AfterStateJson),
            item.ExecutionResult,
            item.ValidationResult,
            item.CorrelationId,
            item.CreatedAt);

    private static ExportRecordDto MapExport(OperationalExport item) =>
        new(
            item.Id,
            item.Dataset,
            item.Format,
            item.Status,
            item.Classification,
            item.RedactionProfile,
            item.RowCount,
            item.SizeBytes,
            item.CreatedAt,
            item.ExpiresAt,
            null,
            item.Sha256,
            item.CorrelationId,
            item.FailureCode);

    private AuditEvent Audit(
        RequestScope scope,
        string eventType,
        string targetType,
        string targetId,
        string correlationId,
        string summary,
        object payload,
        string classification)
    {
        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            ActorId = scope.Actor.PlatformUserId,
            OccurredAt = clock.UtcNow,
            EventType = eventType,
            TargetType = targetType,
            TargetId = targetId,
            CorrelationId = correlationId,
            Classification = classification,
            Summary = summary,
            PayloadJson = payloadJson,
            PayloadHash = Hash(payloadJson)
        };
    }

    private static IReadOnlyDictionary<string, JsonElement> NormalizeSelection(
        IReadOnlyDictionary<string, JsonElement> selection)
    {
        var allowed = Set("dataset", "correlationId");
        if (selection.Keys.Any(key => !allowed.Contains(key)))
        {
            throw Problem(400, "export.selectionInvalid", "Exportselectie ongeldig", "Gebruik uitsluitend dataset en optioneel correlationId.");
        }

        var dataset = ReadDataset(selection);
        var normalized = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["dataset"] = JsonSerializer.SerializeToElement(dataset, JsonOptions)
        };
        if (selection.TryGetValue("correlationId", out var correlation))
        {
            if (correlation.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(correlation.GetString())
                || correlation.GetString()!.Trim().Length > 200)
            {
                throw Problem(400, "export.correlationInvalid", "Exportcorrelatie ongeldig", "correlationId moet een niet-lege tekenreeks van maximaal 200 tekens zijn.");
            }

            normalized["correlationId"] = JsonSerializer.SerializeToElement(
                correlation.GetString()!.Trim(),
                JsonOptions);
        }

        return normalized;
    }

    private static string ReadDataset(IReadOnlyDictionary<string, JsonElement> selection)
    {
        if (!selection.TryGetValue("dataset", out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw Problem(400, "export.datasetRequired", "Exportdataset ontbreekt", "selection.dataset is verplicht.");
        }

        return value.GetString()!.Trim();
    }

    private static string ValidatePurpose(string purpose)
    {
        var normalized = purpose?.Trim() ?? string.Empty;
        if (normalized.Length is < 5 or > 300)
        {
            throw Problem(400, "export.purposeInvalid", "Exportdoel ongeldig", "Leg het doel of ticket vast in 5 tot 300 tekens.");
        }

        return normalized;
    }

    private static void RequireIdempotencyKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 200)
        {
            throw Problem(400, "idempotency.required", "Idempotency-key ontbreekt", "Gebruik een niet-lege Idempotency-Key van maximaal 200 tekens.");
        }
    }

    private static void ValidateWindow(DateTimeOffset? from, DateTimeOffset? to)
    {
        if (from is not null && to is not null && from > to)
        {
            throw Problem(400, "filter.windowInvalid", "Ongeldig tijdvenster", "De vanafdatum moet vóór of gelijk aan de einddatum liggen.");
        }
    }

    private static string DatasetClassification(string dataset) => dataset switch
    {
        "jobs" => "internal",
        _ => "confidential"
    };

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IReadOnlyDictionary<string, object?> DeserializeDictionary(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(json, JsonOptions)
        ?? new Dictionary<string, object?>();

    internal static string Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));

    internal static string Hash(byte[] value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    internal static bool FixedEquals(string left, string right) =>
        left.Length == right.Length
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(left),
            Encoding.UTF8.GetBytes(right));

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static IReadOnlySet<string> Set(params string[] values) =>
        new HashSet<string>(values, StringComparer.Ordinal);

    private sealed record ExportReadPolicy(string Classification, bool RoleAllowed);

    private sealed record StatusCount(string Status, int Count);

    private sealed record WorkflowAttemptCount(Guid WorkflowRunId, int Count);

    private static McopProblemException Problem(int status, string code, string title, string detail) =>
        new(status, code, title, detail);

    private sealed record RequestScope(
        ActorContext Actor,
        Guid TenantId,
        bool IsAuditor,
        bool IsOperationsReader);
}
