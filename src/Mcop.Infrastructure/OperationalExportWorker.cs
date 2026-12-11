using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mcop.Infrastructure;

public sealed record StoredExportArtifact(
    string StorageName,
    long SizeBytes,
    string Sha256);

public sealed class OperationalExportStorage
{
    private readonly string root;

    public OperationalExportStorage(IConfiguration configuration)
    {
        root = Path.GetFullPath(configuration["MCOP_EXPORT_PATH"] ?? "data/exports");
        Directory.CreateDirectory(root);
    }

    public async Task<StoredExportArtifact> WriteAsync(
        Guid exportId,
        string extension,
        byte[] content,
        CancellationToken cancellationToken)
    {
        if (extension is not ("csv" or "json" or "zip"))
        {
            throw new InvalidOperationException("Unsupported export extension.");
        }

        var storageName = $"{exportId:N}.{extension}";
        var finalPath = Resolve(storageName);
        var temporaryPath = Resolve($"{storageName}.tmp");
        await File.WriteAllBytesAsync(temporaryPath, content, cancellationToken);
        File.Move(temporaryPath, finalPath, true);
        return new StoredExportArtifact(
            storageName,
            content.LongLength,
            M9OperationsService.Hash(content));
    }

    public Task<byte[]> ReadAsync(string storageName, CancellationToken cancellationToken) =>
        File.ReadAllBytesAsync(Resolve(storageName), cancellationToken);

    public void DeleteIfExists(string? storageName)
    {
        if (!string.IsNullOrWhiteSpace(storageName))
        {
            File.Delete(Resolve(storageName));
        }
    }

    private string Resolve(string storageName)
    {
        if (!string.Equals(Path.GetFileName(storageName), storageName, StringComparison.Ordinal)
            || storageName.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Unsafe export storage name.");
        }

        var path = Path.GetFullPath(Path.Combine(root, storageName));
        if (!path.StartsWith($"{root}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Export storage path escaped its configured root.");
        }

        return path;
    }
}

public sealed class OperationalExportWorker(
    IServiceScopeFactory scopeFactory,
    OperationalExportStorage storage,
    IClock clock,
    IHostedLoopLivenessRegistry liveness,
    ILogger<OperationalExportWorker> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly IdleBackoff backoff = new(
        TimeSpan.FromMilliseconds(250),
        HostedLoopPolicy.MaximumIdleDelay);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        liveness.Heartbeat(PlatformHostedLoops.OperationalExport);
        while (!stoppingToken.IsCancellationRequested)
        {
            liveness.Heartbeat(PlatformHostedLoops.OperationalExport);
            try
            {
                await RecoverAndExpireAsync(stoppingToken);
                if (await ProcessNextAsync(stoppingToken))
                {
                    backoff.Reset();
                }
                else
                {
                    await Task.Delay(backoff.Next(), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    "Operational export worker iteration failed with normalized category {Category} and type {ExceptionType}.",
                    exception is IOException ? "storage" : "internal",
                    exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }

    private async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        Guid? exportId;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var queuedQuery = database.OperationalExports.AsNoTracking()
                .Where(item => item.Status == "queued");
            var queued = database.Database.IsSqlite()
                ? (await queuedQuery.ToListAsync(cancellationToken))
                    .OrderBy(item => item.CreatedAt)
                    .FirstOrDefault()
                : await queuedQuery.OrderBy(item => item.CreatedAt)
                    .FirstOrDefaultAsync(cancellationToken);
            if (queued is null)
            {
                return false;
            }

            var now = clock.UtcNow;
            var claimed = await database.OperationalExports
                .Where(item => item.Id == queued.Id && item.Status == "queued")
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.Status, "running")
                        .SetProperty(item => item.UpdatedAt, now),
                    cancellationToken);
            if (claimed != 1)
            {
                return true;
            }

            exportId = queued.Id;
        }

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var export = await database.OperationalExports.SingleAsync(
                item => item.Id == exportId,
                cancellationToken);
            liveness.Heartbeat(PlatformHostedLoops.OperationalExport);
            var artifact = await BuildAsync(database, export, cancellationToken);
            liveness.Heartbeat(PlatformHostedLoops.OperationalExport);
            var stored = await storage.WriteAsync(
                export.Id,
                artifact.Extension,
                artifact.Content,
                cancellationToken);
            liveness.Heartbeat(PlatformHostedLoops.OperationalExport);
            var now = clock.UtcNow;
            export.Status = "ready";
            export.StorageName = stored.StorageName;
            export.ContentType = artifact.ContentType;
            export.RowCount = artifact.RowCount;
            export.SizeBytes = stored.SizeBytes;
            export.Sha256 = stored.Sha256;
            export.UpdatedAt = now;
            export.CompletedAt = now;
            database.AuditEvents.Add(Audit(
                export,
                "ExportReady",
                export.Dataset == "supportBundle"
                    ? "De geredacteerde supportbundel is gereed."
                    : "De geclassificeerde export is gereed.",
                new
                {
                    exportId = export.Id,
                    export.Dataset,
                    export.Format,
                    export.RowCount,
                    export.SizeBytes,
                    export.Sha256,
                    export.ExpiresAt
                },
                now));
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                "Export {ExportId} failed with normalized category {Category} and type {ExceptionType}.",
                exportId,
                exception is IOException ? "storage" : "generation",
                exception.GetType().Name);
            await using var scope = scopeFactory.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var export = await database.OperationalExports.SingleAsync(
                item => item.Id == exportId,
                cancellationToken);
            var now = clock.UtcNow;
            export.Status = "failed";
            export.FailureCode = exception is IOException ? "export.storageFailed" : "export.generationFailed";
            export.FailureMessage = "De export kon niet veilig worden gegenereerd. Gebruik de correlatie-ID voor diagnose.";
            export.UpdatedAt = now;
            export.CompletedAt = now;
            database.AuditEvents.Add(Audit(
                export,
                "ExportFailed",
                "Exportgeneratie is veilig gestopt.",
                new { exportId = export.Id, export.FailureCode },
                now));
            await database.SaveChangesAsync(cancellationToken);
        }

        return true;
    }

    private async Task RecoverAndExpireAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var now = clock.UtcNow;
        var interruptedQuery = database.OperationalExports.Where(item => item.Status == "running");
        var interrupted = database.Database.IsSqlite()
            ? (await interruptedQuery.ToListAsync(cancellationToken))
                .Where(item => item.UpdatedAt < now.AddMinutes(-2)).ToList()
            : await interruptedQuery.Where(item => item.UpdatedAt < now.AddMinutes(-2))
                .ToListAsync(cancellationToken);
        foreach (var export in interrupted)
        {
            export.Status = "queued";
            export.UpdatedAt = now;
        }

        var expiredQuery = database.OperationalExports.Where(item => item.Status == "ready");
        var expired = database.Database.IsSqlite()
            ? (await expiredQuery.ToListAsync(cancellationToken))
                .Where(item => item.ExpiresAt <= now).ToList()
            : await expiredQuery.Where(item => item.ExpiresAt <= now)
                .ToListAsync(cancellationToken);
        foreach (var export in expired)
        {
            storage.DeleteIfExists(export.StorageName);
            export.Status = "expired";
            export.StorageName = null;
            export.UpdatedAt = now;
            database.AuditEvents.Add(Audit(
                export,
                "ExportExpired",
                "De tijdgebonden export is verlopen en het bestand is verwijderd.",
                new { exportId = export.Id, export.Sha256, export.SizeBytes },
                now));
        }

        if (interrupted.Count > 0 || expired.Count > 0)
        {
            await database.SaveChangesAsync(cancellationToken);
        }
    }

    private static async Task<Artifact> BuildAsync(
        McopDbContext database,
        OperationalExport export,
        CancellationToken cancellationToken)
    {
        if (export.Dataset == "supportBundle")
        {
            return await BuildSupportBundleAsync(database, export, cancellationToken);
        }

        var fields = JsonSerializer.Deserialize<string[]>(export.FieldsJson, JsonOptions) ?? [];
        var rows = await LoadRowsAsync(database, export, cancellationToken);
        var content = export.Format == "csv"
            ? BuildCsv(rows, fields)
            : Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rows, JsonOptions));
        return new Artifact(
            export.Format,
            export.Format == "csv" ? "text/csv; charset=utf-8" : "application/json",
            content,
            rows.Count);
    }

    private static async Task<IReadOnlyList<Dictionary<string, object?>>> LoadRowsAsync(
        McopDbContext database,
        OperationalExport export,
        CancellationToken cancellationToken)
    {
        var fields = JsonSerializer.Deserialize<string[]>(export.FieldsJson, JsonOptions) ?? [];
        var selection = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            export.SelectionJson,
            JsonOptions) ?? [];
        var correlationId = ReadOptionalString(selection, "correlationId");
        var rows = export.Dataset switch
        {
            "audit" => await LoadAuditAsync(database, export.TenantId, correlationId, cancellationToken),
            "changes" => await LoadChangesAsync(database, export.TenantId, correlationId, cancellationToken),
            "jobs" => await LoadJobsAsync(database, export.TenantId, correlationId, cancellationToken),
            "findings" => await LoadFindingsAsync(database, export.TenantId, cancellationToken),
            "workflows" => await LoadWorkflowsAsync(database, export.TenantId, correlationId, cancellationToken),
            _ => throw new InvalidOperationException("Unsupported export dataset.")
        };
        return rows.Select(row => fields.ToDictionary(
            field => field,
            field => row.TryGetValue(field, out var value)
                ? OperationalRedactor.Redact(value)
                : null,
            StringComparer.Ordinal)).ToArray();
    }

    private static async Task<IReadOnlyList<Dictionary<string, object?>>> LoadAuditAsync(
        McopDbContext database,
        Guid tenantId,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        var query = database.AuditEvents.AsNoTracking().Where(item => item.TenantId == tenantId);
        if (correlationId is not null)
        {
            query = query.Where(item => item.CorrelationId == correlationId);
        }

        return (await query.OrderBy(item => item.Sequence).Take(5000).ToListAsync(cancellationToken))
            .Select(item => Row(
                ("id", item.Id),
                ("sequence", item.Sequence),
                ("occurredAt", item.OccurredAt),
                ("eventType", item.EventType),
                ("actorId", item.ActorId),
                ("targetType", item.TargetType),
                ("targetId", item.TargetId),
                ("correlationId", item.CorrelationId),
                ("classification", item.Classification),
                ("summary", item.Summary),
                ("payloadHash", item.PayloadHash)))
            .ToArray();
    }

    private static async Task<IReadOnlyList<Dictionary<string, object?>>> LoadChangesAsync(
        McopDbContext database,
        Guid tenantId,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        var query = database.ChangeRecords.AsNoTracking().Where(item => item.TenantId == tenantId);
        if (correlationId is not null)
        {
            query = query.Where(item => item.CorrelationId == correlationId);
        }

        var changes = database.Database.IsSqlite()
            ? (await query.ToListAsync(cancellationToken))
                .OrderBy(item => item.CreatedAt).Take(5000).ToList()
            : await query.OrderBy(item => item.CreatedAt).Take(5000).ToListAsync(cancellationToken);
        return changes
            .Select(item => Row(
                ("id", item.Id),
                ("actionCode", item.ActionCode),
                ("targetObjectId", item.TargetObjectId),
                ("risk", item.Risk),
                ("executionResult", item.ExecutionResult),
                ("validationResult", item.ValidationResult),
                ("correlationId", item.CorrelationId),
                ("createdAt", item.CreatedAt),
                ("beforeState", ParseJson(item.BeforeStateJson)),
                ("proposedState", ParseJson(item.ProposedStateJson)),
                ("afterState", ParseJson(item.AfterStateJson))))
            .ToArray();
    }

    private static async Task<IReadOnlyList<Dictionary<string, object?>>> LoadJobsAsync(
        McopDbContext database,
        Guid tenantId,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        var query = database.Jobs.AsNoTracking().Where(item => item.TenantId == tenantId);
        if (correlationId is not null)
        {
            query = query.Where(item => item.CorrelationId == correlationId);
        }

        var jobs = database.Database.IsSqlite()
            ? (await query.ToListAsync(cancellationToken))
                .OrderBy(item => item.CreatedAt).Take(5000).ToList()
            : await query.OrderBy(item => item.CreatedAt).Take(5000).ToListAsync(cancellationToken);
        return jobs
            .Select(item => Row(
                ("id", item.Id),
                ("sourceType", "action"),
                ("jobType", item.JobType),
                ("status", item.Status),
                ("provider", item.Provider),
                ("operationCode", item.OperationCode),
                ("attempts", item.Attempts),
                ("workerId", item.WorkerId),
                ("createdAt", item.CreatedAt),
                ("updatedAt", item.CompletedAt ?? item.CreatedAt),
                ("completedAt", item.CompletedAt),
                ("correlationId", item.CorrelationId)))
            .ToArray();
    }

    private static async Task<IReadOnlyList<Dictionary<string, object?>>> LoadFindingsAsync(
        McopDbContext database,
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var query = database.Findings.AsNoTracking().Where(item => item.TenantId == tenantId);
        var findings = database.Database.IsSqlite()
            ? (await query.ToListAsync(cancellationToken))
                .OrderByDescending(item => item.Severity)
                .ThenBy(item => item.DueAt)
                .Take(5000)
                .ToList()
            : await query.OrderByDescending(item => item.Severity)
                .ThenBy(item => item.DueAt)
                .Take(5000)
                .ToListAsync(cancellationToken);
        return findings.Select(item => Row(
                ("id", item.Id),
                ("ruleCode", item.RuleCode),
                ("ruleVersion", item.RuleVersion),
                ("severity", item.Severity),
                ("status", item.Status),
                ("title", item.Title),
                ("targetType", item.TargetType),
                ("targetObjectId", item.TargetObjectId),
                ("dueAt", item.DueAt),
                ("firstDetectedAt", item.FirstDetectedAt),
                ("lastDetectedAt", item.LastDetectedAt)))
            .ToArray();
    }

    private static async Task<IReadOnlyList<Dictionary<string, object?>>> LoadWorkflowsAsync(
        McopDbContext database,
        Guid tenantId,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        var query = database.WorkflowRuns.AsNoTracking().Where(item => item.TenantId == tenantId);
        if (correlationId is not null)
        {
            query = query.Where(item => item.CorrelationId == correlationId);
        }

        var runs = database.Database.IsSqlite()
            ? (await query.ToListAsync(cancellationToken))
                .OrderBy(item => item.CreatedAt).Take(5000).ToList()
            : await query.OrderBy(item => item.CreatedAt).Take(5000).ToListAsync(cancellationToken);
        var definitionIds = runs.Select(item => item.WorkflowDefinitionId).Distinct().ToArray();
        var definitions = await database.WorkflowDefinitions.AsNoTracking()
            .Where(item => definitionIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        return runs.Select(item =>
        {
            var definition = definitions[item.WorkflowDefinitionId];
            return Row(
                ("id", item.Id),
                ("code", definition.Code),
                ("version", definition.Version),
                ("status", item.Status),
                ("currentStepId", item.CurrentStepId),
                ("createdAt", item.CreatedAt),
                ("updatedAt", item.UpdatedAt),
                ("completedAt", item.CompletedAt),
                ("correlationId", item.CorrelationId));
        }).ToArray();
    }

    private static async Task<Artifact> BuildSupportBundleAsync(
        McopDbContext database,
        OperationalExport export,
        CancellationToken cancellationToken)
    {
        var providers = await database.ProviderConnections.AsNoTracking()
            .Where(item => item.TenantId == export.TenantId)
            .OrderBy(item => item.ProviderCode)
            .Select(item => new
            {
                item.ProviderCode,
                item.AuthMode,
                item.Status,
                item.LastHealthAt,
                item.LastSuccessAt,
                item.UpdatedAt
            })
            .ToListAsync(cancellationToken);
        var workers = await database.WorkerInstances.AsNoTracking()
            .OrderBy(item => item.WorkerId)
            .Select(item => new
            {
                item.WorkerId,
                item.Status,
                item.FreeSlots,
                item.LastHeartbeatAt,
                item.ImageDigest,
                item.CatalogHash,
                item.ModuleLockHash
            })
            .ToListAsync(cancellationToken);
        var syncQuery = database.InventorySyncRuns.AsNoTracking()
            .Where(item => item.TenantId == export.TenantId);
        var syncEntities = database.Database.IsSqlite()
            ? (await syncQuery.ToListAsync(cancellationToken))
                .OrderByDescending(item => item.StartedAt).Take(50).ToList()
            : await syncQuery.OrderByDescending(item => item.StartedAt)
                .Take(50).ToListAsync(cancellationToken);
        var syncRuns = syncEntities.Select(item => new
        {
            item.Id,
            item.ProviderCode,
            item.Scope,
            item.Mode,
            item.Status,
            item.Attempt,
            item.StartedAt,
            item.CompletedAt,
            item.CorrelationId
        }).ToArray();
        var jobs = await database.Jobs.AsNoTracking()
            .Where(item => item.TenantId == export.TenantId)
            .GroupBy(item => item.Status)
            .Select(group => new { status = group.Key, count = group.Count() })
            .ToListAsync(cancellationToken);
        var audit = await database.AuditEvents.AsNoTracking()
            .Where(item => item.TenantId == export.TenantId)
            .OrderBy(item => item.Sequence)
            .ToListAsync(cancellationToken);
        var invalidHashes = audit.Count(item =>
            !M9OperationsService.FixedEquals(item.PayloadHash, M9OperationsService.Hash(item.PayloadJson)));
        var duplicateSequences = audit.GroupBy(item => item.Sequence).Count(group => group.Count() > 1);
        var generatedAt = DateTimeOffset.UtcNow;
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteJson(archive, "manifest.json", new
            {
                schemaVersion = 1,
                platformVersion = "1.0.0-rc.1",
                generatedAt,
                exportId = export.Id,
                tenantFingerprint = M9OperationsService.Hash(export.TenantId.ToString("D"))[..16],
                export.Classification,
                export.RedactionProfile,
                included = new[]
                {
                    "provider-status", "worker-status", "recent-sync-runs",
                    "aggregate-job-status", "audit-integrity"
                },
                excluded = new[]
                {
                    "tokens", "secrets", "cookies", "authorization-headers",
                    "provider-payloads", "audit-payloads", "job-parameters",
                    "mailbox-content", "raw-logs"
                }
            });
            WriteJson(archive, "providers.json", providers);
            WriteJson(archive, "workers.json", workers);
            WriteJson(archive, "sync-runs.json", syncRuns);
            WriteJson(archive, "job-counts.json", jobs);
            WriteJson(archive, "audit-integrity.json", new
            {
                status = invalidHashes == 0 && duplicateSequences == 0 ? "healthy" : "critical",
                checkedCount = audit.Count,
                validCount = audit.Count - invalidHashes,
                invalidCount = invalidHashes,
                duplicateSequenceCount = duplicateSequences,
                firstSequence = audit.Count == 0 ? null : (long?)audit[0].Sequence,
                lastSequence = audit.Count == 0 ? null : (long?)audit[^1].Sequence
            });
        }

        return new Artifact("zip", "application/zip", output.ToArray(), 5);
    }

    private static byte[] BuildCsv(
        IReadOnlyList<Dictionary<string, object?>> rows,
        IReadOnlyList<string> fields)
    {
        var builder = new StringBuilder();
        builder.AppendLine(string.Join(',', fields.Select(CsvCell)));
        foreach (var row in rows)
        {
            builder.AppendLine(string.Join(',', fields.Select(field => CsvCell(ToCell(row[field])))));
        }

        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes(builder.ToString());
    }

    private static string ToCell(object? value) => value switch
    {
        null => string.Empty,
        DateTimeOffset timestamp => timestamp.ToString("O", CultureInfo.InvariantCulture),
        JsonNode node => node.ToJsonString(),
        _ when value.GetType().IsPrimitive => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        _ => JsonSerializer.Serialize(value, JsonOptions)
    };

    private static string CsvCell(string value)
    {
        var safe = SpreadsheetCellSafety.NeutralizeFormula(value);
        return $"\"{safe.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static Dictionary<string, object?> Row(params (string Key, object? Value)[] values) =>
        values.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static JsonNode? ParseJson(string json) => JsonNode.Parse(json);

    private static string? ReadOptionalString(
        IReadOnlyDictionary<string, JsonElement> values,
        string key) =>
        values.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;

    private static void WriteJson(ZipArchive archive, string name, object value)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.SmallestSize);
        using var stream = entry.Open();
        JsonSerializer.Serialize(stream, OperationalRedactor.Redact(value), JsonOptions);
    }

    private static AuditEvent Audit(
        OperationalExport export,
        string eventType,
        string summary,
        object payload,
        DateTimeOffset now)
    {
        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = export.TenantId,
            ActorId = null,
            OccurredAt = now,
            EventType = eventType,
            TargetType = "export",
            TargetId = export.Id.ToString("D"),
            CorrelationId = export.CorrelationId,
            Classification = export.Classification,
            Summary = summary,
            PayloadJson = payloadJson,
            PayloadHash = M9OperationsService.Hash(payloadJson)
        };
    }

    private sealed record Artifact(
        string Extension,
        string ContentType,
        byte[] Content,
        int RowCount);
}

internal static class OperationalRedactor
{
    private static readonly string[] SensitiveFragments =
    [
        "token", "secret", "password", "authorization", "cookie", "connectionstring",
        "credential", "privatekey", "clientsecret", "encrypted", "refresh"
    ];

    public static object? Redact(object? value)
    {
        var node = value switch
        {
            null => null,
            JsonNode jsonNode => jsonNode.DeepClone(),
            _ => JsonSerializer.SerializeToNode(value)
        };
        return RedactNode(node);
    }

    private static JsonNode? RedactNode(JsonNode? node)
    {
        if (node is JsonObject jsonObject)
        {
            foreach (var key in jsonObject.Select(item => item.Key).ToArray())
            {
                if (IsSensitive(key))
                {
                    jsonObject[key] = JsonValue.Create("[REDACTED]");
                    continue;
                }

                var current = jsonObject[key];
                var redacted = RedactNode(current);
                if (!ReferenceEquals(current, redacted))
                {
                    jsonObject[key] = redacted;
                }
            }
        }
        else if (node is JsonArray jsonArray)
        {
            for (var index = 0; index < jsonArray.Count; index++)
            {
                var current = jsonArray[index];
                var redacted = RedactNode(current);
                if (!ReferenceEquals(current, redacted))
                {
                    jsonArray[index] = redacted;
                }
            }
        }
        else if (node is JsonValue jsonValue
                 && jsonValue.TryGetValue<string>(out var text)
                 && text.Length > 0
                 && text[0] is '=' or '+' or '-' or '@')
        {
            return JsonValue.Create($"'{text}");
        }

        return node;
    }

    private static bool IsSensitive(string key) =>
        SensitiveFragments.Any(fragment => key.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
