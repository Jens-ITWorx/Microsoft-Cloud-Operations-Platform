using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class BulkLicensingService(
    IMcopStore coreStore,
    IIdentityStore identityStore,
    ILicensingStore licensingStore,
    IBulkLicensingStore bulkStore,
    IActorContextAccessor actorAccessor,
    IClock clock,
    M4LicensingService licensingService)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ImportRetention = TimeSpan.FromDays(7);
    private const int MaximumActorRuns = 20;
    private const int MaximumTenantRuns = 100;
    private const int MaximumActorRows = 10_000;
    private const int MaximumTenantRows = 50_000;
    private static readonly IReadOnlyDictionary<string, string[]> HeaderAliases =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["user"] = ["user", "userprincipalname", "upn", "externalid"],
            ["operation"] = ["operation", "action"],
            ["skuId"] = ["skuid", "sku_id"],
            ["skuPartNumber"] = ["skupartnumber", "sku", "license"],
            ["disabledPlanIds"] = ["disabledplanids", "disabledplans"],
            ["reason"] = ["reason", "reden"]
        };

    public async Task<BulkLicenseRunDto> ImportAsync(
        BulkLicenseImportRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        EnsureImportAuthorization(actor, session);
        if (string.IsNullOrWhiteSpace(request.SourceName) || request.SourceName.Trim().Length > 128)
        {
            throw Problem(400, "bulk.sourceNameInvalid", "Bestandsnaam ongeldig", "Gebruik een veilige naam van maximaal 128 tekens.");
        }

        var csv = request.CsvText ?? string.Empty;
        var utf8 = Encoding.UTF8.GetBytes(csv);
        if (utf8.Length is 0 or > 1_048_576 || csv.Contains('\0'))
        {
            throw Problem(400, "bulk.fileInvalid", "CSV ongeldig", "Gebruik UTF-8 CSV van maximaal 1 MiB zonder NUL-bytes.");
        }

        var table = CsvSafetyParser.Parse(csv, 1_000, 20, 1_024);
        var mapping = InferMapping(table.Headers);
        var now = clock.UtcNow;
        var run = new BulkLicenseRun
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActorId = actor.PlatformUserId,
            Status = HasRequiredMapping(mapping) ? "mapped" : "uploaded",
            SourceName = Path.GetFileName(request.SourceName.Trim()),
            SourceHash = HashBytes(utf8),
            MappingJson = Serialize(mapping),
            OptionsJson = "{}",
            CountsJson = Serialize(new { imported = table.Rows.Count }),
            NextRowNumber = 0,
            CanarySize = 1,
            ChunkSize = 25,
            StopFailureThreshold = 5,
            CreatedAt = now,
            UpdatedAt = now,
            CorrelationId = correlationId
        };
        var rows = table.Rows.Select((values, index) => new BulkLicenseRow
        {
            Id = DeterministicGuid.Create($"mcop:bulk-license-row:{run.Id:D}:{index + 2}"),
            TenantId = session.Tenant.Id,
            BulkRunId = run.Id,
            RowNumber = index + 2,
            InputJson = Serialize(table.Headers.Zip(values).ToDictionary(
                item => item.First,
                item => item.Second,
                StringComparer.Ordinal)),
            Operation = "unknown",
            DisabledPlanIdsJson = "[]",
            Included = false,
            CurrentStateJson = "{}",
            ProposedStateJson = "{}",
            ImpactJson = "{}",
            WarningsJson = "[]",
            BlockersJson = "[]",
            Fingerprint = string.Empty,
            Status = "imported",
            UpdatedAt = now
        }).ToArray();
        await bulkStore.AddBulkRunAsync(
            run,
            rows,
            CreateAudit(
                run,
                "BulkLicenseImported",
                "Bulklicentie-CSV veilig geparseerd; het bronbestand is niet opgeslagen.",
                new
                {
                    runId = run.Id,
                    run.SourceName,
                    run.SourceHash,
                    rows = rows.Length,
                    columns = table.Headers.Count,
                    inferredMapping = mapping.Keys
                }),
            new BulkImportLimits(
                now,
                now.Subtract(ImportRetention),
                MaximumActorRuns,
                MaximumTenantRuns,
                MaximumActorRows,
                MaximumTenantRows),
            cancellationToken);
        return Map(run, rows);
    }

    public async Task<BulkLicenseRunDto> SetMappingAsync(
        Guid runId,
        BulkLicenseMappingRequestDto request,
        CancellationToken cancellationToken)
    {
        var data = await RequiredAsync(runId, cancellationToken);
        EnsureOwner(data.Run);
        if (data.Run.Status is "running" or "completed" or "partiallySucceeded" or "cancelled")
        {
            throw Problem(409, "bulk.mappingLocked", "Mapping vergrendeld", "Een uitvoerende of afgeronde bulk-run kan niet worden heringedeeld.");
        }

        var headers = DeserializeStringDictionary(data.Rows.FirstOrDefault()?.InputJson ?? "{}").Keys
            .ToHashSet(StringComparer.Ordinal);
        var mapping = request.Columns.ToDictionary(
            item => item.Key,
            item => item.Value,
            StringComparer.Ordinal);
        if (mapping.Keys.Any(item => !HeaderAliases.ContainsKey(item))
            || mapping.Values.Any(item => !headers.Contains(item))
            || !HasRequiredMapping(mapping))
        {
            throw Problem(
                400,
                "bulk.mappingInvalid",
                "Kolommapping ongeldig",
                "Map user, operation, reason en skuId of skuPartNumber op bestaande bronkolommen.");
        }

        data.Run.MappingJson = Serialize(mapping);
        data.Run.Status = "mapped";
        data.Run.PreviewFingerprint = null;
        data.Run.UpdatedAt = clock.UtcNow;
        ResetRows(data.Rows, clock.UtcNow);
        await bulkStore.SaveBulkRunAsync(
            data.Run,
            data.Rows,
            CreateAudit(
                data.Run,
                "BulkLicenseMappingUpdated",
                "Bulklicentiekolommen expliciet gemapt.",
                new { runId = data.Run.Id, mappedFields = mapping.Keys }),
            cancellationToken);
        return Map(data.Run, data.Rows);
    }

    public async Task<BulkLicenseRunDto> PreviewAsync(
        Guid runId,
        BulkLicensePreviewRequestDto request,
        CancellationToken cancellationToken)
    {
        var data = await RequiredAsync(runId, cancellationToken);
        EnsureOwner(data.Run);
        if (data.Run.Status is not ("mapped" or "previewed"))
        {
            throw Problem(409, "bulk.previewStateInvalid", "Preview niet mogelijk", "Rond eerst import en mapping af.");
        }

        var canary = Math.Clamp(request.CanarySize, 1, 25);
        var chunk = Math.Clamp(request.ChunkSize, 1, 100);
        var threshold = Math.Clamp(request.StopFailureThreshold, 1, 100);
        var mapping = DeserializeStringDictionary(data.Run.MappingJson);
        var session = await coreStore.GetSessionAsync(actorAccessor.Current.PlatformUserId, cancellationToken);
        var inventory = await licensingStore.GetLicenseInventoryAsync(
            session.Tenant.Id,
            null,
            cancellationToken);
        if (inventory.Skus.Count == 0)
        {
            throw Problem(409, "bulk.licenseInventoryMissing", "Licentie-inventory ontbreekt", "Voer eerst een full licenses-sync uit.");
        }

        var capacityUsed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in data.Rows.OrderBy(item => item.RowNumber))
        {
            ResetRow(row, clock.UtcNow);
            var input = DeserializeStringDictionary(row.InputJson);
            var blockers = new List<string>();
            var warnings = new List<string>();
            var userReference = Mapped(input, mapping, "user");
            var operation = NormalizeOperation(Mapped(input, mapping, "operation"));
            row.Operation = operation ?? "unknown";
            if (operation is null)
            {
                blockers.Add("operationInvalid");
            }

            var target = await ResolveUserAsync(session.Tenant.Id, userReference, cancellationToken);
            if (target is null)
            {
                blockers.Add("userNotResolved");
            }
            else
            {
                row.TargetObjectId = target.Id;
            }

            var skuReference = Mapped(input, mapping, "skuId");
            var partReference = Mapped(input, mapping, "skuPartNumber");
            var sku = inventory.Skus.SingleOrDefault(item =>
                (!string.IsNullOrWhiteSpace(skuReference)
                    && string.Equals(item.ExternalSkuId, skuReference, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(partReference)
                    && string.Equals(item.SkuPartNumber, partReference, StringComparison.OrdinalIgnoreCase)));
            if (sku is null)
            {
                blockers.Add("skuNotResolved");
            }
            else
            {
                row.ExternalSkuId = sku.ExternalSkuId;
            }

            var reason = Mapped(input, mapping, "reason");
            if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length is < 5 or > 500)
            {
                blockers.Add("reasonInvalid");
            }

            var disabledPlans = ParseGuidList(Mapped(input, mapping, "disabledPlanIds"), blockers);
            row.DisabledPlanIdsJson = Serialize(disabledPlans);
            if (blockers.Count == 0 && target is not null && sku is not null && operation is not null)
            {
                var actionCode = operation == "assign"
                    ? McopConstants.AssignLicenseActionCode
                    : McopConstants.RemoveLicenseActionCode;
                var parameters = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["reason"] = JsonSerializer.SerializeToElement(reason!.Trim(), JsonOptions),
                    ["skuId"] = JsonSerializer.SerializeToElement(sku.ExternalSkuId, JsonOptions)
                };
                if (operation == "assign")
                {
                    parameters["disabledPlanIds"] = JsonSerializer.SerializeToElement(disabledPlans, JsonOptions);
                }

                var protection = await coreStore.GetProtectionLevelAsync(
                    session.Tenant.Id,
                    target.Id,
                    actionCode,
                    cancellationToken);
                var protectedObject = ProtectedObjectPolicy.Evaluate(protection, bulk: true);
                warnings.AddRange(protectedObject.Warnings);
                if (protectedObject.Blocked)
                {
                    blockers.Add("protected.bulk");
                }
                else
                {
                    try
                    {
                        var preview = await licensingService.PreviewAsync(
                            new ActionPreviewRequest(actionCode, 1, [target.Id], parameters),
                            data.Run.CorrelationId,
                            cancellationToken);
                        row.ActionPreviewId = preview.Id;
                        row.Fingerprint = preview.Fingerprint;
                        row.CurrentStateJson = Serialize(preview.CurrentState);
                        row.ProposedStateJson = Serialize(preview.ProposedState);
                        row.ImpactJson = Serialize(preview.Impact);
                        warnings.AddRange(ReadStringList(preview.Guardrails, "warnings"));
                        if (preview.Status == "blocked")
                        {
                            blockers.Add(ReadValue(preview.Guardrails, "blockCode") ?? "guardrailBlocked");
                        }
                        else if (operation == "assign" && !ReadBool(preview.Impact, "noOp"))
                        {
                            var used = capacityUsed.GetValueOrDefault(sku.ExternalSkuId);
                            var available = Math.Max(0, sku.EnabledUnits - sku.ConsumedUnits);
                            if (used >= available)
                            {
                                blockers.Add("bulkCapacityExceeded");
                            }
                            else
                            {
                                capacityUsed[sku.ExternalSkuId] = used + 1;
                            }
                        }
                    }
                    catch (McopProblemException exception)
                    {
                        blockers.Add(exception.Code);
                    }
                }
            }

            row.WarningsJson = Serialize(warnings.Distinct(StringComparer.Ordinal).ToArray());
            row.BlockersJson = Serialize(blockers.Distinct(StringComparer.Ordinal).ToArray());
            row.Included = blockers.Count == 0;
            row.Status = blockers.Count == 0
                ? ReadBoolJson(row.ImpactJson, "noOp") ? "noOp" : "validated"
                : "blocked";
            row.UpdatedAt = clock.UtcNow;
        }

        data.Run.CanarySize = canary;
        data.Run.ChunkSize = chunk;
        data.Run.StopFailureThreshold = threshold;
        data.Run.OptionsJson = Serialize(new { canarySize = canary, chunkSize = chunk, stopFailureThreshold = threshold });
        data.Run.PreviewFingerprint = AggregateFingerprint(data.Rows, canary, chunk, threshold);
        data.Run.Status = "previewed";
        data.Run.NextRowNumber = 0;
        data.Run.CountsJson = Serialize(Counts(data.Rows));
        data.Run.UpdatedAt = clock.UtcNow;
        await bulkStore.SaveBulkRunAsync(
            data.Run,
            data.Rows,
            CreateAudit(
                data.Run,
                "BulkLicensePreviewed",
                "Bulklicentie-targetset, capaciteit, guardrails en individuele previews zijn bevroren.",
                new
                {
                    runId = data.Run.Id,
                    data.Run.PreviewFingerprint,
                    counts = Counts(data.Rows),
                    canary,
                    chunk,
                    threshold
                }),
            cancellationToken);
        return Map(data.Run, data.Rows);
    }

    public async Task<BulkLicenseRunDto> ExecuteAsync(
        Guid runId,
        BulkLicenseExecuteRequestDto request,
        CancellationToken cancellationToken)
    {
        var data = await RequiredAsync(runId, cancellationToken);
        EnsureOwner(data.Run);
        if (data.Run.Status != "previewed")
        {
            throw Problem(409, "bulk.executeStateInvalid", "Bulk-run niet uitvoerbaar", "Maak eerst een actuele preview.");
        }

        if (!request.Confirmed
            || data.Run.PreviewFingerprint is null
            || !FixedEquals(data.Run.PreviewFingerprint, request.Fingerprint))
        {
            throw Problem(409, "bulk.confirmationInvalid", "Bulkbevestiging ongeldig", "Bevestig de ongewijzigde bulkpreview.");
        }

        var included = data.Rows.Count(item => item.Included && item.Status != "noOp");
        if (data.Rows.Any(item => item.Included && item.Operation == "remove")
            && !string.Equals(request.ConfirmationText, $"EXECUTE {included}", StringComparison.Ordinal))
        {
            throw Problem(
                400,
                "bulk.strongConfirmationMismatch",
                "Sterke bulkbevestiging ongeldig",
                $"Typ exact EXECUTE {included}.");
        }

        data.Run.ExecutionRequestedAt = clock.UtcNow;
        data.Run.Status = "running";
        data.Run.UpdatedAt = clock.UtcNow;
        await QueueBatchAsync(data, data.Run.CanarySize, cancellationToken);
        await bulkStore.SaveBulkRunAsync(
            data.Run,
            data.Rows,
            CreateAudit(
                data.Run,
                "BulkLicenseExecutionStarted",
                "De bevroren canary is via individuele actionjobs gestart.",
                new { runId = data.Run.Id, batch = "canary", data.Run.CanarySize }),
            cancellationToken);
        return Map(data.Run, data.Rows);
    }

    public async Task<BulkLicenseRunDto> GetAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        var data = await RequiredAsync(runId, cancellationToken);
        EnsureOwner(data.Run);
        await ReconcileAsync(data, cancellationToken);
        return Map(data.Run, data.Rows);
    }

    public async Task<BulkLicenseRunDto> PauseAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        var data = await RequiredAsync(runId, cancellationToken);
        EnsureOwner(data.Run);
        await ReconcileAsync(data, cancellationToken);
        if (data.Run.Status is "completed" or "partiallySucceeded" or "cancelled")
        {
            return Map(data.Run, data.Rows);
        }

        data.Run.Status = "paused";
        data.Run.UpdatedAt = clock.UtcNow;
        await bulkStore.SaveBulkRunAsync(
            data.Run,
            data.Rows,
            CreateAudit(data.Run, "BulkLicensePaused", "Nieuwe bulkchunks zijn gepauzeerd.", new { runId = data.Run.Id }),
            cancellationToken);
        return Map(data.Run, data.Rows);
    }

    public async Task<BulkLicenseRunDto> ResumeAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        var data = await RequiredAsync(runId, cancellationToken);
        EnsureOwner(data.Run);
        await ReconcileAsync(data, cancellationToken);
        if (data.Rows.Any(item => item.Status is "queued" or "running"))
        {
            throw Problem(409, "bulk.chunkStillRunning", "Chunk nog actief", "Wacht tot de huidige chunk terminal is.");
        }

        if (data.Run.Status is "completed" or "partiallySucceeded" or "cancelled")
        {
            return Map(data.Run, data.Rows);
        }

        data.Run.Status = "running";
        data.Run.UpdatedAt = clock.UtcNow;
        await QueueBatchAsync(data, data.Run.ChunkSize, cancellationToken);
        await bulkStore.SaveBulkRunAsync(
            data.Run,
            data.Rows,
            CreateAudit(data.Run, "BulkLicenseResumed", "De volgende begrensde bulkchunk is gestart.", new { runId = data.Run.Id, data.Run.ChunkSize }),
            cancellationToken);
        return Map(data.Run, data.Rows);
    }

    public async Task<BulkLicenseRunDto> CancelAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        var data = await RequiredAsync(runId, cancellationToken);
        EnsureOwner(data.Run);
        data.Run.CancellationRequestedAt = clock.UtcNow;
        foreach (var row in data.Rows.Where(item => item.ActionRunId is null && item.Included))
        {
            row.Status = "cancelled";
            row.Included = false;
            row.ResultCode = "bulkCancelled";
            row.ResultMessage = "Niet gestart omdat de bulk-run is geannuleerd.";
            row.UpdatedAt = clock.UtcNow;
        }

        data.Run.Status = "cancelled";
        data.Run.CompletedAt = clock.UtcNow;
        data.Run.UpdatedAt = clock.UtcNow;
        data.Run.CountsJson = Serialize(Counts(data.Rows));
        await bulkStore.SaveBulkRunAsync(
            data.Run,
            data.Rows,
            CreateAudit(
                data.Run,
                "BulkLicenseCancelled",
                "Niet-gestarte rijen zijn geannuleerd; reeds gestarte actionjobs behouden hun eigen audittrail.",
                new { runId = data.Run.Id }),
            cancellationToken);
        return Map(data.Run, data.Rows);
    }

    public async Task<byte[]> ExportAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        var data = await RequiredAsync(runId, cancellationToken);
        EnsureOwner(data.Run);
        await ReconcileAsync(data, cancellationToken);
        var mapping = DeserializeStringDictionary(data.Run.MappingJson);
        var builder = new StringBuilder();
        builder.AppendLine("rowNumber,sourceUser,operation,targetObjectId,skuId,included,status,resultCode,resultMessage,blockers,warnings");
        foreach (var row in data.Rows.OrderBy(item => item.RowNumber))
        {
            var input = DeserializeStringDictionary(row.InputJson);
            var values = new[]
            {
                row.RowNumber.ToString(),
                Mapped(input, mapping, "user") ?? string.Empty,
                row.Operation,
                row.TargetObjectId?.ToString("D") ?? string.Empty,
                row.ExternalSkuId ?? string.Empty,
                row.Included.ToString().ToLowerInvariant(),
                row.Status,
                row.ResultCode ?? string.Empty,
                row.ResultMessage ?? string.Empty,
                string.Join('|', DeserializeStrings(row.BlockersJson)),
                string.Join('|', DeserializeStrings(row.WarningsJson))
            };
            builder.AppendLine(string.Join(',', values.Select(CsvCell)));
        }

        await bulkStore.SaveBulkRunAsync(
            data.Run,
            data.Rows,
            CreateAudit(
                data.Run,
                "BulkLicenseExported",
                "Gecontroleerde bulklicentieresultaten zijn als formuleveilige CSV geëxporteerd.",
                new
                {
                    runId = data.Run.Id,
                    rows = data.Rows.Count,
                    formulaNeutralization = true,
                    originalFileIncluded = false
                }),
            cancellationToken);
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes(builder.ToString());
    }

    private async Task QueueBatchAsync(
        BulkLicenseData data,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var rows = data.Rows
            .Where(item => item.Included
                && item.ActionRunId is null
                && item.Status is "validated" or "noOp")
            .OrderBy(item => item.RowNumber)
            .Take(batchSize)
            .ToArray();
        foreach (var row in rows)
        {
            if (row.Status == "noOp")
            {
                row.Status = "skipped";
                row.ResultCode = "noOp";
                row.ResultMessage = "De gewenste directe assignmentstate bestond al.";
                row.UpdatedAt = clock.UtcNow;
                continue;
            }

            try
            {
                var input = DeserializeStringDictionary(row.InputJson);
                var mapping = DeserializeStringDictionary(data.Run.MappingJson);
                var reason = Mapped(input, mapping, "reason") ?? "Goedgekeurde bulklicentie-uitvoering";
                var parameters = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["reason"] = JsonSerializer.SerializeToElement(reason, JsonOptions),
                    ["skuId"] = JsonSerializer.SerializeToElement(row.ExternalSkuId, JsonOptions)
                };
                if (row.Operation == "assign")
                {
                    parameters["disabledPlanIds"] = JsonSerializer.SerializeToElement(
                        DeserializeStrings(row.DisabledPlanIdsJson),
                        JsonOptions);
                }

                var refreshedPreview = await licensingService.PreviewAsync(
                    new ActionPreviewRequest(
                        row.Operation == "assign"
                            ? McopConstants.AssignLicenseActionCode
                            : McopConstants.RemoveLicenseActionCode,
                        1,
                        [row.TargetObjectId!.Value],
                        parameters),
                    data.Run.CorrelationId,
                    cancellationToken);
                row.ActionPreviewId = refreshedPreview.Id;
                row.Fingerprint = refreshedPreview.Fingerprint;
                row.CurrentStateJson = Serialize(refreshedPreview.CurrentState);
                row.ProposedStateJson = Serialize(refreshedPreview.ProposedState);
                row.ImpactJson = Serialize(refreshedPreview.Impact);
                if (refreshedPreview.Status != "ready")
                {
                    row.Status = "failed";
                    row.ResultCode = ReadValue(refreshedPreview.Guardrails, "blockCode")
                        ?? "guardrailBlocked";
                    row.ResultMessage = ReadValue(refreshedPreview.Guardrails, "blockReason")
                        ?? "De live bulkguardrail blokkeerde deze rij.";
                    row.Attempts++;
                    row.UpdatedAt = clock.UtcNow;
                    continue;
                }

                if (ReadBool(refreshedPreview.Impact, "noOp"))
                {
                    row.Status = "skipped";
                    row.ResultCode = "noOp";
                    row.ResultMessage = "De gewenste directe assignmentstate bestond al.";
                    row.Attempts++;
                    row.UpdatedAt = clock.UtcNow;
                    continue;
                }

                var target = await coreStore.GetObjectAsync(
                    data.Run.TenantId,
                    row.TargetObjectId!.Value,
                    cancellationToken);
                var run = await licensingService.ExecuteAsync(
                    new ActionRunCreate(
                        row.ActionPreviewId!.Value,
                        row.Fingerprint,
                        new Dictionary<string, JsonElement>
                        {
                            ["confirmed"] = JsonSerializer.SerializeToElement(true),
                            ["confirmationText"] = JsonSerializer.SerializeToElement(
                                row.Operation == "remove" ? target?.DisplayName : null)
                        }),
                    $"bulk-{data.Run.Id:N}-{row.RowNumber:D4}",
                    cancellationToken);
                row.ActionRunId = run.Id;
                row.Status = "queued";
                row.ResultCode = null;
                row.ResultMessage = null;
            }
            catch (McopProblemException exception)
            {
                row.Status = "failed";
                row.ResultCode = exception.Code;
                row.ResultMessage = exception.Detail;
            }

            row.Attempts++;
            row.UpdatedAt = clock.UtcNow;
        }

        data.Run.NextRowNumber = rows.Length == 0
            ? data.Run.NextRowNumber
            : rows.Max(item => item.RowNumber);
        data.Run.CountsJson = Serialize(Counts(data.Rows));
    }

    private async Task ReconcileAsync(
        BulkLicenseData data,
        CancellationToken cancellationToken)
    {
        var changed = false;
        foreach (var row in data.Rows.Where(item =>
            item.ActionRunId.HasValue && item.Status is "queued" or "running"))
        {
            var action = await coreStore.GetActionRunAsync(
                data.Run.TenantId,
                row.ActionRunId!.Value,
                cancellationToken);
            if (action is null)
            {
                continue;
            }

            if (action.Status is "queued" or "running")
            {
                if (row.Status != action.Status)
                {
                    row.Status = action.Status;
                    changed = true;
                }

                continue;
            }

            row.Status = action.Status == "failed" ? "failed" : "succeeded";
            row.ResultCode = action.Status;
            row.ResultMessage = ReadActionMessage(action.TargetResultsJson);
            row.UpdatedAt = clock.UtcNow;
            changed = true;
        }

        var active = data.Rows.Any(item => item.Status is "queued" or "running");
        var remaining = data.Rows.Any(item =>
            item.Included && item.ActionRunId is null && item.Status is "validated" or "noOp");
        var failures = data.Rows.Count(item => item.Status == "failed");
        if (!active && data.Run.Status is ("running" or "awaitingResume"))
        {
            if (failures >= data.Run.StopFailureThreshold && remaining)
            {
                data.Run.Status = "pausedThreshold";
            }
            else if (remaining)
            {
                data.Run.Status = "awaitingResume";
            }
            else
            {
                data.Run.Status = failures > 0 ? "partiallySucceeded" : "completed";
                data.Run.CompletedAt ??= clock.UtcNow;
            }

            changed = true;
        }

        if (changed)
        {
            data.Run.CountsJson = Serialize(Counts(data.Rows));
            data.Run.UpdatedAt = clock.UtcNow;
            await bulkStore.SaveBulkRunAsync(data.Run, data.Rows, null, cancellationToken);
        }
    }

    private async Task<BulkLicenseData> RequiredAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        var session = await coreStore.GetSessionAsync(
            actorAccessor.Current.PlatformUserId,
            cancellationToken);
        return await bulkStore.GetBulkRunAsync(session.Tenant.Id, runId, cancellationToken)
            ?? throw Problem(404, "bulk.runNotFound", "Bulk-run niet gevonden", "De run bestaat niet in de actieve tenant.");
    }

    private void EnsureOwner(BulkLicenseRun run)
    {
        if (run.ActorId != actorAccessor.Current.PlatformUserId)
        {
            throw Problem(403, "bulk.actorMismatch", "Bulk-run niet van deze actor", "Maak zelf een nieuwe bulk-run.");
        }
    }

    private async Task<ManagedObject?> ResolveUserAsync(
        Guid tenantId,
        string? value,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var page = await identityStore.ListIdentityObjectsAsync(
            tenantId,
            "identity.user",
            value.Trim(),
            null,
            null,
            null,
            "displayName",
            0,
            10,
            cancellationToken);
        var exact = page.Items.Where(item =>
            string.Equals(item.ExternalId, value, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.CanonicalName, value, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.DisplayName, value, StringComparison.OrdinalIgnoreCase)).ToArray();
        return exact.Length == 1 ? exact[0] : null;
    }

    private static IReadOnlyDictionary<string, string> InferMapping(IReadOnlyList<string> headers)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var definition in HeaderAliases)
        {
            var match = headers.FirstOrDefault(header =>
                definition.Value.Contains(
                    header.Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant(),
                    StringComparer.Ordinal));
            if (match is not null)
            {
                result[definition.Key] = match;
            }
        }

        return result;
    }

    private static bool HasRequiredMapping(IReadOnlyDictionary<string, string> mapping) =>
        mapping.ContainsKey("user")
        && mapping.ContainsKey("operation")
        && mapping.ContainsKey("reason")
        && (mapping.ContainsKey("skuId") || mapping.ContainsKey("skuPartNumber"));

    private static string? Mapped(
        IReadOnlyDictionary<string, string> input,
        IReadOnlyDictionary<string, string> mapping,
        string name) =>
        mapping.TryGetValue(name, out var header)
        && input.TryGetValue(header, out var value)
            ? value.Trim()
            : null;

    private static string? NormalizeOperation(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "assign" or "add" or "toewijzen" => "assign",
        "remove" or "delete" or "verwijderen" => "remove",
        _ => null
    };

    private static IReadOnlyList<string> ParseGuidList(string? value, ICollection<string> blockers)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var result = new List<string>();
        foreach (var item in value.Split([';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Guid.TryParse(item, out var parsed))
            {
                blockers.Add("disabledPlanIdInvalid");
            }
            else
            {
                result.Add(parsed.ToString("D"));
            }
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyDictionary<string, int> Counts(IReadOnlyList<BulkLicenseRow> rows) =>
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["total"] = rows.Count,
            ["included"] = rows.Count(item => item.Included),
            ["blocked"] = rows.Count(item => item.Status == "blocked"),
            ["noOp"] = rows.Count(item => item.Status is "noOp" or "skipped"),
            ["queued"] = rows.Count(item => item.Status == "queued"),
            ["running"] = rows.Count(item => item.Status == "running"),
            ["succeeded"] = rows.Count(item => item.Status == "succeeded"),
            ["failed"] = rows.Count(item => item.Status == "failed"),
            ["cancelled"] = rows.Count(item => item.Status == "cancelled")
        };

    private static string AggregateFingerprint(
        IReadOnlyList<BulkLicenseRow> rows,
        int canary,
        int chunk,
        int threshold) =>
        Hash(Serialize(new
        {
            canary,
            chunk,
            threshold,
            rows = rows.OrderBy(item => item.RowNumber).Select(item => new
            {
                item.RowNumber,
                item.TargetObjectId,
                item.ExternalSkuId,
                item.Operation,
                item.Included,
                item.Status,
                item.Fingerprint,
                item.BlockersJson
            })
        }));

    private static void ResetRows(IReadOnlyList<BulkLicenseRow> rows, DateTimeOffset now)
    {
        foreach (var row in rows)
        {
            ResetRow(row, now);
        }
    }

    private static void ResetRow(BulkLicenseRow row, DateTimeOffset now)
    {
        row.Operation = "unknown";
        row.ExternalSkuId = null;
        row.DisabledPlanIdsJson = "[]";
        row.TargetObjectId = null;
        row.Included = false;
        row.CurrentStateJson = "{}";
        row.ProposedStateJson = "{}";
        row.ImpactJson = "{}";
        row.WarningsJson = "[]";
        row.BlockersJson = "[]";
        row.Fingerprint = string.Empty;
        row.Status = "imported";
        row.ActionPreviewId = null;
        row.ActionRunId = null;
        row.ResultCode = null;
        row.ResultMessage = null;
        row.Attempts = 0;
        row.UpdatedAt = now;
    }

    private static BulkLicenseRunDto Map(
        BulkLicenseRun run,
        IReadOnlyList<BulkLicenseRow> rows) =>
        new(
            run.Id,
            run.Status,
            run.SourceName,
            run.SourceHash,
            DeserializeStringDictionary(run.MappingJson),
            DeserializeIntDictionary(run.CountsJson),
            run.PreviewFingerprint,
            run.CanarySize,
            run.ChunkSize,
            run.StopFailureThreshold,
            rows.OrderBy(item => item.RowNumber).Select(item => new BulkLicenseRowDto(
                item.RowNumber,
                item.Operation,
                item.TargetObjectId,
                item.ExternalSkuId,
                item.Included,
                item.Status,
                DeserializeObjectDictionary(item.CurrentStateJson),
                DeserializeObjectDictionary(item.ProposedStateJson),
                DeserializeObjectDictionary(item.ImpactJson),
                DeserializeStrings(item.WarningsJson),
                DeserializeStrings(item.BlockersJson),
                item.ActionPreviewId,
                item.ActionRunId,
                item.ResultCode,
                item.ResultMessage)).ToArray(),
            run.CreatedAt,
            run.UpdatedAt,
            run.CompletedAt,
            run.CorrelationId);

    private static string CsvCell(string value)
    {
        var safe = SpreadsheetCellSafety.NeutralizeFormula(value);
        return safe.Contains('"') || safe.Contains(',') || safe.Contains('\n') || safe.Contains('\r')
            ? $"\"{safe.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : safe;
    }

    private static void EnsureImportAuthorization(ActorContext actor, SessionData session)
    {
        if (!actor.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "authorization.cloudAdministratorRequired",
                "Cloud Administrator vereist",
                "Bulklicentie-import vereist de expliciete Cloud Administrator-platformrol.");
        }

        if (!session.Capabilities.Any(item =>
                item.Code == McopConstants.LicenseAssignCapability
                && item.Availability is "available" or "readOnly"))
        {
            throw Problem(
                403,
                "capability.licenseWriteUnavailable",
                "Licentiewritecapability ontbreekt",
                "Bulklicentie-import vereist een geëvalueerde license.assign-capability voor deze actor en tenant.");
        }
    }

    private static string? ReadActionMessage(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<TargetResultDto[]>(json, JsonOptions)?.FirstOrDefault()?.Message;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> ReadStringList(
        IReadOnlyDictionary<string, object?> values,
        string name) =>
        values.TryGetValue(name, out var value) && value is JsonElement { ValueKind: JsonValueKind.Array } element
            ? element.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray()
            : value is IEnumerable<object?> objects
                ? objects.Select(item => item?.ToString() ?? string.Empty).ToArray()
                : [];

    private static bool ReadBool(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value)
        && (value is bool boolean
            ? boolean
            : value is JsonElement { ValueKind: JsonValueKind.True });

    private static string? ReadValue(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value) ? value?.ToString() : null;

    private static bool ReadBoolJson(string json, string name)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.True;
    }

    private static IReadOnlyDictionary<string, string> DeserializeStringDictionary(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions)
        ?? new Dictionary<string, string>();

    private static IReadOnlyDictionary<string, int> DeserializeIntDictionary(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, int>>(json, JsonOptions)
        ?? new Dictionary<string, int>();

    private static IReadOnlyDictionary<string, object?> DeserializeObjectDictionary(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, JsonOptions)?
            .ToDictionary(item => item.Key, item => (object?)item.Value.Clone(), StringComparer.Ordinal)
        ?? new Dictionary<string, object?>();

    private static IReadOnlyList<string> DeserializeStrings(string json) =>
        JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];

    private static AuditEvent CreateAudit(
        BulkLicenseRun run,
        string eventType,
        string summary,
        object payload)
    {
        var json = Serialize(payload);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = run.TenantId,
            ActorId = run.ActorId,
            OccurredAt = DateTimeOffset.UtcNow,
            EventType = eventType,
            TargetType = "operations.bulkLicenseRun",
            TargetId = run.Id.ToString("D"),
            CorrelationId = run.CorrelationId,
            Classification = "internal",
            Summary = summary,
            PayloadJson = json,
            PayloadHash = Hash(json)
        };
    }

    private static bool FixedEquals(string left, string right) =>
        left.Length == right.Length
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(left),
            Encoding.UTF8.GetBytes(right));

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string Hash(string value) => HashBytes(Encoding.UTF8.GetBytes(value));

    private static string HashBytes(ReadOnlySpan<byte> value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private static McopProblemException Problem(int status, string code, string title, string detail) =>
        new(status, code, title, detail);
}

internal static class CsvSafetyParser
{
    public static CsvTable Parse(string text, int maxRows, int maxColumns, int maxFieldLength)
    {
        var rows = new List<IReadOnlyList<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var index = 0; index <= text.Length; index++)
        {
            var character = index < text.Length ? text[index] : '\n';
            if (quoted)
            {
                if (character == '"')
                {
                    if (index + 1 < text.Length && text[index + 1] == '"')
                    {
                        field.Append('"');
                        index++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(character);
                }
            }
            else if (character == '"' && field.Length == 0)
            {
                quoted = true;
            }
            else if (character == ',')
            {
                AddField(row, field, maxFieldLength);
            }
            else if (character is '\r' or '\n')
            {
                if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                {
                    index++;
                }

                AddField(row, field, maxFieldLength);
                if (row.Any(value => value.Length > 0))
                {
                    if (row.Count > maxColumns)
                    {
                        throw Problem("bulk.columnLimit", $"CSV bevat meer dan {maxColumns} kolommen.");
                    }

                    rows.Add(row.ToArray());
                    if (rows.Count > maxRows + 1)
                    {
                        throw Problem("bulk.rowLimit", $"CSV bevat meer dan {maxRows} datarijen.");
                    }
                }

                row = [];
            }
            else
            {
                field.Append(character);
            }

            if (field.Length > maxFieldLength)
            {
                throw Problem("bulk.fieldLimit", $"Een CSV-veld overschrijdt {maxFieldLength} tekens.");
            }
        }

        if (quoted || rows.Count < 2)
        {
            throw Problem("bulk.csvInvalid", "CSV heeft ongesloten quotes of bevat geen datarijen.");
        }

        var headers = rows[0].Select(value => value.Trim()).ToArray();
        if (headers.Any(string.IsNullOrWhiteSpace)
            || headers.Any(value => value.Length > 64)
            || headers.Distinct(StringComparer.Ordinal).Count() != headers.Length)
        {
            throw Problem("bulk.headersInvalid", "CSV-headers moeten uniek, niet leeg en maximaal 64 tekens zijn.");
        }

        var data = rows.Skip(1).Select(values =>
        {
            if (values.Count != headers.Length)
            {
                throw Problem("bulk.columnsInconsistent", "Elke CSV-rij moet exact evenveel kolommen hebben als de header.");
            }

            return values;
        }).ToArray();
        return new CsvTable(headers, data);
    }

    private static void AddField(
        ICollection<string> row,
        StringBuilder field,
        int maxFieldLength)
    {
        if (field.Length > maxFieldLength)
        {
            throw Problem("bulk.fieldLimit", $"Een CSV-veld overschrijdt {maxFieldLength} tekens.");
        }

        row.Add(field.ToString());
        field.Clear();
    }

    private static McopProblemException Problem(string code, string detail) =>
        new(400, code, "CSV ongeldig", detail);
}

internal sealed record CsvTable(
    IReadOnlyList<string> Headers,
    IReadOnlyList<IReadOnlyList<string>> Rows);
