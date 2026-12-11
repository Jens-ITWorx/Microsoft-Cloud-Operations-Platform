using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class M6AzureService(
    IMcopStore coreStore,
    IIdentityStore identityStore,
    IProviderFoundationStore providerStore,
    IProviderRegistry registry,
    IActorContextAccessor actorAccessor,
    IWriteReadinessService writeReadiness,
    IClock clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, AzureActionDefinition> Definitions =
        new Dictionary<string, AzureActionDefinition>(StringComparer.Ordinal)
        {
            [McopConstants.StartAzureVmActionCode] = new(
                McopConstants.StartAzureVmActionCode,
                "Virtuele machine starten",
                "medium",
                "full",
                "standard",
                "running"),
            [McopConstants.DeallocateAzureVmActionCode] = new(
                McopConstants.DeallocateAzureVmActionCode,
                "Virtuele machine dealloceren",
                "high",
                "limited",
                "typed",
                "deallocated"),
            [McopConstants.RestartAzureVmActionCode] = new(
                McopConstants.RestartAzureVmActionCode,
                "Virtuele machine opnieuw starten",
                "high",
                "none",
                "typed",
                "running")
        };

    public async Task<IReadOnlyList<AzureSubscriptionDto>> ListSubscriptionsAsync(
        CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        _ = RequireReadCapability(session);
        var data = await identityStore.ListIdentityObjectsAsync(
            session.Tenant.Id,
            "azure.subscription",
            null,
            null,
            null,
            null,
            "name",
            0,
            500,
            cancellationToken);
        return data.Items.Select(MapSubscription).ToArray();
    }

    public async Task<AzureResourceCollectionDto> ListResourcesAsync(
        string? query,
        string? subscriptionId,
        string? resourceGroup,
        string? resourceType,
        string? environment,
        string? cursor,
        int pageSize,
        CancellationToken cancellationToken)
    {
        if (pageSize is < 1 or > 200)
        {
            throw Problem(400, "pagination.pageSizeInvalid", "Ongeldige paginagrootte", "Gebruik 1 tot 200.");
        }

        var session = await SessionAsync(cancellationToken);
        var capability = RequireReadCapability(session);
        var providerConnection = await providerStore.GetProviderConnectionAsync(
            session.Tenant.Id,
            McopConstants.AzureProviderCode,
            cancellationToken);
        var effectiveReadAvailability = capability.Availability == "available"
            && providerConnection?.Status is not "connected"
                ? "readOnly"
                : capability.Availability;
        var offset = ParseCursor(cursor);
        var objects = new List<ManagedObject>();
        foreach (var type in new[] { "azure.resourceGroup", "azure.resource", "azure.virtualMachine" })
        {
            var page = await identityStore.ListIdentityObjectsAsync(
                session.Tenant.Id,
                type,
                query,
                null,
                null,
                null,
                "name",
                0,
                10_000,
                cancellationToken);
            objects.AddRange(page.Items);
        }

        var filtered = objects.Where(item =>
            Matches(PropertyString(item, "subscriptionId"), subscriptionId)
            && Matches(PropertyString(item, "resourceGroup"), resourceGroup)
            && Matches(PropertyString(item, "resourceType"), resourceType)
            && Matches(PropertyString(item, "environment"), environment))
            .OrderBy(item => PropertyString(item, "subscriptionDisplayName") ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => PropertyString(item, "resourceGroup") ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var pageItems = filtered.Skip(offset).Take(pageSize).ToArray();
        var next = offset + pageItems.Length < filtered.Length
            ? Convert.ToBase64String(Encoding.UTF8.GetBytes((offset + pageItems.Length).ToString()))
            : null;
        var diagnostics = new List<string>
        {
            "Resource Graph is brede discoverycache; VM-writes vereisen altijd ARM live refresh en instance-viewvalidatie."
        };
        if (effectiveReadAvailability == "readOnly")
        {
            diagnostics.Add("Azure is degraded of niet verbonden; alleen tenantgebonden cachedata is beschikbaar.");
        }

        return new AzureResourceCollectionDto(
            pageItems.Select(MapSummary).ToArray(),
            new PageInfoDto(next, pageItems.Length),
            CollectionFreshness(pageItems),
            MapCapability(capability, effectiveReadAvailability),
            diagnostics);
    }

    public async Task<AzureResourceDetailDto> GetResourceAsync(
        Guid resourceId,
        CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        _ = RequireReadCapability(session);
        var resource = await RequiredAzureResourceAsync(
            session.Tenant.Id,
            resourceId,
            cancellationToken);
        var relationships = await identityStore.ListRelationshipsAsync(
            session.Tenant.Id,
            resource.Id,
            cancellationToken);
        var warnings = new List<string>();
        var environment = PropertyString(resource, "environment") ?? "unknown";
        if (resource.FreshUntil <= clock.UtcNow)
        {
            warnings.Add("De Resource Graph-snapshot is stale; een write voert eerst een ARM live refresh uit.");
        }

        if (environment == "production")
        {
            warnings.Add("Productieclassificatie verhoogt risico en vereist een getypte bevestiging met omgeving en object.");
        }
        else if (environment == "unknown")
        {
            warnings.Add("Onbekende omgevingsclassificatie wordt nooit als niet-productie behandeld.");
        }

        if (resource.ObjectType == "azure.virtualMachine"
            && relationships.All(item => item.Relationship.RelationshipType != "DEPENDS_ON"))
        {
            warnings.Add("Geen betrouwbare afhankelijkheden bekend; afwezigheid wordt niet als bewijs van isolatie behandeld.");
        }

        return new AzureResourceDetailDto(
            MapSummary(resource),
            DeserializeDictionary(resource.PropertiesJson),
            ObjectReadAuthorization
                .ReadableRelationships(actorAccessor.Current, session, relationships)
                .Select(MapRelationship)
                .ToArray(),
            resource.ObjectType == "azure.virtualMachine"
                ? Definitions.Values.Select(item => MapDefinition(item, session.Capabilities)).ToArray()
                : [],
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
            throw Problem(400, "action.singleTargetRequired", "Eén doelobject vereist", "Een Azure VM-action accepteert exact één VM.");
        }

        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        if (session.Tenant.Mode == "read-only")
        {
            throw Problem(403, "mode.readOnly", "Read-onlymodus actief", "Schakel naar planning of change voor een Azurepreview.");
        }

        var resource = await RequiredVirtualMachineAsync(
            session.Tenant.Id,
            request.TargetIds[0],
            cancellationToken);
        var parameters = NormalizeParameters(request.Parameters, resource);
        await RefreshAsync(session, actor, resource, requireHealthy: false, cancellationToken);
        resource = await RequiredVirtualMachineAsync(session.Tenant.Id, resource.Id, cancellationToken);
        EnsureSubscription(resource, StringValue(parameters, "subscriptionId"));
        var relationships = await identityStore.ListRelationshipsAsync(
            session.Tenant.Id,
            resource.Id,
            cancellationToken);
        var evaluation = await EvaluateAsync(
            session,
            actor,
            definition,
            resource,
            relationships,
            cancellationToken);
        var fingerprint = Fingerprint(definition, resource, relationships, parameters);
        var environment = PropertyString(resource, "environment") ?? "unknown";
        var confirmationText = definition.Confirmation == "typed"
            ? TypedConfirmation(definition.Code, resource.DisplayName, environment)
            : null;
        var now = clock.UtcNow;
        var preview = new ActionPreview
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActorId = actor.PlatformUserId,
            TargetId = resource.Id,
            ActionCode = definition.Code,
            ActionVersion = McopConstants.AzureVmActionVersion,
            ParametersJson = Serialize(parameters),
            TargetSnapshotJson = Serialize(new[]
            {
                new Dictionary<string, object?>
                {
                    ["id"] = resource.Id,
                    ["externalId"] = resource.ExternalId,
                    ["displayName"] = resource.DisplayName,
                    ["objectType"] = resource.ObjectType,
                    ["subscriptionId"] = PropertyString(resource, "subscriptionId"),
                    ["resourceGroup"] = PropertyString(resource, "resourceGroup"),
                    ["environment"] = environment,
                    ["providerVersion"] = resource.ProviderVersion
                }
            }),
            CurrentStateJson = Serialize(new Dictionary<string, object?>
            {
                ["powerState"] = PropertyString(resource, "powerState"),
                ["provisioningState"] = PropertyString(resource, "provisioningState"),
                ["environment"] = environment,
                ["subscriptionId"] = PropertyString(resource, "subscriptionId")
            }),
            ProposedStateJson = Serialize(new Dictionary<string, object?>
            {
                ["powerState"] = definition.DesiredPowerState,
                ["operation"] = definition.Code,
                ["subscriptionId"] = PropertyString(resource, "subscriptionId")
            }),
            ImpactJson = Serialize(new Dictionary<string, object?>
            {
                ["summary"] = evaluation.NoOp
                    ? "De gewenste VM-state bestaat al; uitvoering is idempotent."
                    : definition.Name,
                ["noOp"] = evaluation.NoOp,
                ["environment"] = environment,
                ["production"] = environment == "production",
                ["unknownEnvironmentTreatedAsProduction"] = environment == "unknown",
                ["dependencyCount"] = relationships.Count(item =>
                    item.Relationship.RelationshipType == "DEPENDS_ON"),
                ["dependencies"] = relationships
                    .Where(item => item.Relationship.RelationshipType == "DEPENDS_ON")
                    .Select(item => new
                    {
                        item.Target.DisplayName,
                        item.Target.ObjectType,
                        item.Target.ExternalId,
                        item.Relationship.Coverage
                    }).ToArray(),
                ["reason"] = StringValue(parameters, "reason"),
                ["billingImpact"] = definition.Code == McopConstants.DeallocateAzureVmActionCode
                    ? "Compute resources worden vrijgegeven; afhankelijke storage kan afzonderlijk factureerbaar blijven."
                    : null
            }),
            GuardrailsJson = Serialize(new
            {
                blocked = evaluation.Blocked,
                blockCode = evaluation.Code,
                blockReason = evaluation.Reason,
                warnings = evaluation.Warnings,
                liveRefreshed = true,
                explicitSubscriptionValidated = true,
                resourceGraphUsedForDiscoveryOnly = true,
                armUsedForAction = true
            }),
            Risk = environment is "production" or "unknown" ? "high" : definition.Risk,
            Reversibility = definition.Reversibility,
            ConfirmationJson = Serialize(new
            {
                level = evaluation.Blocked ? "blocked" : definition.Confirmation,
                required = !evaluation.Blocked,
                buttonLabel = definition.Name,
                confirmationText,
                environment,
                resource = resource.DisplayName
            }),
            Fingerprint = fingerprint,
            Status = evaluation.Blocked ? "blocked" : "ready",
            ProviderVersion = resource.ProviderVersion,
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
                resource.Id,
                correlationId,
                evaluation.Blocked
                    ? $"Azurepreview {definition.Code} is geblokkeerd."
                    : $"Azurepreview {definition.Code} is aangemaakt.",
                new
                {
                    previewId = preview.Id,
                    actionCode = definition.Code,
                    targetId = resource.Id,
                    subscriptionId = PropertyString(resource, "subscriptionId"),
                    environment,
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
            ?? throw Problem(404, "preview.notFound", "Preview niet gevonden", "Maak een nieuwe Azurepreview.");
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
                throw Problem(409, "idempotency.intentMismatch", "Idempotencyconflict", "De sleutel hoort al bij een andere intentie.");
            }

            return MapRun(existing);
        }

        if (preview.ActorId != actor.PlatformUserId)
        {
            throw Problem(403, "preview.actorMismatch", "Preview niet van deze actor", "Maak zelf een nieuwe preview.");
        }

        if (session.Tenant.Mode != "change")
        {
            throw Problem(403, "mode.changeRequired", "Change-modus vereist", "Azure VM-writes zijn uitsluitend toegestaan in change-modus.");
        }

        if (preview.Status != "ready" || preview.ExpiresAt <= clock.UtcNow)
        {
            throw Problem(409, "preview.notReady", "Preview niet uitvoerbaar", "Maak een nieuwe geldige preview.");
        }

        if (!FixedEquals(preview.Fingerprint, request.Fingerprint))
        {
            throw Problem(409, "preview.fingerprintMismatch", "Preview gewijzigd", "Maak een nieuwe preview.");
        }

        var resource = await RequiredVirtualMachineAsync(
            session.Tenant.Id,
            preview.TargetId,
            cancellationToken);
        ValidateConfirmation(definition, request.Confirmation, preview);
        await RefreshAsync(session, actor, resource, requireHealthy: true, cancellationToken);
        resource = await RequiredVirtualMachineAsync(session.Tenant.Id, preview.TargetId, cancellationToken);
        var relationships = await identityStore.ListRelationshipsAsync(
            session.Tenant.Id,
            resource.Id,
            cancellationToken);
        var parameters = DeserializeDictionary(preview.ParametersJson);
        EnsureSubscription(resource, StringValue(parameters, "subscriptionId"));
        var currentFingerprint = Fingerprint(definition, resource, relationships, parameters);
        if (!FixedEquals(currentFingerprint, preview.Fingerprint))
        {
            await coreStore.MarkPreviewStaleAsync(
                preview.Id,
                CreateAudit(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    "ActionPreviewStale",
                    resource.Id,
                    preview.CorrelationId,
                    "Azureuitvoering geblokkeerd omdat ARM live state of afhankelijkheden wijzigden.",
                    new { previewId = preview.Id, resource.ProviderVersion }),
                cancellationToken);
            throw Problem(409, "preview.stale", "Preview is verouderd", "De VM-state veranderde; maak een nieuwe preview.");
        }

        var evaluation = await EvaluateAsync(
            session,
            actor,
            definition,
            resource,
            relationships,
            cancellationToken);
        if (evaluation.Blocked)
        {
            await coreStore.RecordBlockedExecuteAsync(
                preview.Id,
                CreateAudit(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    "ProtectedActionBlocked",
                    resource.Id,
                    preview.CorrelationId,
                    evaluation.Reason ?? "Azureguardrail blokkeert uitvoering.",
                    new { previewId = preview.Id, preview.ActionCode, evaluation.Code }),
                cancellationToken);
            throw Problem(
                409,
                evaluation.Code ?? "guardrail.blocked",
                "Actie geblokkeerd",
                evaluation.Reason ?? "De Azureguardrail blokkeert uitvoering.");
        }

        var now = clock.UtcNow;
        var run = new ActionRun
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            PreviewId = preview.Id,
            ActorId = actor.PlatformUserId,
            TargetId = resource.Id,
            ActionCode = definition.Code,
            ActionVersion = McopConstants.AzureVmActionVersion,
            Status = "queued",
            IdempotencyKey = idempotencyKey,
            IntentHash = intentHash,
            CorrelationId = preview.CorrelationId,
            TargetResultsJson = Serialize(new[]
            {
                new TargetResultDto(
                    resource.Id,
                    "pendingExternal",
                    "De allowlisted ARM VM-operation staat in de wachtrij.",
                    [])
            }),
            ValidationJson = Serialize(new
            {
                state = "pending",
                assertion = $"powerState{char.ToUpperInvariant(definition.DesiredPowerState[0])}{definition.DesiredPowerState[1..]}"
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
            Provider = McopConstants.AzureProviderCode,
            OperationCode = McopConstants.AzureVmOperationCode,
            OperationVersion = McopConstants.AzureVmOperationVersion,
            ParametersJson = Serialize(new
            {
                actionCode = definition.Code,
                targetExternalId = resource.ExternalId,
                targetObjectType = resource.ObjectType,
                parameters,
                expectedProviderVersion = resource.ProviderVersion,
                actorId = actor.PlatformUserId
            }),
            IdempotencyKey = idempotencyKey,
            Attempts = 0,
            ProgressJson = Serialize(new { phase = "queued", percentage = 0 }),
            CorrelationId = run.CorrelationId,
            CreatedAt = now
        };
        var confirmation = new ActionConfirmation
        {
            Id = Guid.NewGuid(),
            PreviewId = preview.Id,
            ActorId = actor.PlatformUserId,
            Level = definition.Confirmation,
            EvidenceJson = Serialize(new
            {
                confirmed = true,
                fingerprint = request.Fingerprint,
                typedTextMatched = definition.Confirmation != "typed"
                    || ReadConfirmationString(request.Confirmation, "confirmationText")
                        == ReadConfirmationString(
                            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                                preview.ConfirmationJson,
                                JsonOptions) ?? [],
                            "confirmationText")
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
                        resource.Id,
                        run.CorrelationId,
                        $"{definition.Code} bevestigd.",
                        new
                        {
                            previewId = preview.Id,
                            actionRunId = run.Id,
                            definition.Confirmation,
                            subscriptionId = PropertyString(resource, "subscriptionId"),
                            environment = PropertyString(resource, "environment")
                        }),
                    CreateAudit(
                        session.Tenant.Id,
                        actor.PlatformUserId,
                        "ActionQueued",
                        resource.Id,
                        run.CorrelationId,
                        "Getypeerde ARM VM-operation queued.",
                        new
                        {
                            actionRunId = run.Id,
                            jobId = job.Id,
                            operationCode = job.OperationCode,
                            operationVersion = job.OperationVersion
                        })
                ]),
            cancellationToken);
        return MapRun(run);
    }

    private async Task RefreshAsync(
        SessionData session,
        ActorContext actor,
        ManagedObject resource,
        bool requireHealthy,
        CancellationToken cancellationToken)
    {
        var connection = await providerStore.GetProviderConnectionAsync(
            session.Tenant.Id,
            McopConstants.AzureProviderCode,
            cancellationToken)
            ?? throw Problem(409, "provider.notConfigured", "Azure niet geconfigureerd", "Configureer Azure.");
        if (requireHealthy && connection.Status != "connected")
        {
            throw Problem(409, "provider.unhealthy", "Azure niet gezond", "VM-writes zijn fail-closed zolang Azure niet connected is.");
        }

        if (connection.Status is "notConfigured" or "disabled" or "reauthenticationRequired" or "unavailable")
        {
            throw Problem(409, "provider.unavailable", "Azure niet beschikbaar", "Herstel de Azureprovider voor een ARM live refresh.");
        }

        var providerSession = await providerStore.GetProviderSessionAsync(
            session.Tenant.Id,
            connection.Id,
            actor.PlatformUserId,
            cancellationToken);
        var adapter = registry.GetRequired(McopConstants.AzureProviderCode) as IAzureProviderAdapter
            ?? throw Problem(409, "provider.azureUnsupported", "Azureadapter ontbreekt", "De provider ondersteunt geen VM-operations.");
        ProviderInventoryObject? refreshed;
        try
        {
            refreshed = await adapter.RefreshObjectAsync(
                new ProviderAdapterContext(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    session.Tenant.ExternalTenantId,
                    connection,
                    providerSession),
                resource.ExternalId,
                resource.ObjectType,
                cancellationToken);
        }
        catch (ProviderIdentityActionException exception)
        {
            throw Problem(409, $"provider.{exception.Code}", "ARM live refresh mislukt", exception.SafeMessage);
        }

        if (refreshed is null)
        {
            throw Problem(404, "azure.resourceNotFoundLive", "Azure-resource niet gevonden", "De VM bestaat niet meer bij Azure.");
        }

        await identityStore.UpsertLiveObjectAsync(
            session.Tenant.Id,
            McopConstants.AzureProviderCode,
            refreshed,
            clock.UtcNow,
            cancellationToken);
    }

    private async Task<AzureEvaluation> EvaluateAsync(
        SessionData session,
        ActorContext actor,
        AzureActionDefinition definition,
        ManagedObject resource,
        IReadOnlyList<IdentityRelationshipData> relationships,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var capability = await coreStore.GetCapabilityAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            McopConstants.AzureVmOperateCapability,
            cancellationToken);
        if (capability?.Availability is not ("available" or "readOnly"))
        {
            return Block(
                capability?.ReasonCode ?? "capabilityUnavailable",
                capability?.Explanation ?? "De Azure VM-capability ontbreekt.",
                warnings);
        }

        var protection = await coreStore.GetProtectionLevelAsync(
            session.Tenant.Id,
            resource.Id,
            definition.Code,
            cancellationToken);
        var protectedObject = ProtectedObjectPolicy.Evaluate(protection, bulk: false);
        warnings.AddRange(protectedObject.Warnings);
        if (protectedObject.Blocked)
        {
            return Block("protectedObject", $"De Azure-resource is beschermd ({protection}).", warnings);
        }

        var environment = PropertyString(resource, "environment") ?? "unknown";
        if (environment == "production")
        {
            warnings.Add("Productie-impact: bevestig exacte VM en omgeving; controleer alle bekende afhankelijkheden.");
        }
        else if (environment == "unknown")
        {
            warnings.Add("De omgeving is onbekend en wordt conservatief als productie-impact behandeld.");
        }

        var dependencies = relationships
            .Where(item => item.Relationship.RelationshipType == "DEPENDS_ON")
            .ToArray();
        if (dependencies.Length == 0)
        {
            warnings.Add("Afhankelijkheidsdekking is leeg of onbekend; dit is geen bewijs dat de VM geïsoleerd is.");
        }
        else if (dependencies.Any(item => item.Relationship.Coverage != "complete"))
        {
            warnings.Add("Afhankelijkheidsdekking is gedeeltelijk; beoordeel de getoonde relaties vóór uitvoering.");
        }

        var powerState = PropertyString(resource, "powerState") ?? "unknown";
        if (definition.Code == McopConstants.RestartAzureVmActionCode
            && powerState != "running")
        {
            return Block(
                "azure.vmNotRunning",
                "Een restart vereist een live PowerState/running.",
                warnings);
        }

        var noOp = definition.Code switch
        {
            McopConstants.StartAzureVmActionCode => powerState == "running",
            McopConstants.DeallocateAzureVmActionCode => powerState == "deallocated",
            _ => false
        };
        return new AzureEvaluation(false, null, null, warnings, noOp);
    }

    private static IReadOnlyDictionary<string, object?> NormalizeParameters(
        IReadOnlyDictionary<string, JsonElement> input,
        ManagedObject resource)
    {
        var allowed = new[] { "subscriptionId", "reason" };
        var unknown = input.Keys.FirstOrDefault(item => !allowed.Contains(item, StringComparer.Ordinal));
        if (unknown is not null)
        {
            throw Problem(400, "action.parameterUnsupported", "Parameter niet ondersteund", $"Parameter {unknown} staat niet in het Azure VM-contract.");
        }

        var subscriptionId = RequiredString(input, "subscriptionId", 36, 36);
        if (!Guid.TryParse(subscriptionId, out _))
        {
            throw Problem(400, "action.subscriptionIdInvalid", "Subscription ongeldig", "Gebruik de expliciete Azure subscription-id.");
        }

        EnsureSubscription(resource, subscriptionId);
        return new Dictionary<string, object?>
        {
            ["subscriptionId"] = subscriptionId,
            ["reason"] = RequiredString(input, "reason", 5, 500)
        };
    }

    private static void EnsureSubscription(ManagedObject resource, string subscriptionId)
    {
        var expected = PropertyString(resource, "subscriptionId");
        if (!string.Equals(expected, subscriptionId, StringComparison.OrdinalIgnoreCase)
            || !resource.ExternalId.StartsWith(
                $"/subscriptions/{subscriptionId}/",
                StringComparison.OrdinalIgnoreCase))
        {
            throw Problem(
                409,
                "azure.subscriptionMismatch",
                "Subscriptioncontext gewijzigd",
                "De expliciete subscriptioncontext komt niet overeen met het resource-id.");
        }
    }

    private async Task<SessionData> SessionAsync(CancellationToken cancellationToken) =>
        await coreStore.GetSessionAsync(actorAccessor.Current.PlatformUserId, cancellationToken);

    private static CapabilityEvidence RequireReadCapability(SessionData session)
    {
        var capability = session.Capabilities.SingleOrDefault(
            item => item.Code == McopConstants.AzureResourceReadCapability);
        if (capability?.Availability is not ("available" or "readOnly"))
        {
            throw Problem(
                403,
                capability?.ReasonCode ?? "capabilityUnavailable",
                "Azure-inventory niet beschikbaar",
                capability?.Explanation ?? "De Azure read-capability ontbreekt.");
        }

        return capability;
    }

    private async Task<ManagedObject> RequiredAzureResourceAsync(
        Guid tenantId,
        Guid resourceId,
        CancellationToken cancellationToken)
    {
        var resource = await coreStore.GetObjectAsync(tenantId, resourceId, cancellationToken)
            ?? throw Problem(404, "azure.resourceNotFound", "Azure-resource niet gevonden", "De resource bestaat niet in de actieve tenant.");
        if (!resource.ObjectType.StartsWith("azure.", StringComparison.Ordinal)
            || resource.DeletedAt is not null)
        {
            throw Problem(400, "azure.targetTypeInvalid", "Ongeldig Azure-doeltype", "Gebruik een actieve Azure-resource.");
        }

        return resource;
    }

    private async Task<ManagedObject> RequiredVirtualMachineAsync(
        Guid tenantId,
        Guid resourceId,
        CancellationToken cancellationToken)
    {
        var resource = await RequiredAzureResourceAsync(tenantId, resourceId, cancellationToken);
        if (resource.ObjectType != "azure.virtualMachine")
        {
            throw Problem(400, "azure.vmTargetRequired", "VM vereist", "Deze action accepteert uitsluitend een Azure VM.");
        }

        return resource;
    }

    private static AzureActionDefinition RequiredDefinition(string code, int version)
    {
        if (version != McopConstants.AzureVmActionVersion
            || !Definitions.TryGetValue(code, out var definition))
        {
            throw Problem(400, "action.unsupported", "Actie niet ondersteund", "Gebruik ACT-AZVM-001, ACT-AZVM-002 of ACT-AZVM-003 versie 1.");
        }

        return definition;
    }

    private static ActionDefinitionSummaryDto MapDefinition(
        AzureActionDefinition definition,
        IReadOnlyList<CapabilityEvidence> capabilities)
    {
        var capability = capabilities.SingleOrDefault(
            item => item.Code == McopConstants.AzureVmOperateCapability);
        return new ActionDefinitionSummaryDto(
            definition.Code,
            McopConstants.AzureVmActionVersion,
            definition.Name,
            definition.Risk,
            capability?.Availability ?? "unavailable",
            capability?.Availability is "available" or "readOnly"
                ? null
                : capability?.Explanation ?? "De Azure VM-capability ontbreekt.");
    }

    private static AzureSubscriptionDto MapSubscription(ManagedObject item) =>
        new(
            item.Id,
            item.ExternalId,
            PropertyString(item, "subscriptionId") ?? string.Empty,
            item.DisplayName,
            item.Status,
            PropertyString(item, "environment") ?? "unknown",
            MapFreshness(item));

    private static AzureResourceSummaryDto MapSummary(ManagedObject item)
    {
        var properties = ParseProperties(item.PropertiesJson);
        return new AzureResourceSummaryDto(
            item.Id,
            item.ExternalId,
            item.DisplayName,
            item.ObjectType,
            PropertyString(properties, "resourceType") ?? item.ObjectType,
            PropertyString(properties, "subscriptionId") ?? string.Empty,
            PropertyString(properties, "subscriptionDisplayName") ?? string.Empty,
            PropertyString(properties, "resourceGroup") ?? string.Empty,
            PropertyString(properties, "location") ?? "global",
            PropertyString(properties, "environment") ?? "unknown",
            PropertyString(properties, "provisioningState") ?? "Unknown",
            PropertyString(properties, "powerState") ?? "notApplicable",
            PropertyDictionary(properties, "tags"),
            MapFreshness(item));
    }

    private static AzureRelationshipDto MapRelationship(IdentityRelationshipData item) =>
        new(
            item.Relationship.Id,
            item.Relationship.RelationshipType,
            item.Target.Id,
            item.Target.ExternalId,
            item.Target.DisplayName,
            item.Target.ObjectType,
            item.Relationship.Coverage,
            item.Relationship.CoverageReason);

    private static FreshnessDto CollectionFreshness(IReadOnlyList<ManagedObject> items) =>
        items.Count == 0
            ? new FreshnessDto("unknown", null, null, McopConstants.AzureProviderCode)
            : new FreshnessDto(
                items.All(item => item.FreshUntil > DateTimeOffset.UtcNow) ? "recent" : "stale",
                items.Min(item => item.CollectedAt),
                items.Min(item => item.FreshUntil),
                McopConstants.AzureProviderCode);

    private static FreshnessDto MapFreshness(ManagedObject item) =>
        new(
            item.FreshUntil > DateTimeOffset.UtcNow ? "recent" : "stale",
            item.CollectedAt,
            item.FreshUntil,
            McopConstants.AzureProviderCode);

    private static CapabilityDto? MapCapability(
        CapabilityEvidence? item,
        string? effectiveAvailability = null) =>
        item is null
            ? null
            : new CapabilityDto(
                item.Code,
                item.Provider,
                effectiveAvailability ?? item.Availability,
                item.ReasonCode,
                item.Explanation,
                JsonSerializer.Deserialize<string[]>(item.RequiredConditionsJson, JsonOptions) ?? [],
                item.CheckedAt,
                item.ValidUntil);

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
        AzureActionDefinition definition,
        IReadOnlyDictionary<string, JsonElement> confirmation,
        ActionPreview preview)
    {
        if (!confirmation.TryGetValue("confirmed", out var confirmed)
            || confirmed.ValueKind != JsonValueKind.True)
        {
            throw Problem(400, "confirmation.required", "Bevestiging vereist", "Bevestig de Azure VM-action expliciet.");
        }

        if (definition.Confirmation == "typed")
        {
            var expected = ReadConfirmationString(
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    preview.ConfirmationJson,
                    JsonOptions) ?? [],
                "confirmationText");
            if (!string.Equals(
                    ReadConfirmationString(confirmation, "confirmationText"),
                    expected,
                    StringComparison.Ordinal))
            {
                throw Problem(
                    400,
                    "confirmation.typedMismatch",
                    "Getypte bevestiging ongeldig",
                    "Typ exact de getoonde actie-, object- en omgevingsphrase.");
            }
        }
    }

    private static string Fingerprint(
        AzureActionDefinition definition,
        ManagedObject resource,
        IReadOnlyList<IdentityRelationshipData> relationships,
        IReadOnlyDictionary<string, object?> parameters) =>
        Hash(Serialize(new
        {
            definition.Code,
            resource.Id,
            resource.ExternalId,
            resource.ProviderVersion,
            resource.PropertiesJson,
            relationships = relationships
                .OrderBy(item => item.Relationship.RelationshipType, StringComparer.Ordinal)
                .ThenBy(item => item.Target.ExternalId, StringComparer.Ordinal)
                .Select(item => new
                {
                    item.Relationship.RelationshipType,
                    item.Relationship.Coverage,
                    item.Target.ExternalId,
                    item.Target.ProviderVersion
                }),
            parameters = parameters.OrderBy(item => item.Key, StringComparer.Ordinal)
        }));

    private static string TypedConfirmation(string actionCode, string displayName, string environment)
    {
        var verb = actionCode == McopConstants.DeallocateAzureVmActionCode
            ? "DEALLOCATE"
            : "RESTART";
        return $"{verb} {displayName.ToUpperInvariant()} IN {environment.ToUpperInvariant()}";
    }

    private static bool Matches(string? actual, string? expected) =>
        string.IsNullOrWhiteSpace(expected)
        || string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private static int ParseCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return 0;
        }

        try
        {
            var value = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            return int.TryParse(value, out var offset) && offset is >= 0 and <= 10_000
                ? offset
                : throw new FormatException();
        }
        catch (FormatException)
        {
            throw Problem(400, "pagination.cursorInvalid", "Cursor ongeldig", "Start de lijst opnieuw.");
        }
    }

    private static IReadOnlyDictionary<string, JsonElement> ParseProperties(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, JsonOptions)
        ?? new Dictionary<string, JsonElement>();

    private static string? PropertyString(ManagedObject item, string name) =>
        PropertyString(ParseProperties(item.PropertiesJson), name);

    private static string? PropertyString(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name) =>
        properties.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyDictionary<string, string> PropertyDictionary(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name) =>
        properties.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value.EnumerateObject()
                .Where(item => item.Value.ValueKind == JsonValueKind.String)
                .ToDictionary(
                    item => item.Name,
                    item => item.Value.GetString() ?? string.Empty,
                    StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>();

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
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(
            item => item.Name,
            item => JsonValue(item.Value),
            StringComparer.Ordinal),
        _ => value.Clone()
    };

    private static string StringValue(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value) ? value?.ToString() ?? string.Empty : string.Empty;

    private static string RequiredString(
        IReadOnlyDictionary<string, JsonElement> values,
        string name,
        int minimum,
        int maximum)
    {
        if (!values.TryGetValue(name, out var value)
            || value.ValueKind != JsonValueKind.String
            || value.GetString() is not { } text
            || text.Trim().Length < minimum
            || text.Trim().Length > maximum)
        {
            throw Problem(400, $"action.{name}Invalid", "Parameter ongeldig", $"{name} moet {minimum} tot {maximum} tekens bevatten.");
        }

        return text.Trim();
    }

    private static string? ReadConfirmationString(
        IReadOnlyDictionary<string, JsonElement> values,
        string name) =>
        values.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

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
            TargetType = "azure.virtualMachine",
            TargetId = targetId.ToString("D"),
            CorrelationId = correlationId,
            Classification = "internal",
            Summary = summary,
            PayloadJson = json,
            PayloadHash = Hash(json)
        };
    }

    private static AzureEvaluation Block(
        string code,
        string reason,
        IReadOnlyList<string> warnings) =>
        new(true, code, reason, warnings, false);

    private static bool FixedEquals(string left, string right) =>
        left.Length == right.Length
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(left),
            Encoding.UTF8.GetBytes(right));

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static McopProblemException Problem(
        int status,
        string code,
        string title,
        string detail) =>
        new(status, code, title, detail);

    private sealed record AzureActionDefinition(
        string Code,
        string Name,
        string Risk,
        string Reversibility,
        string Confirmation,
        string DesiredPowerState);

    private sealed record AzureEvaluation(
        bool Blocked,
        string? Code,
        string? Reason,
        IReadOnlyList<string> Warnings,
        bool NoOp);
}
