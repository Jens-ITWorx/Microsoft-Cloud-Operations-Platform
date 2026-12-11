using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class M4LicensingService(
    IMcopStore coreStore,
    IIdentityStore identityStore,
    ILicensingStore licensingStore,
    IProviderFoundationStore providerStore,
    IProviderRegistry registry,
    IActorContextAccessor actorAccessor,
    IWriteReadinessService writeReadiness,
    IClock clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, LicenseActionDefinition> Definitions =
        new Dictionary<string, LicenseActionDefinition>(StringComparer.Ordinal)
        {
            [McopConstants.AssignLicenseActionCode] = new(
                McopConstants.AssignLicenseActionCode,
                "Directe licentie toewijzen",
                "medium",
                "full",
                "standard"),
            [McopConstants.RemoveLicenseActionCode] = new(
                McopConstants.RemoveLicenseActionCode,
                "Directe licentie verwijderen",
                "high",
                "conditional",
                "strong")
        };

    public async Task<LicenseInventoryDto> GetInventoryAsync(CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        var readCapability = session.Capabilities.SingleOrDefault(
            item => item.Code == McopConstants.LicenseReadCapability);
        if (readCapability?.Availability is not ("available" or "readOnly"))
        {
            throw Problem(
                403,
                "capability.unavailable",
                "Licentie-inventory niet beschikbaar",
                readCapability?.Explanation ?? "LicenseAssignment.Read.All ontbreekt.");
        }

        var data = await licensingStore.GetLicenseInventoryAsync(
            session.Tenant.Id,
            null,
            cancellationToken);
        var skuMap = data.Skus.ToDictionary(item => item.ExternalSkuId, StringComparer.OrdinalIgnoreCase);
        var writeCapability = session.Capabilities.SingleOrDefault(
            item => item.Code == McopConstants.LicenseAssignCapability);
        return new LicenseInventoryDto(
            data.Skus.Select(MapSku).ToArray(),
            data.Assignments.Select(item => MapAssignment(item, skuMap)).ToArray(),
            MapFreshness(data.CollectedAt, data.FreshUntil),
            MapCapability(readCapability),
            MapCapability(writeCapability),
            data.Skus.Count == 0
                ? ["Start een full licentie-inventoryrun met provider graph en scope licenses."]
                : ["Assignmentstate wordt via expliciete polling bijgewerkt omdat Graph user delta deze wijzigingen niet volgt."]);
    }

    public async Task<UserLicensingDto> GetUserLicensingAsync(
        Guid userObjectId,
        CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        var readCapability = session.Capabilities.SingleOrDefault(
            item => item.Code == McopConstants.LicenseReadCapability);
        if (readCapability?.Availability is not ("available" or "readOnly"))
        {
            throw Problem(
                403,
                "capability.unavailable",
                "Gebruikerslicenties niet beschikbaar",
                readCapability?.Explanation ?? "LicenseAssignment.Read.All ontbreekt.");
        }

        var user = await RequiredUserAsync(session.Tenant.Id, userObjectId, cancellationToken);
        var data = await licensingStore.GetLicenseInventoryAsync(
            session.Tenant.Id,
            user.Id,
            cancellationToken);
        var all = await licensingStore.GetLicenseInventoryAsync(
            session.Tenant.Id,
            null,
            cancellationToken);
        var skuMap = all.Skus.ToDictionary(item => item.ExternalSkuId, StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        if (ReadProperty(user.PropertiesJson, "usageLocation") is null)
        {
            warnings.Add("Gebruikslocatie ontbreekt; nieuwe directe toewijzingen zijn geblokkeerd.");
        }

        if (data.Assignments.Any(item => !item.IsDirect))
        {
            warnings.Add("Ten minste één assignment is groepsgeërfd en kan niet direct op de gebruiker worden verwijderd.");
        }

        if (data.Assignments.Any(item => item.AssignmentState is "Error" or "ActiveWithError"))
        {
            warnings.Add("Ten minste één assignment bevat een provisioning- of assignmentfout.");
        }

        return new UserLicensingDto(
            MapUser(user),
            data.Assignments.Select(item => MapAssignment(item, skuMap)).ToArray(),
            all.Skus.Select(MapSku).ToArray(),
            MapFreshness(data.CollectedAt, data.FreshUntil),
            Definitions.Values.Select(item => MapDefinition(item, session.Capabilities)).ToArray(),
            warnings);
    }

    public async Task<IReadOnlyList<ActionDefinitionSummaryDto>> ListActionDefinitionsAsync(
        CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        return Definitions.Values.Select(item => MapDefinition(item, session.Capabilities)).ToArray();
    }

    public async Task<ActionPreviewDto> PreviewAsync(
        ActionPreviewRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        await writeReadiness.EnsurePreviewAllowedAsync(request, cancellationToken);
        var definition = RequiredDefinition(request.ActionCode, request.ActionVersion);
        if (request.TargetIds.Count != 1)
        {
            throw Problem(400, "action.singleTargetRequired", "Eén doelobject vereist", "Een licentieactie accepteert exact één gebruiker.");
        }

        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        if (session.Tenant.Mode == "read-only")
        {
            throw Problem(403, "mode.readOnly", "Read-onlymodus actief", "Schakel naar planning of change om een preview te maken.");
        }

        var target = await RequiredUserAsync(session.Tenant.Id, request.TargetIds[0], cancellationToken);
        var parameters = NormalizeParameters(definition, request.Parameters);
        var snapshot = await RefreshAsync(session, actor, target, requireHealthy: false, cancellationToken);
        target = await RequiredUserAsync(session.Tenant.Id, target.Id, cancellationToken);
        var inventory = await licensingStore.GetLicenseInventoryAsync(
            session.Tenant.Id,
            target.Id,
            cancellationToken);
        var sku = inventory.Skus.SingleOrDefault(item =>
            string.Equals(item.ExternalSkuId, StringValue(parameters, "skuId"), StringComparison.OrdinalIgnoreCase));
        var capability = await coreStore.GetCapabilityAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            McopConstants.LicenseAssignCapability,
            cancellationToken);
        var protection = await coreStore.GetProtectionLevelAsync(
            session.Tenant.Id,
            target.Id,
            definition.Code,
            cancellationToken);
        var evaluation = Evaluate(
            definition,
            target,
            sku,
            inventory.Assignments,
            capability,
            protection,
            parameters,
            execution: false);
        var current = CurrentState(target, sku, inventory.Assignments);
        var proposed = ProposedState(definition, parameters);
        var impact = Impact(definition, sku, inventory.Assignments, parameters, evaluation.NoOp);
        var fingerprint = Fingerprint(definition, target, sku, inventory.Assignments, parameters);
        var now = clock.UtcNow;
        var confirmationLevel = EffectiveConfirmation(definition.Confirmation, protection);
        var preview = new ActionPreview
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActorId = actor.PlatformUserId,
            TargetId = target.Id,
            ActionCode = definition.Code,
            ActionVersion = McopConstants.LicenseActionVersion,
            ParametersJson = Serialize(parameters),
            TargetSnapshotJson = Serialize(new[]
            {
                new Dictionary<string, object?>
                {
                    ["id"] = target.Id,
                    ["externalId"] = target.ExternalId,
                    ["displayName"] = target.DisplayName,
                    ["objectType"] = target.ObjectType,
                    ["providerVersion"] = target.ProviderVersion,
                    ["skuId"] = sku?.ExternalSkuId,
                    ["skuPartNumber"] = sku?.SkuPartNumber,
                    ["snapshotRefreshedAt"] = snapshot.RefreshedAt
                }
            }),
            CurrentStateJson = Serialize(current),
            ProposedStateJson = Serialize(proposed),
            ImpactJson = Serialize(impact),
            GuardrailsJson = Serialize(new
            {
                blocked = evaluation.Blocked,
                blockCode = evaluation.Code,
                blockReason = evaluation.Reason,
                warnings = evaluation.Warnings,
                capacityCheckedAt = snapshot.RefreshedAt,
                assignmentSourceChecked = true
            }),
            Risk = definition.Risk,
            Reversibility = definition.Reversibility,
            ConfirmationJson = Serialize(new
            {
                level = evaluation.Blocked ? "blocked" : confirmationLevel,
                required = !evaluation.Blocked,
                buttonLabel = definition.Name,
                confirmationText = confirmationLevel == "strong" ? target.DisplayName : null
            }),
            Fingerprint = fingerprint,
            Status = evaluation.Blocked ? "blocked" : "ready",
            ProviderVersion = target.ProviderVersion,
            CorrelationId = correlationId,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(10)
        };
        await coreStore.SavePreviewAsync(
            preview,
            CreateAudit(
                session.Tenant.Id,
                actor.PlatformUserId,
                evaluation.Blocked ? "ActionPreviewBlocked" : "ActionPreviewCreated",
                target.Id,
                correlationId,
                evaluation.Blocked
                    ? $"Licentiepreview voor {definition.Code} is geblokkeerd."
                    : $"Licentiepreview voor {definition.Code} is aangemaakt.",
                new
                {
                    previewId = preview.Id,
                    actionCode = definition.Code,
                    targetId = target.Id,
                    skuId = sku?.ExternalSkuId,
                    preview.Status,
                    evaluation.Code
                }),
            cancellationToken);
        return MapPreview(preview);
    }

    public async Task<ActionRunDto> ExecuteAsync(
        ActionRunCreate request,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ValidateIdempotencyKey(idempotencyKey);
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var preview = await identityStore.GetActionPreviewAsync(
            session.Tenant.Id,
            request.PreviewId,
            cancellationToken)
            ?? throw Problem(404, "preview.notFound", "Preview niet gevonden", "Maak een nieuwe preview.");
        await writeReadiness.EnsureExecutionAllowedAsync(preview, cancellationToken);
        var definition = RequiredDefinition(preview.ActionCode, preview.ActionVersion);
        var intentHash = Hash($"{preview.Id:D}\n{request.Fingerprint}");
        var existing = await coreStore.FindActionRunByIdempotencyAsync(
            session.Tenant.Id,
            idempotencyKey,
            cancellationToken);
        if (existing is not null)
        {
            if (!FixedEquals(existing.IntentHash, intentHash))
            {
                throw Problem(409, "idempotency.intentMismatch", "Idempotencyconflict", "De sleutel is al voor een andere intentie gebruikt.");
            }

            return MapRun(existing);
        }

        if (preview.ActorId != actor.PlatformUserId)
        {
            throw Problem(403, "preview.actorMismatch", "Preview niet van deze actor", "Maak zelf een nieuwe preview.");
        }

        ValidateConfirmation(definition, request.Confirmation, preview);
        if (session.Tenant.Mode != "change")
        {
            throw Problem(403, "mode.changeRequired", "Change-modus vereist", "Uitvoeren is uitsluitend toegestaan in change-modus.");
        }

        if (preview.Status == "blocked")
        {
            await RecordBlockedAsync(preview, actor.PlatformUserId, "De preview is server-side geblokkeerd.", cancellationToken);
            throw Problem(409, "guardrail.blocked", "Actie geblokkeerd", "Maak een geldige nieuwe preview.");
        }

        if (preview.Status != "ready" || preview.ExpiresAt <= clock.UtcNow)
        {
            throw Problem(409, "preview.notReady", "Preview niet uitvoerbaar", "Maak een nieuwe preview.");
        }

        if (!FixedEquals(preview.Fingerprint, request.Fingerprint))
        {
            throw Problem(409, "preview.fingerprintMismatch", "Preview gewijzigd", "Maak een nieuwe preview.");
        }

        var target = await RequiredUserAsync(session.Tenant.Id, preview.TargetId, cancellationToken);
        await RefreshAsync(session, actor, target, requireHealthy: true, cancellationToken);
        target = await RequiredUserAsync(session.Tenant.Id, preview.TargetId, cancellationToken);
        var parameters = DeserializeParameters(preview.ParametersJson);
        var inventory = await licensingStore.GetLicenseInventoryAsync(
            session.Tenant.Id,
            target.Id,
            cancellationToken);
        var sku = inventory.Skus.SingleOrDefault(item =>
            string.Equals(item.ExternalSkuId, StringValue(parameters, "skuId"), StringComparison.OrdinalIgnoreCase));
        var currentFingerprint = Fingerprint(
            definition,
            target,
            sku,
            inventory.Assignments,
            parameters);
        if (!FixedEquals(currentFingerprint, preview.Fingerprint))
        {
            await coreStore.MarkPreviewStaleAsync(
                preview.Id,
                CreateAudit(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    "ActionPreviewStale",
                    target.Id,
                    preview.CorrelationId,
                    "Licentie-uitvoering geblokkeerd omdat capaciteit of assignmentstate wijzigde.",
                    new { previewId = preview.Id, target.ProviderVersion, sku?.ConsumedUnits }),
                cancellationToken);
            throw Problem(409, "preview.stale", "Preview is verouderd", "Capaciteit of assignmentstate veranderde; maak een nieuwe preview.");
        }

        var capability = await coreStore.GetCapabilityAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            McopConstants.LicenseAssignCapability,
            cancellationToken);
        var protection = await coreStore.GetProtectionLevelAsync(
            session.Tenant.Id,
            target.Id,
            definition.Code,
            cancellationToken);
        if (ProtectedObjectPolicy.Evaluate(protection, bulk: false).RequiresStrongConfirmation
            && PreviewConfirmationLevel(preview, definition.Confirmation) != "strong")
        {
            await RecordBlockedAsync(
                preview,
                actor.PlatformUserId,
                "Beschermingsniveau wijzigde na preview; een nieuwe sterke bevestiging is vereist.",
                cancellationToken);
            throw Problem(409, "protected.previewStale", "Nieuwe preview vereist", "De bescherming vereist nu een getypte bevestiging.");
        }
        var evaluation = Evaluate(
            definition,
            target,
            sku,
            inventory.Assignments,
            capability,
            protection,
            parameters,
            execution: true);
        if (evaluation.Blocked)
        {
            await RecordBlockedAsync(preview, actor.PlatformUserId, evaluation.Reason ?? "Licentieguardrail blokkeert uitvoering.", cancellationToken);
            throw Problem(
                409,
                evaluation.Code ?? "guardrail.blocked",
                "Actie geblokkeerd",
                evaluation.Reason ?? "De licentieguardrail blokkeert uitvoering.");
        }

        var now = clock.UtcNow;
        var run = new ActionRun
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            PreviewId = preview.Id,
            ActorId = actor.PlatformUserId,
            TargetId = target.Id,
            ActionCode = definition.Code,
            ActionVersion = McopConstants.LicenseActionVersion,
            Status = "queued",
            IdempotencyKey = idempotencyKey,
            IntentHash = intentHash,
            CorrelationId = preview.CorrelationId,
            TargetResultsJson = Serialize(new[]
            {
                new TargetResultDto(target.Id, "pendingExternal", "De allowlisted licentieoperation staat in de wachtrij.", [])
            }),
            ValidationJson = Serialize(new
            {
                state = "pending",
                assertion = definition.Code == McopConstants.AssignLicenseActionCode
                    ? "directAssignmentPresentOrPending"
                    : "directAssignmentAbsent"
            }),
            CreatedAt = now
        };
        var job = new Job
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActionRunId = run.Id,
            JobType = "dotnetProviderOperation",
            Status = "queued",
            Provider = target.ProviderCode,
            OperationCode = McopConstants.LicenseProviderOperationCode,
            OperationVersion = McopConstants.LicenseProviderOperationVersion,
            ParametersJson = Serialize(new
            {
                actionCode = definition.Code,
                targetExternalId = target.ExternalId,
                targetObjectType = target.ObjectType,
                parameters,
                expectedProviderVersion = target.ProviderVersion,
                actorId = actor.PlatformUserId
            }),
            IdempotencyKey = idempotencyKey,
            Attempts = 0,
            ProgressJson = Serialize(new { phase = "queued", percentage = 0 }),
            CorrelationId = run.CorrelationId,
            CreatedAt = now
        };
        var confirmationLevel = PreviewConfirmationLevel(preview, definition.Confirmation);
        var confirmation = new ActionConfirmation
        {
            Id = Guid.NewGuid(),
            PreviewId = preview.Id,
            ActorId = actor.PlatformUserId,
            Level = confirmationLevel,
            EvidenceJson = Serialize(new
            {
                confirmed = true,
                fingerprint = request.Fingerprint,
                strongTextMatched = confirmationLevel != "strong"
                    || ReadConfirmationString(request.Confirmation, "confirmationText") == target.DisplayName
            }),
            ConfirmedAt = now
        };
        await coreStore.CommitActionAsync(
            new ActionCommit(
                preview,
                confirmation,
                run,
                job,
                [
                    CreateAudit(
                        session.Tenant.Id,
                        actor.PlatformUserId,
                        "ActionConfirmed",
                        target.Id,
                        run.CorrelationId,
                        $"{definition.Code} bevestigd.",
                        new { previewId = preview.Id, actionRunId = run.Id, confirmation = confirmationLevel }),
                    CreateAudit(
                        session.Tenant.Id,
                        actor.PlatformUserId,
                        "ActionQueued",
                        target.Id,
                        run.CorrelationId,
                        $"{definition.Code} als allowlisted licentieoperation vastgelegd.",
                        new { previewId = preview.Id, actionRunId = run.Id, jobId = job.Id, job.OperationCode })
                ]),
            cancellationToken);
        return MapRun(run);
    }

    private async Task<ProviderLicenseSnapshot> RefreshAsync(
        SessionData session,
        ActorContext actor,
        ManagedObject target,
        bool requireHealthy,
        CancellationToken cancellationToken)
    {
        var connection = await providerStore.GetProviderConnectionAsync(
            session.Tenant.Id,
            target.ProviderCode,
            cancellationToken)
            ?? throw Problem(503, "provider.notConfigured", "Provider niet gereed", "De Graphproviderverbinding ontbreekt.");
        if (requireHealthy ? connection.Status != "connected" : connection.Status is not ("connected" or "degraded"))
        {
            throw Problem(
                503,
                "provider.unavailable",
                "Live provider niet beschikbaar",
                "Cached reads blijven beschikbaar, maar een gezonde live provider is vereist voor deze stap.");
        }

        var adapter = registry.GetRequired(target.ProviderCode) as ILicensingProviderAdapter
            ?? throw Problem(409, "provider.licensingUnsupported", "Licentieprovider niet beschikbaar", "De provider ondersteunt geen licentieoperations.");
        var providerSession = await providerStore.GetProviderSessionAsync(
            session.Tenant.Id,
            connection.Id,
            actor.PlatformUserId,
            cancellationToken);
        try
        {
            var snapshot = await adapter.RefreshLicensingAsync(
                new ProviderAdapterContext(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    session.Tenant.ExternalTenantId,
                    connection,
                    providerSession),
                target.ExternalId,
                cancellationToken);
            await licensingStore.UpsertLicenseSnapshotAsync(
                session.Tenant.Id,
                target.ProviderCode,
                snapshot,
                clock.UtcNow,
                null,
                cancellationToken);
            return snapshot;
        }
        catch (ProviderIdentityActionException error)
        {
            throw Problem(
                error.Retryable ? 503 : 409,
                $"provider.{error.Code}",
                "Live licentiecontrole mislukt",
                error.SafeMessage);
        }
    }

    private static LicenseEvaluation Evaluate(
        LicenseActionDefinition definition,
        ManagedObject target,
        LicenseSkuInventory? sku,
        IReadOnlyList<UserLicenseAssignment> assignments,
        CapabilityEvidence? capability,
        string? protection,
        IReadOnlyDictionary<string, object?> parameters,
        bool execution)
    {
        var warnings = new List<string>();
        if (capability?.Availability is not ("available" or "readOnly"))
        {
            return Block(
                capability?.ReasonCode ?? "capabilityUnavailable",
                capability?.Explanation ?? "De licentiewritecapability ontbreekt.",
                warnings);
        }

        if (execution && capability.Availability != "available")
        {
            return Block(
                capability.ReasonCode ?? "capabilityReadOnly",
                capability.Explanation ?? "De capability is alleen-lezen.",
                warnings);
        }

        var protectedObject = ProtectedObjectPolicy.Evaluate(protection, bulk: false);
        warnings.AddRange(protectedObject.Warnings);
        if (protectedObject.Blocked)
        {
            return Block("protected.object", $"Het object is beschermd met niveau {protection}.", warnings);
        }

        if (sku is null || sku.DeletedAt is not null || sku.CapabilityStatus != "Enabled")
        {
            return Block("license.skuUnavailable", "De geselecteerde SKU is niet actief beschikbaar.", warnings);
        }

        var direct = assignments.SingleOrDefault(item =>
            item.IsDirect
            && string.Equals(item.ExternalSkuId, sku.ExternalSkuId, StringComparison.OrdinalIgnoreCase));
        var inherited = assignments.Where(item =>
            !item.IsDirect
            && string.Equals(item.ExternalSkuId, sku.ExternalSkuId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (definition.Code == McopConstants.AssignLicenseActionCode)
        {
            if (ReadProperty(target.PropertiesJson, "usageLocation") is null)
            {
                return Block(
                    "license.usageLocationRequired",
                    "Stel eerst een ISO-landcode in via de gebruikslocatieactie.",
                    warnings);
            }

            var disabled = StringArray(parameters, "disabledPlanIds");
            var knownPlans = DeserializePlans(sku.ServicePlansJson)
                .Select(item => item.ServicePlanId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (disabled.Any(item => !knownPlans.Contains(item)))
            {
                return Block(
                    "license.disabledPlanUnknown",
                    "Ten minste één disabledPlanId hoort niet bij deze SKU.",
                    warnings);
            }

            if (direct is null && sku.ConsumedUnits >= sku.EnabledUnits)
            {
                return Block(
                    "license.capacityExceeded",
                    "De SKU heeft geen vrije units; capaciteit wordt bij uitvoering opnieuw gecontroleerd.",
                    warnings);
            }

            if (inherited.Length > 0)
            {
                warnings.Add("Dezelfde SKU is ook groepsgeërfd; de directe toewijzing veroorzaakt overlap.");
            }

            var noOp = direct is not null
                && StringArrayFromJson(direct.DisabledPlanIdsJson).SequenceEqual(
                    disabled,
                    StringComparer.OrdinalIgnoreCase);
            return new LicenseEvaluation(false, null, null, warnings, noOp);
        }

        if (direct is null)
        {
            return Block(
                inherited.Length > 0 ? "license.inheritedOnly" : "license.directAssignmentMissing",
                inherited.Length > 0
                    ? "De assignment is uitsluitend groepsgeërfd en kan niet direct op de gebruiker worden verwijderd."
                    : "Er bestaat geen directe assignment om te verwijderen.",
                warnings);
        }

        if (inherited.Length > 0)
        {
            warnings.Add("Een groepsgeërfde assignment blijft na verwijdering actief.");
        }

        warnings.Add("Exchange-, Teams- en andere serviceplantoegang kan worden onderbroken; controleer mailbox- en service-impact.");
        return new LicenseEvaluation(false, null, null, warnings, false);
    }

    private static IReadOnlyDictionary<string, object?> NormalizeParameters(
        LicenseActionDefinition definition,
        IReadOnlyDictionary<string, JsonElement> raw)
    {
        if (!raw.TryGetValue("reason", out var reason)
            || reason.ValueKind != JsonValueKind.String
            || reason.GetString() is not { } reasonText
            || reasonText.Trim().Length is < 5 or > 500)
        {
            throw Problem(400, "action.reasonRequired", "Reden vereist", "Geef een reden van 5 tot 500 tekens.");
        }

        if (!raw.TryGetValue("skuId", out var sku)
            || sku.ValueKind != JsonValueKind.String
            || !Guid.TryParse(sku.GetString(), out var skuId))
        {
            throw Problem(400, "license.skuRequired", "SKU vereist", "Selecteer een geldige SKU-GUID.");
        }

        var allowed = definition.Code == McopConstants.AssignLicenseActionCode
            ? new HashSet<string>(["reason", "skuId", "disabledPlanIds"], StringComparer.Ordinal)
            : new HashSet<string>(["reason", "skuId"], StringComparer.Ordinal);
        if (raw.Keys.Any(item => !allowed.Contains(item)))
        {
            throw Problem(400, "action.parametersUnsupported", "Parameter niet ondersteund", "De request bevat een veld buiten de licentie-actiondefinition.");
        }

        var disabledPlans = Array.Empty<string>();
        if (definition.Code == McopConstants.AssignLicenseActionCode
            && raw.TryGetValue("disabledPlanIds", out var disabled))
        {
            if (disabled.ValueKind != JsonValueKind.Array || disabled.GetArrayLength() > 100)
            {
                throw Problem(400, "license.disabledPlansInvalid", "Serviceplannen ongeldig", "Gebruik maximaal 100 serviceplan-GUIDs.");
            }

            disabledPlans = disabled.EnumerateArray()
                .Select(item => item.ValueKind == JsonValueKind.String && Guid.TryParse(item.GetString(), out var id)
                    ? id.ToString("D")
                    : throw Problem(400, "license.disabledPlansInvalid", "Serviceplannen ongeldig", "Gebruik uitsluitend geldige serviceplan-GUIDs."))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["reason"] = reasonText.Trim(),
            ["skuId"] = skuId.ToString("D"),
            ["disabledPlanIds"] = disabledPlans
        };
    }

    private static IReadOnlyDictionary<string, object?> CurrentState(
        ManagedObject target,
        LicenseSkuInventory? sku,
        IReadOnlyList<UserLicenseAssignment> assignments) =>
        new Dictionary<string, object?>
        {
            ["usageLocation"] = ReadProperty(target.PropertiesJson, "usageLocation"),
            ["skuId"] = sku?.ExternalSkuId,
            ["skuPartNumber"] = sku?.SkuPartNumber,
            ["enabledUnits"] = sku?.EnabledUnits,
            ["consumedUnits"] = sku?.ConsumedUnits,
            ["availableUnits"] = sku is null ? null : Math.Max(0, sku.EnabledUnits - sku.ConsumedUnits),
            ["assignments"] = assignments
                .Where(item => sku is not null && item.ExternalSkuId == sku.ExternalSkuId)
                .Select(item => new
                {
                    source = item.IsDirect ? "direct" : "group",
                    item.AssignedByGroupExternalId,
                    item.AssignmentState,
                    item.AssignmentError,
                    disabledPlanIds = StringArrayFromJson(item.DisabledPlanIdsJson)
                })
                .ToArray()
        };

    private static IReadOnlyDictionary<string, object?> ProposedState(
        LicenseActionDefinition definition,
        IReadOnlyDictionary<string, object?> parameters) =>
        new Dictionary<string, object?>
        {
            ["skuId"] = StringValue(parameters, "skuId"),
            ["directAssignmentPresent"] = definition.Code == McopConstants.AssignLicenseActionCode,
            ["disabledPlanIds"] = definition.Code == McopConstants.AssignLicenseActionCode
                ? StringArray(parameters, "disabledPlanIds")
                : []
        };

    private static IReadOnlyDictionary<string, object?> Impact(
        LicenseActionDefinition definition,
        LicenseSkuInventory? sku,
        IReadOnlyList<UserLicenseAssignment> assignments,
        IReadOnlyDictionary<string, object?> parameters,
        bool noOp)
    {
        var plans = sku is null ? [] : DeserializePlans(sku.ServicePlansJson);
        var inheritedRemains = assignments.Any(item =>
            !item.IsDirect
            && sku is not null
            && item.ExternalSkuId == sku.ExternalSkuId);
        return new Dictionary<string, object?>
        {
            ["summary"] = noOp
                ? "De gewenste directe assignment en disabled plans bestaan al; uitvoering is idempotent."
                : definition.Code == McopConstants.AssignLicenseActionCode
                    ? "Eén directe licentietoewijzing wordt gemaakt of bijgewerkt."
                    : "Eén directe licentietoewijzing wordt verwijderd.",
            ["noOp"] = noOp,
            ["capacityChecked"] = true,
            ["remainingCapacity"] = sku is null ? null : Math.Max(0, sku.EnabledUnits - sku.ConsumedUnits),
            ["assignmentSourceChecked"] = true,
            ["groupInheritedAssignmentRemains"] = inheritedRemains,
            ["affectedServicePlans"] = plans.Select(item => item.ServicePlanName).ToArray(),
            ["mailboxImpact"] = plans.Any(item => item.ServicePlanName.Contains("EXCHANGE", StringComparison.OrdinalIgnoreCase))
                ? definition.Code == McopConstants.RemoveLicenseActionCode
                    ? "Exchange-service kan worden onderbroken tenzij een geërfde assignment blijft."
                    : "Exchange-provisioning kan asynchroon zijn."
                : "noneDetected",
            ["automaticCostDecisionMade"] = false,
            ["reason"] = StringValue(parameters, "reason")
        };
    }

    private static string Fingerprint(
        LicenseActionDefinition definition,
        ManagedObject target,
        LicenseSkuInventory? sku,
        IReadOnlyList<UserLicenseAssignment> assignments,
        IReadOnlyDictionary<string, object?> parameters) =>
        Hash(Serialize(new
        {
            definition.Code,
            target.Id,
            target.ExternalId,
            target.ProviderVersion,
            target.PropertiesJson,
            sku = sku is null
                ? null
                : new
                {
                    sku.ExternalSkuId,
                    sku.CapabilityStatus,
                    sku.EnabledUnits,
                    sku.ConsumedUnits,
                    sku.ProviderVersion,
                    sku.ServicePlansJson
                },
            assignments = assignments
                .Where(item => sku is not null && item.ExternalSkuId == sku.ExternalSkuId)
                .OrderBy(item => item.IsDirect)
                .ThenBy(item => item.AssignedByGroupExternalId, StringComparer.Ordinal)
                .Select(item => new
                {
                    item.IsDirect,
                    item.AssignedByGroupExternalId,
                    item.DisabledPlanIdsJson,
                    item.AssignmentState,
                    item.AssignmentError,
                    item.ProviderVersion
                }),
            parameters = parameters
                .OrderBy(item => item.Key, StringComparer.Ordinal)
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal)
        }));

    private async Task<SessionData> SessionAsync(CancellationToken cancellationToken) =>
        await coreStore.GetSessionAsync(actorAccessor.Current.PlatformUserId, cancellationToken);

    private async Task<ManagedObject> RequiredUserAsync(
        Guid tenantId,
        Guid objectId,
        CancellationToken cancellationToken)
    {
        var item = await coreStore.GetObjectAsync(tenantId, objectId, cancellationToken)
            ?? throw Problem(404, "object.notFound", "Gebruiker niet gevonden", "De gebruiker bestaat niet in de actieve tenant.");
        if (item.ObjectType != "identity.user" || item.DeletedAt is not null)
        {
            throw Problem(400, "action.targetType", "Ongeldig doeltype", "Licentieacties vereisen een actieve gebruiker.");
        }

        return item;
    }

    private async Task RecordBlockedAsync(
        ActionPreview preview,
        Guid actorId,
        string reason,
        CancellationToken cancellationToken) =>
        await coreStore.RecordBlockedExecuteAsync(
            preview.Id,
            CreateAudit(
                preview.TenantId,
                actorId,
                "ProtectedActionBlocked",
                preview.TargetId,
                preview.CorrelationId,
                reason,
                new { previewId = preview.Id, preview.ActionCode }),
            cancellationToken);

    private static LicenseActionDefinition RequiredDefinition(string code, int version)
    {
        if (version != McopConstants.LicenseActionVersion
            || !Definitions.TryGetValue(code, out var definition))
        {
            throw Problem(400, "action.unsupported", "Actie niet ondersteund", "Gebruik ACT-LIC-001 of ACT-LIC-002 versie 1.");
        }

        return definition;
    }

    private static ActionDefinitionSummaryDto MapDefinition(
        LicenseActionDefinition definition,
        IReadOnlyList<CapabilityEvidence> capabilities)
    {
        var capability = capabilities.SingleOrDefault(
            item => item.Code == McopConstants.LicenseAssignCapability);
        return new ActionDefinitionSummaryDto(
            definition.Code,
            McopConstants.LicenseActionVersion,
            definition.Name,
            definition.Risk,
            capability?.Availability ?? "unavailable",
            capability?.Availability is "available" or "readOnly"
                ? null
                : capability?.Explanation ?? "De licentiewritecapability ontbreekt.");
    }

    private static LicenseSkuDto MapSku(LicenseSkuInventory item) =>
        new(
            item.ExternalSkuId,
            item.SkuPartNumber,
            item.CapabilityStatus,
            item.AppliesTo,
            item.EnabledUnits,
            item.ConsumedUnits,
            Math.Max(0, item.EnabledUnits - item.ConsumedUnits),
            item.WarningUnits,
            item.SuspendedUnits,
            item.LockedOutUnits,
            DeserializePlans(item.ServicePlansJson).Select(MapPlan).ToArray(),
            MapFreshness(item.CollectedAt, item.FreshUntil));

    private static UserLicenseAssignmentDto MapAssignment(
        UserLicenseAssignment item,
        IReadOnlyDictionary<string, LicenseSkuInventory> skuMap) =>
        new(
            item.UserObjectId,
            item.ExternalSkuId,
            skuMap.TryGetValue(item.ExternalSkuId, out var sku) ? sku.SkuPartNumber : item.ExternalSkuId,
            item.IsDirect ? "direct" : "group",
            item.AssignedByGroupObjectId,
            item.AssignedByGroupExternalId,
            StringArrayFromJson(item.DisabledPlanIdsJson),
            item.AssignmentState,
            item.AssignmentError,
            DeserializePlans(item.ServicePlanStatusesJson).Select(MapPlan).ToArray(),
            MapFreshness(item.CollectedAt, item.FreshUntil));

    private static LicenseServicePlanDto MapPlan(ProviderLicenseServicePlan item) =>
        new(item.ServicePlanId, item.ServicePlanName, item.ProvisioningStatus, item.AppliesTo);

    private static ManagedObjectSummaryDto MapUser(ManagedObject item) =>
        new(
            item.Id,
            item.ExternalId,
            item.ObjectType,
            item.DisplayName,
            item.CanonicalName,
            item.Status,
            item.SourceOfAuthority,
            item.Risk,
            item.Health,
            MapFreshness(item.CollectedAt, item.FreshUntil));

    private static CapabilityDto? MapCapability(CapabilityEvidence? item) =>
        item is null
            ? null
            : new CapabilityDto(
                item.Code,
                item.Provider,
                item.Availability,
                item.ReasonCode,
                item.Explanation,
                DeserializeStrings(item.RequiredConditionsJson),
                item.CheckedAt,
                item.ValidUntil);

    private static FreshnessDto MapFreshness(DateTimeOffset? collectedAt, DateTimeOffset? freshUntil) =>
        new(
            collectedAt is null ? "unknown" : freshUntil > DateTimeOffset.UtcNow ? "recent" : "stale",
            collectedAt,
            freshUntil,
            McopConstants.GraphProviderCode);

    private static ActionPreviewDto MapPreview(ActionPreview preview) =>
        new(
            preview.Id,
            preview.ActionCode,
            DeserializeDictionaries(preview.TargetSnapshotJson),
            DeserializeDictionary(preview.CurrentStateJson),
            DeserializeDictionary(preview.ProposedStateJson),
            DeserializeDictionary(preview.ImpactJson),
            DeserializeDictionary(preview.GuardrailsJson),
            preview.Risk,
            preview.Reversibility,
            DeserializeDictionary(preview.ConfirmationJson),
            preview.Fingerprint,
            ActionStateHash.Create(preview.CurrentStateJson),
            preview.ExpiresAt,
            preview.Status);

    private static ActionRunDto MapRun(ActionRun run) =>
        new(
            run.Id,
            run.ActionCode,
            run.ActionVersion,
            run.Status,
            JsonSerializer.Deserialize<TargetResultDto[]>(run.TargetResultsJson, JsonOptions) ?? [],
            DeserializeDictionary(run.ValidationJson),
            run.CorrelationId,
            run.CreatedAt,
            run.CompletedAt);

    private static void ValidateConfirmation(
        LicenseActionDefinition definition,
        IReadOnlyDictionary<string, JsonElement> confirmation,
        ActionPreview preview)
    {
        if (!confirmation.TryGetValue("confirmed", out var confirmed)
            || confirmed.ValueKind != JsonValueKind.True)
        {
            throw Problem(400, "confirmation.required", "Bevestiging vereist", "Bevestig de licentieactie expliciet.");
        }

        var confirmationLevel = PreviewConfirmationLevel(preview, definition.Confirmation);
        if (confirmationLevel == "strong")
        {
            var snapshot = DeserializeDictionaries(preview.TargetSnapshotJson).First();
            var expected = snapshot.GetValueOrDefault("displayName")?.ToString();
            if (!string.Equals(
                    ReadConfirmationString(confirmation, "confirmationText"),
                    expected,
                    StringComparison.Ordinal))
            {
                throw Problem(400, "confirmation.strongMismatch", "Sterke bevestiging ongeldig", "Typ exact de getoonde gebruikersnaam.");
            }
        }
    }

    private static string EffectiveConfirmation(string definitionLevel, string? protection) =>
        ProtectedObjectPolicy.Evaluate(protection, bulk: false).RequiresStrongConfirmation
            ? "strong"
            : definitionLevel;

    private static string PreviewConfirmationLevel(ActionPreview preview, string fallback)
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            preview.ConfirmationJson,
            JsonOptions);
        return values is not null
            && values.TryGetValue("level", out var level)
            && level.ValueKind == JsonValueKind.String
                ? level.GetString() ?? fallback
                : fallback;
    }

    private static string? ReadConfirmationString(
        IReadOnlyDictionary<string, JsonElement> values,
        string name) =>
        values.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyDictionary<string, object?> DeserializeParameters(string json) =>
        DeserializeDictionary(json);

    private static IReadOnlyDictionary<string, object?> DeserializeDictionary(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, JsonOptions)?
            .ToDictionary(item => item.Key, item => JsonValue(item.Value), StringComparer.Ordinal)
        ?? new Dictionary<string, object?>();

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> DeserializeDictionaries(string json) =>
        (JsonSerializer.Deserialize<Dictionary<string, JsonElement>[]>(json, JsonOptions) ?? [])
            .Select(item => (IReadOnlyDictionary<string, object?>)item.ToDictionary(
                pair => pair.Key,
                pair => JsonValue(pair.Value),
                StringComparer.Ordinal))
            .ToArray();

    private static object? JsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.Array => value.EnumerateArray().Select(JsonValue).ToArray(),
        _ => value.Clone()
    };

    private static string? ReadProperty(string json, string name)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    private static IReadOnlyList<ProviderLicenseServicePlan> DeserializePlans(string json) =>
        JsonSerializer.Deserialize<ProviderLicenseServicePlan[]>(json, JsonOptions) ?? [];

    private static IReadOnlyList<string> DeserializeStrings(string json) =>
        JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];

    private static IReadOnlyList<string> StringArrayFromJson(string json) =>
        (JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [])
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static IReadOnlyList<string> StringArray(
        IReadOnlyDictionary<string, object?> values,
        string name) =>
        values.TryGetValue(name, out var value)
            ? value switch
            {
                string[] items => items,
                object?[] items => items.Select(item => item?.ToString() ?? string.Empty).ToArray(),
                JsonElement { ValueKind: JsonValueKind.Array } element => element.EnumerateArray()
                    .Select(item => item.GetString() ?? string.Empty)
                    .ToArray(),
                _ => []
            }
            : [];

    private static string StringValue(
        IReadOnlyDictionary<string, object?> values,
        string name) =>
        values.TryGetValue(name, out var value)
            ? value?.ToString() ?? string.Empty
            : string.Empty;

    private static LicenseEvaluation Block(
        string code,
        string reason,
        IReadOnlyList<string> warnings) =>
        new(true, code, reason, warnings, false);

    private static void ValidateIdempotencyKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length is < 16 or > 128)
        {
            throw Problem(400, "idempotency.invalid", "Ongeldige idempotency key", "Gebruik een unieke sleutel van 16 tot 128 tekens.");
        }
    }

    private static AuditEvent CreateAudit(
        Guid tenantId,
        Guid actorId,
        string eventType,
        Guid targetId,
        string correlationId,
        string summary,
        object payload)
    {
        var json = Serialize(payload);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = actorId,
            OccurredAt = DateTimeOffset.UtcNow,
            EventType = eventType,
            TargetType = "identity.user",
            TargetId = targetId.ToString("D"),
            CorrelationId = correlationId,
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

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static McopProblemException Problem(int status, string code, string title, string detail) =>
        new(status, code, title, detail);

    private sealed record LicenseActionDefinition(
        string Code,
        string Name,
        string Risk,
        string Reversibility,
        string Confirmation);

    private sealed record LicenseEvaluation(
        bool Blocked,
        string? Code,
        string? Reason,
        IReadOnlyList<string> Warnings,
        bool NoOp);
}
