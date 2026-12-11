using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class M3IdentityService(
    IMcopStore coreStore,
    IIdentityStore identityStore,
    IProviderFoundationStore providerStore,
    IProviderRegistry registry,
    IActorContextAccessor actorAccessor,
    IClock clock,
    IWriteReadinessService writeReadiness,
    M1PlatformService m1Service)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Regex UsageLocationPattern = new("^[A-Z]{2}$", RegexOptions.CultureInvariant);
    private static readonly IReadOnlyList<IdentityActionDefinition> Definitions =
    [
        new(McopConstants.DisableUserActionCode, "Aanmelding blokkeren", "identity.user", "user.disable", "medium", "full", "standard", true),
        new(McopConstants.EnableUserActionCode, "Aanmelding activeren", "identity.user", "user.enable", "medium", "full", "standard", true),
        new(McopConstants.RevokeSessionsActionCode, "Sessies intrekken", "identity.user", "user.revokeSessions", "medium", "none", "standard", true),
        new(McopConstants.SetUsageLocationActionCode, "Gebruikslocatie instellen", "identity.user", "user.profile.manage", "low", "full", "standard", true),
        new(McopConstants.UpdateUserProfileActionCode, "Basisprofiel aanpassen", "identity.user", "user.profile.manage", "low", "full", "standard", true),
        new(McopConstants.AddGroupMemberActionCode, "Direct groepslid toevoegen", "identity.group", "group.member.manage", "medium", "full", "standard", true),
        new(McopConstants.RemoveGroupMemberActionCode, "Direct groepslid verwijderen", "identity.group", "group.member.manage", "medium", "full", "strong", true),
        new(McopConstants.SyncDeviceActionCode, "Device synchroniseren", "device.managed", McopConstants.DeviceSyncCapability, "low", "none", "standard", true),
        new(McopConstants.RestartDeviceActionCode, "Device herstarten", "device.managed", McopConstants.DeviceRestartCapability, "high", "none", "strong", true),
        new(McopConstants.RefreshObjectActionCode, "Object vernieuwen", "*", "object.refresh", "low", "none", "none", false)
    ];

    public Task<ObjectCollectionDto> ListUsersAsync(
        string? query,
        string? status,
        string? sourceOfAuthority,
        string? sort,
        string? cursor,
        int pageSize,
        CancellationToken cancellationToken) =>
        ListAsync(
            "identity.user",
            query,
            status,
            sourceOfAuthority,
            null,
            sort,
            cursor,
            pageSize,
            cancellationToken);

    public Task<ObjectCollectionDto> ListGroupsAsync(
        string? query,
        string? status,
        string? sourceOfAuthority,
        string? groupKind,
        string? sort,
        string? cursor,
        int pageSize,
        CancellationToken cancellationToken) =>
        ListAsync(
            "identity.group",
            query,
            status,
            sourceOfAuthority,
            groupKind,
            sort,
            cursor,
            pageSize,
            cancellationToken);

    public async Task<IdentityObjectDetailDto> GetIdentityObjectAsync(
        Guid objectId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var target = await coreStore.GetObjectAsync(session.Tenant.Id, objectId, cancellationToken)
            ?? throw Problem(404, "object.notFound", "Object niet gevonden", "Het object bestaat niet in de actieve tenant.");
        if (!ObjectReadAuthorization.CanRead(actor, session, target))
        {
            throw Problem(404, "object.notFound", "Object niet gevonden", "Het object bestaat niet in de actieve tenant.");
        }
        if (target.ObjectType is not ("identity.user" or "identity.group"))
        {
            throw Problem(400, "object.notIdentity", "Geen identityobject", "Gebruik een user- of groupobject.");
        }

        var relationships = await identityStore.ListRelationshipsAsync(
            session.Tenant.Id,
            target.Id,
            cancellationToken);
        var activity = await identityStore.ListObjectActivityAsync(
            session.Tenant.Id,
            target.Id,
            50,
            cancellationToken);
        var changes = await identityStore.ListObjectChangesAsync(
            session.Tenant.Id,
            target.Id,
            50,
            cancellationToken);
        var coverage = DeserializeStringDictionary(target.CoverageJson);
        var warnings = BuildWarnings(target, coverage, relationships);
        return new IdentityObjectDetailDto(
            MapDetail(target, session.Capabilities, warnings),
            ObjectReadAuthorization.ReadableRelationships(actor, session, relationships)
                .Select(MapRelationship)
                .ToArray(),
            await GetActionDefinitionsForTargetAsync(target, session, cancellationToken),
            activity.Select(MapAudit).ToArray(),
            changes.Select(MapChange).ToArray(),
            [],
            coverage);
    }

    public async Task<IReadOnlyList<ActionDefinitionSummaryDto>> ListActionDefinitionsAsync(
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        return Definitions
            .Where(definition => definition.TargetType == "*"
                ? TenantGrantAuthorization.Allows(session, "identity", "read")
                : TenantGrantAuthorization.AllowsObject(session, definition.TargetType))
            .Select(definition => MapDefinition(definition, session.Capabilities))
            .ToArray();
    }

    public Task<ActionPreviewDto> PreviewAsync(
        ActionPreviewRequest request,
        string correlationId,
        CancellationToken cancellationToken) =>
        PreviewCoreAsync(request, correlationId, useLegacyMockDisable: true, cancellationToken);

    public Task<ActionPreviewDto> PreviewTypedProviderAsync(
        ActionPreviewRequest request,
        string correlationId,
        CancellationToken cancellationToken) =>
        PreviewCoreAsync(request, correlationId, useLegacyMockDisable: false, cancellationToken);

    private async Task<ActionPreviewDto> PreviewCoreAsync(
        ActionPreviewRequest request,
        string correlationId,
        bool useLegacyMockDisable,
        CancellationToken cancellationToken)
    {
        await writeReadiness.EnsurePreviewAllowedAsync(request, cancellationToken);
        if (useLegacyMockDisable
            && request.ActionCode == McopConstants.DisableUserActionCode
            && await UsesLegacyMockDisablePathAsync(cancellationToken))
        {
            return await m1Service.PreviewDisableUserAsync(request, correlationId, cancellationToken);
        }

        var definition = RequiredDefinition(request.ActionCode, request.ActionVersion);
        if (request.TargetIds.Count != 1)
        {
            throw Problem(400, "action.singleTargetRequired", "Eén doelobject vereist", "Deze actie accepteert exact één doelobject.");
        }

        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        if (definition.IsWrite && session.Tenant.Mode == "read-only")
        {
            throw Problem(403, "mode.readOnly", "Read-onlymodus actief", "Schakel naar planning of change om een preview te maken.");
        }

        var target = await coreStore.GetObjectAsync(session.Tenant.Id, request.TargetIds[0], cancellationToken)
            ?? throw Problem(404, "object.notFound", "Object niet gevonden", "Het doelobject bestaat niet in deze tenant.");
        EnsureTargetType(definition, target);
        TenantGrantAuthorization.RequireObject(session, target.ObjectType, "plan");
        var parameters = NormalizeParameters(definition, request.Parameters);
        if (definition.Code == McopConstants.UpdateUserProfileActionCode
            && parameters.TryGetValue("managerObjectId", out var requestedManager)
            && requestedManager is not null)
        {
            var managerId = ToGuid(requestedManager);
            var manager = await coreStore.GetObjectAsync(session.Tenant.Id, managerId, cancellationToken)
                ?? throw Problem(404, "manager.notFound", "Manager niet gevonden", "De geselecteerde manager bestaat niet in deze tenant.");
            if (manager.ObjectType != "identity.user" || manager.DeletedAt is not null || manager.Id == target.Id)
            {
                throw Problem(409, "manager.invalid", "Manager ongeldig", "Selecteer een ander actief gebruikersobject uit de huidige tenant.");
            }
        }
        target = await RefreshTargetAsync(session, actor, target, cancellationToken);
        var relationships = await identityStore.ListRelationshipsAsync(
            session.Tenant.Id,
            target.Id,
            cancellationToken);
        var capabilityCode = CapabilityFor(definition, target, parameters);
        var capability = await coreStore.GetCapabilityAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            capabilityCode,
            cancellationToken);
        var protection = await coreStore.GetProtectionLevelAsync(
            session.Tenant.Id,
            target.Id,
            definition.Code,
            cancellationToken);
        var guardrail = EvaluateGuardrails(
            definition,
            target,
            relationships,
            capability,
            protection,
            actor,
            parameters,
            execution: false);
        var now = clock.UtcNow;
        var currentState = CurrentState(target, relationships, parameters);
        var proposedState = ProposedState(definition, target, parameters);
        var noOp = IsNoOp(definition, target, relationships, parameters);
        var impact = Impact(definition, target, relationships, parameters, noOp);
        var fingerprint = Fingerprint(definition, target, relationships, parameters);
        var confirmationLevel = EffectiveConfirmation(definition.Confirmation, protection);
        var preview = new ActionPreview
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActorId = actor.PlatformUserId,
            TargetId = target.Id,
            ActionCode = definition.Code,
            ActionVersion = 1,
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
                    ["sourceOfAuthority"] = target.SourceOfAuthority,
                    ["collectedAt"] = target.CollectedAt
                }
            }),
            CurrentStateJson = Serialize(currentState),
            ProposedStateJson = Serialize(proposedState),
            ImpactJson = Serialize(impact),
            GuardrailsJson = Serialize(new
            {
                blocked = guardrail.Blocked,
                blockCode = guardrail.Code,
                blockReason = guardrail.Reason,
                warnings = guardrail.Warnings
            }),
            Risk = definition.Risk,
            Reversibility = definition.Reversibility,
            ConfirmationJson = Serialize(new
            {
                level = guardrail.Blocked ? "blocked" : confirmationLevel,
                required = confirmationLevel != "none" && !guardrail.Blocked,
                buttonLabel = definition.Name,
                confirmationText = confirmationLevel == "strong" ? target.DisplayName : null
            }),
            Fingerprint = fingerprint,
            Status = guardrail.Blocked ? "blocked" : "ready",
            ProviderVersion = target.ProviderVersion,
            CorrelationId = correlationId,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(10)
        };
        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            guardrail.Blocked ? "ActionPreviewBlocked" : "ActionPreviewCreated",
            target.ObjectType,
            target.Id.ToString("D"),
            correlationId,
            guardrail.Blocked ? $"Preview voor {definition.Code} geblokkeerd." : $"Preview voor {definition.Code} aangemaakt.",
            new { previewId = preview.Id, actionCode = definition.Code, targetId = target.Id, preview.Status, guardrail.Code });
        await coreStore.SavePreviewAsync(preview, audit, cancellationToken);
        return MapPreview(preview);
    }

    public Task<ActionRunDto> ExecuteAsync(
        ActionRunCreate request,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ExecuteCoreAsync(request, idempotencyKey, useLegacyMockDisable: true, cancellationToken);

    public Task<ActionRunDto> ExecuteTypedProviderAsync(
        ActionRunCreate request,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ExecuteCoreAsync(request, idempotencyKey, useLegacyMockDisable: false, cancellationToken);

    private async Task<ActionRunDto> ExecuteCoreAsync(
        ActionRunCreate request,
        string idempotencyKey,
        bool useLegacyMockDisable,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var preview = await identityStore.GetActionPreviewAsync(session.Tenant.Id, request.PreviewId, cancellationToken)
            ?? throw Problem(404, "preview.notFound", "Preview niet gevonden", "Maak een nieuwe preview.");
        await writeReadiness.EnsureExecutionAllowedAsync(preview, cancellationToken);
        if (useLegacyMockDisable
            && preview.ActionCode == McopConstants.DisableUserActionCode
            && await UsesLegacyMockDisablePathAsync(cancellationToken))
        {
            return await m1Service.ExecuteDisableUserAsync(request, idempotencyKey, cancellationToken);
        }

        var definition = RequiredDefinition(preview.ActionCode, preview.ActionVersion);
        ValidateIdempotencyKey(idempotencyKey);
        var intentHash = Hash($"{preview.Id:D}\n{request.Fingerprint}");
        var existing = await coreStore.FindActionRunByIdempotencyAsync(
            session.Tenant.Id,
            idempotencyKey,
            cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.IntentHash, intentHash, StringComparison.Ordinal))
            {
                throw Problem(409, "idempotency.intentMismatch", "Idempotencyconflict", "Deze sleutel is al voor een andere actie-intentie gebruikt.");
            }

            return MapRun(existing);
        }

        if (preview.ActorId != actor.PlatformUserId)
        {
            throw Problem(403, "preview.actorMismatch", "Preview niet van deze actor", "Maak zelf een nieuwe preview.");
        }

        ValidateConfirmation(definition, request.Confirmation, preview);
        if (definition.IsWrite && session.Tenant.Mode != "change")
        {
            throw Problem(403, "mode.changeRequired", "Change-modus vereist", "Uitvoeren is alleen toegestaan in change-modus.");
        }

        if (preview.Status == "blocked")
        {
            await coreStore.RecordBlockedExecuteAsync(
                preview.Id,
                CreateAudit(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    "ProtectedActionBlocked",
                    null,
                    preview.TargetId.ToString("D"),
                    preview.CorrelationId,
                    "Uitvoering server-side door guardrails geblokkeerd.",
                    new { previewId = preview.Id, preview.ActionCode }),
                cancellationToken);
            throw Problem(409, "guardrail.blocked", "Actie geblokkeerd", "Deze preview is door een server-side guardrail geblokkeerd.");
        }

        if (preview.Status != "ready" || preview.ExpiresAt <= clock.UtcNow)
        {
            throw Problem(409, "preview.notReady", "Preview niet uitvoerbaar", "Maak een nieuwe preview.");
        }

        if (!FixedEquals(preview.Fingerprint, request.Fingerprint))
        {
            throw Problem(409, "preview.fingerprintMismatch", "Preview gewijzigd", "Maak een nieuwe preview.");
        }

        var target = await coreStore.GetObjectAsync(session.Tenant.Id, preview.TargetId, cancellationToken)
            ?? throw Problem(404, "object.notFound", "Object niet gevonden", "Het doelobject bestaat niet meer.");
        TenantGrantAuthorization.RequireObject(session, target.ObjectType, "execute");
        target = await RefreshTargetAsync(session, actor, target, cancellationToken);
        var relationships = await identityStore.ListRelationshipsAsync(session.Tenant.Id, target.Id, cancellationToken);
        var parameters = DeserializeObjectDictionary(preview.ParametersJson)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        var currentFingerprint = Fingerprint(definition, target, relationships, parameters);
        if (!FixedEquals(currentFingerprint, preview.Fingerprint))
        {
            await coreStore.MarkPreviewStaleAsync(
                preview.Id,
                CreateAudit(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    "ActionPreviewStale",
                    target.ObjectType,
                    target.Id.ToString("D"),
                    preview.CorrelationId,
                    "Uitvoering geblokkeerd omdat de live toestand na preview wijzigde.",
                    new { previewId = preview.Id, beforeProviderVersion = preview.ProviderVersion, currentProviderVersion = target.ProviderVersion }),
                cancellationToken);
            throw Problem(409, "preview.stale", "Preview is verouderd", "De live toestand veranderde. Controleer het verschil en maak een nieuwe preview.");
        }

        var capabilityCode = CapabilityFor(definition, target, parameters);
        var capability = await coreStore.GetCapabilityAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            capabilityCode,
            cancellationToken);
        var protection = await coreStore.GetProtectionLevelAsync(
            session.Tenant.Id,
            target.Id,
            definition.Code,
            cancellationToken);
        if (ProtectedObjectPolicy.Evaluate(protection, bulk: false).RequiresStrongConfirmation
            && PreviewConfirmationLevel(preview, definition.Confirmation) != "strong")
        {
            await coreStore.RecordBlockedExecuteAsync(
                preview.Id,
                CreateAudit(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    "ProtectedActionBlocked",
                    target.ObjectType,
                    target.Id.ToString("D"),
                    preview.CorrelationId,
                    "Beschermingsniveau wijzigde na preview; een nieuwe sterke bevestiging is vereist.",
                    new { previewId = preview.Id, protection }),
                cancellationToken);
            throw Problem(409, "protected.previewStale", "Nieuwe preview vereist", "De bescherming vereist nu een getypte bevestiging.");
        }
        var guardrail = EvaluateGuardrails(
            definition,
            target,
            relationships,
            capability,
            protection,
            actor,
            parameters,
            execution: true);
        if (guardrail.Blocked)
        {
            await coreStore.RecordBlockedExecuteAsync(
                preview.Id,
                CreateAudit(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    "ProtectedActionBlocked",
                    target.ObjectType,
                    target.Id.ToString("D"),
                    preview.CorrelationId,
                    guardrail.Reason ?? "Actie geblokkeerd.",
                    new { previewId = preview.Id, guardrail.Code }),
                cancellationToken);
            throw Problem(409, guardrail.Code ?? "guardrail.blocked", "Actie geblokkeerd", guardrail.Reason ?? "De guardrail blokkeert uitvoering.");
        }

        if (definition.Code is McopConstants.AddGroupMemberActionCode or McopConstants.RemoveGroupMemberActionCode)
        {
            var memberId = ReadGuid(parameters, "memberObjectId");
            var member = await coreStore.GetObjectAsync(session.Tenant.Id, memberId, cancellationToken)
                ?? throw Problem(404, "member.notFound", "Lid niet gevonden", "Het geselecteerde lid bestaat niet in deze tenant.");
            parameters["memberExternalId"] = member.ExternalId;
        }

        if (definition.Code == McopConstants.UpdateUserProfileActionCode
            && parameters.TryGetValue("managerObjectId", out var managerReference))
        {
            if (managerReference is null)
            {
                parameters["managerExternalId"] = null;
            }
            else
            {
                var managerId = ToGuid(managerReference);
                var manager = await coreStore.GetObjectAsync(session.Tenant.Id, managerId, cancellationToken)
                    ?? throw Problem(404, "manager.notFound", "Manager niet gevonden", "De geselecteerde manager bestaat niet meer in deze tenant.");
                if (manager.ObjectType != "identity.user" || manager.DeletedAt is not null || manager.Id == target.Id)
                {
                    throw Problem(409, "manager.invalid", "Manager ongeldig", "Selecteer een ander actief gebruikersobject uit de huidige tenant.");
                }

                parameters["managerExternalId"] = manager.ExternalId;
            }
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
            ActionVersion = 1,
            Status = "queued",
            IdempotencyKey = idempotencyKey,
            IntentHash = intentHash,
            CorrelationId = preview.CorrelationId,
            TargetResultsJson = Serialize(new[]
            {
                new TargetResultDto(target.Id, "pendingExternal", "De typed .NET-provideroperation staat in de wachtrij.", [])
            }),
            ValidationJson = Serialize(new { state = "pending", assertion = ValidationAssertion(definition) }),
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
            OperationCode = target.ObjectType == "device.managed"
                ? $"Graph.Device.{definition.Code}"
                : $"Graph.Identity.{definition.Code}",
            OperationVersion = 1,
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
                confirmed = confirmationLevel == "none" || ReadBoolean(request.Confirmation, "confirmed"),
                fingerprint = request.Fingerprint,
                strongTextMatched = confirmationLevel != "strong" || ReadString(request.Confirmation, "confirmationText") == target.DisplayName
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
                        target.ObjectType,
                        target.Id.ToString("D"),
                        run.CorrelationId,
                        $"{definition.Code} bevestigd.",
                        new { previewId = preview.Id, actionRunId = run.Id, confirmation = confirmationLevel }),
                    CreateAudit(
                        session.Tenant.Id,
                        actor.PlatformUserId,
                        "ActionQueued",
                        target.ObjectType,
                        target.Id.ToString("D"),
                        run.CorrelationId,
                        $"{definition.Code} als typed .NET-providerjob vastgelegd.",
                        new { previewId = preview.Id, actionRunId = run.Id, jobId = job.Id, job.OperationCode })
                ]),
            cancellationToken);
        return MapRun(run);
    }

    private async Task<ObjectCollectionDto> ListAsync(
        string objectType,
        string? query,
        string? status,
        string? sourceOfAuthority,
        string? groupKind,
        string? sort,
        string? cursor,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.RequireObject(session, objectType, "read");
        var capabilityCode = objectType == "identity.group" ? "group.members.read" : "user.read";
        var capability = session.Capabilities.SingleOrDefault(item => item.Code == capabilityCode);
        if (capability?.Availability is not ("available" or "readOnly"))
        {
            throw Problem(403, "capability.unavailable", "Inventaris niet beschikbaar", capability?.Explanation ?? "De read-capability ontbreekt.");
        }

        var offset = DecodeCursor(cursor);
        var data = await identityStore.ListIdentityObjectsAsync(
            session.Tenant.Id,
            objectType,
            Limit(query, 256),
            NormalizeFilter(status),
            NormalizeFilter(sourceOfAuthority),
            NormalizeFilter(groupKind),
            NormalizeSort(sort),
            offset,
            Math.Clamp(pageSize, 1, 200),
            cancellationToken);
        var freshness = data.Items.Count == 0
            ? new FreshnessDto("unknown", null, null, "inventory")
            : MapFreshness(data.Items.MinBy(item => item.FreshUntil)!);
        return new ObjectCollectionDto(
            data.Items.Select(MapSummary).ToArray(),
            new PageInfoDto(data.NextOffset is int next ? EncodeCursor(next) : null, data.Total),
            freshness,
            session.Capabilities.Select(MapCapability).ToArray());
    }

    /// <summary>
    /// Vernieuwt één object rechtstreeks bij de provider en levert de bijgewerkte
    /// projectie terug. Dit is de live refresh uit het productcontract: synchroon,
    /// zodat de aanroeper op verse gegevens kan besluiten in plaats van op een
    /// belofte. Providers zonder identity-live-refresh worden expliciet geweigerd.
    /// </summary>
    public async Task<ManagedObjectDetailDto> RefreshObjectAsync(
        Guid objectId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var target = await coreStore.GetObjectAsync(session.Tenant.Id, objectId, cancellationToken)
            ?? throw Problem(404, "object.notFound", "Object niet gevonden", "Het object bestaat niet in de actieve tenant.");
        if (!ObjectReadAuthorization.CanRead(actor, session, target))
        {
            throw Problem(404, "object.notFound", "Object niet gevonden", "Het object bestaat niet in de actieve tenant.");
        }

        var refreshed = await RefreshTargetAsync(session, actor, target, cancellationToken);
        return MapDetail(refreshed, session.Capabilities, []);
    }

    private async Task<ManagedObject> RefreshTargetAsync(
        SessionData session,
        ActorContext actor,
        ManagedObject target,
        CancellationToken cancellationToken)
    {
        var connection = await providerStore.GetProviderConnectionAsync(
            session.Tenant.Id,
            target.ProviderCode,
            cancellationToken)
            ?? throw Problem(503, "provider.notConfigured", "Provider niet gereed", "De providerverbinding ontbreekt.");
        if (connection.Status is not ("connected" or "degraded"))
        {
            throw Problem(503, "provider.unavailable", "Live provider niet beschikbaar", "Cached reads blijven beschikbaar, maar een veilige live refresh is vereist voor deze actie.");
        }

        var adapter = registry.GetRequired(target.ProviderCode) as IIdentityProviderAdapter
            ?? throw Problem(409, "provider.identityUnsupported", "Identityprovider niet beschikbaar", "Deze provider ondersteunt geen identity-live-refresh.");
        var providerSession = await providerStore.GetProviderSessionAsync(
            session.Tenant.Id,
            connection.Id,
            actor.PlatformUserId,
            cancellationToken);
        try
        {
            var refreshed = await adapter.RefreshObjectAsync(
                new ProviderAdapterContext(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    session.Tenant.ExternalTenantId,
                    connection,
                    providerSession),
                target.ExternalId,
                target.ObjectType,
                cancellationToken)
                ?? throw Problem(404, "provider.objectNotFound", "Providerobject niet gevonden", "Het object is mogelijk verwijderd; vernieuw de inventaris.");
            await identityStore.UpsertLiveObjectAsync(
                session.Tenant.Id,
                target.ProviderCode,
                refreshed,
                clock.UtcNow,
                cancellationToken);
            return await coreStore.GetObjectAsync(session.Tenant.Id, target.Id, cancellationToken)
                ?? throw new InvalidOperationException("Live refresh removed the target unexpectedly.");
        }
        catch (ProviderIdentityActionException error)
        {
            throw Problem(error.Retryable ? 503 : 409, $"provider.{error.Code}", "Live providercontrole mislukt", error.SafeMessage);
        }
    }

    private async Task<bool> UsesLegacyMockDisablePathAsync(CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var connection = await providerStore.GetProviderConnectionAsync(
            session.Tenant.Id,
            McopConstants.GraphProviderCode,
            cancellationToken);
        return connection?.AuthMode == "mock";
    }

    private async Task<IReadOnlyList<ActionDefinitionSummaryDto>> GetActionDefinitionsForTargetAsync(
        ManagedObject target,
        SessionData session,
        CancellationToken cancellationToken)
    {
        var results = new List<ActionDefinitionSummaryDto>();
        foreach (var definition in Definitions.Where(item => item.TargetType == "*" || item.TargetType == target.ObjectType))
        {
            var capabilityCode = CapabilityFor(definition, target);
            var capability = session.Capabilities.SingleOrDefault(item => item.Code == capabilityCode);
            var mapped = MapDefinition(definition, capability is null ? [] : [capability]);
            if (definition.IsWrite && target.SourceOfAuthority == "unknown")
            {
                mapped = mapped with
                {
                    Availability = "unavailable",
                    UnavailableReason = "De bron van waarheid is onbekend; writes zijn fail-closed geblokkeerd."
                };
            }

            if (target.ObjectType == "identity.group"
                && definition.Code is McopConstants.AddGroupMemberActionCode or McopConstants.RemoveGroupMemberActionCode
                && IsReadOnlyGroup(target))
            {
                mapped = mapped with
                {
                    Availability = "unavailable",
                    UnavailableReason = GroupReadOnlyReason(target)
                };
            }

            results.Add(mapped);
        }

        _ = cancellationToken;
        return results;
    }

    private static GuardrailResult EvaluateGuardrails(
        IdentityActionDefinition definition,
        ManagedObject target,
        IReadOnlyList<IdentityRelationshipData> relationships,
        CapabilityEvidence? capability,
        string? protection,
        ActorContext actor,
        IReadOnlyDictionary<string, object?> parameters,
        bool execution)
    {
        var warnings = new List<string>();
        if (capability?.Availability is not ("available" or "readOnly"))
        {
            return Block(capability?.ReasonCode ?? "capabilityUnavailable", capability?.Explanation ?? "De capability ontbreekt.", warnings);
        }

        if (execution && definition.IsWrite && capability.Availability != "available")
        {
            return Block(capability.ReasonCode ?? "capabilityReadOnly", capability.Explanation ?? "De capability is alleen-lezen.", warnings);
        }

        if (definition.IsWrite && !actor.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal))
        {
            return Block("authorization.role", "Cloud Administrator is vereist.", warnings);
        }

        if (definition.IsWrite)
        {
            var protectedObject = ProtectedObjectPolicy.Evaluate(protection, bulk: false);
            warnings.AddRange(protectedObject.Warnings);
            if (protectedObject.Blocked)
            {
                return Block("protected.object", $"Het object is beschermd met niveau {protection}.", warnings);
            }
        }

        if (definition.IsWrite
            && target.ExternalId == actor.DirectoryExternalId
            && definition.Code is McopConstants.DisableUserActionCode or McopConstants.EnableUserActionCode)
        {
            return Block("protected.currentActor", "De huidige actor kan de eigen aanmeldstatus niet wijzigen.", warnings);
        }

        if (definition.IsWrite && target.SourceOfAuthority == "unknown")
        {
            return Block("sourceOfAuthority.unknown", "De bron van waarheid is onbekend; de write is fail-closed geblokkeerd.", warnings);
        }

        if (definition.IsWrite && target.SourceOfAuthority == "hybridOnPremises")
        {
            return Block("sourceOfAuthority.hybrid", "Dit object wordt on-premises beheerd en is niet cloud-writeable.", warnings);
        }

        if (definition.IsWrite && target.SourceOfAuthority == "external")
        {
            return Block("sourceOfAuthority.external", "Dit externe object wordt niet door deze tenant beheerd.", warnings);
        }

        if (target.ObjectType == "identity.group"
            && definition.Code is McopConstants.AddGroupMemberActionCode or McopConstants.RemoveGroupMemberActionCode)
        {
            if (IsReadOnlyGroup(target))
            {
                return Block("group.readOnly", GroupReadOnlyReason(target), warnings);
            }

            var memberId = ReadGuid(parameters, "memberObjectId");
            if (memberId == target.Id)
            {
                return Block("group.membershipCycle", "Een groep kan geen direct lid van zichzelf worden.", warnings);
            }

            if (definition.Code == McopConstants.RemoveGroupMemberActionCode)
            {
                warnings.Add("Verwijderen kan indirecte toegang en group-based licensing beïnvloeden; M3 voert geen licentieremediation uit.");
            }
        }

        if (definition.Code == McopConstants.RestartDeviceActionCode)
        {
            warnings.Add("Een remote herstart kan actief werk onderbreken. Graphacceptatie bewijst niet dat het device de opdracht al heeft uitgevoerd.");
        }
        else if (definition.Code == McopConstants.SyncDeviceActionCode)
        {
            warnings.Add("Een syncopdracht is eventual. De provider kan de opdracht accepteren terwijl het device offline blijft.");
        }

        if (target.IsPrivileged)
        {
            warnings.Add("Dit object heeft privileged signalen; controleer impact en protected-objectbeleid.");
        }

        if (relationships.Any(item => item.Relationship.Coverage is "partial" or "unknown"))
        {
            warnings.Add("Relationshipimpact kan onvolledig zijn door partial of unknown providerdekking.");
        }

        return new GuardrailResult(false, null, null, warnings);
    }

    private static IReadOnlyDictionary<string, object?> NormalizeParameters(
        IdentityActionDefinition definition,
        IReadOnlyDictionary<string, JsonElement> raw)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (definition.IsWrite)
        {
            var reason = RequiredString(raw, "reason", 5, 500);
            values["reason"] = reason;
        }

        switch (definition.Code)
        {
            case McopConstants.SetUsageLocationActionCode:
                var usageLocation = RequiredString(raw, "usageLocation", 2, 2).ToUpperInvariant();
                if (!UsageLocationPattern.IsMatch(usageLocation))
                {
                    throw Problem(400, "action.usageLocationInvalid", "Gebruikslocatie ongeldig", "Gebruik een ISO-3166-1 alpha-2 landcode.");
                }

                values["usageLocation"] = usageLocation;
                break;
            case McopConstants.UpdateUserProfileActionCode:
                foreach (var field in new[] { "department", "jobTitle", "officeLocation" })
                {
                    if (raw.TryGetValue(field, out var value))
                    {
                        values[field] = value.ValueKind == JsonValueKind.Null
                            ? null
                            : ValidateOptionalString(value, field, 128);
                    }
                }

                if (raw.TryGetValue("managerObjectId", out var manager))
                {
                    values["managerObjectId"] = manager.ValueKind == JsonValueKind.Null ? null : manager.GetGuid();
                }

                if (values.Keys.All(item => item == "reason"))
                {
                    throw Problem(400, "action.profileFieldsRequired", "Profielvelden vereist", "Geef ten minste één goedgekeurd profielveld op.");
                }

                break;
            case McopConstants.AddGroupMemberActionCode:
            case McopConstants.RemoveGroupMemberActionCode:
                if (!raw.TryGetValue("memberObjectId", out var member) || member.ValueKind != JsonValueKind.String || !member.TryGetGuid(out var memberId))
                {
                    throw Problem(400, "action.memberRequired", "Groepslid vereist", "Selecteer een geldig tenantgescopet lidobject.");
                }

                values["memberObjectId"] = memberId;
                break;
        }

        var allowed = definition.Code switch
        {
            McopConstants.SetUsageLocationActionCode => new HashSet<string>(["reason", "usageLocation"], StringComparer.Ordinal),
            McopConstants.UpdateUserProfileActionCode => new HashSet<string>(["reason", "department", "jobTitle", "officeLocation", "managerObjectId"], StringComparer.Ordinal),
            McopConstants.AddGroupMemberActionCode or McopConstants.RemoveGroupMemberActionCode => new HashSet<string>(["reason", "memberObjectId"], StringComparer.Ordinal),
            McopConstants.RefreshObjectActionCode => new HashSet<string>(StringComparer.Ordinal),
            _ => new HashSet<string>(["reason"], StringComparer.Ordinal)
        };
        if (raw.Keys.Any(item => !allowed.Contains(item)))
        {
            throw Problem(400, "action.parametersUnsupported", "Parameter niet ondersteund", "De request bevat een veld buiten de geregistreerde actiondefinition.");
        }

        return values;
    }

    private static IReadOnlyDictionary<string, object?> CurrentState(
        ManagedObject target,
        IReadOnlyList<IdentityRelationshipData> relationships,
        IReadOnlyDictionary<string, object?> parameters)
    {
        var properties = DeserializeObjectDictionary(target.PropertiesJson);
        var state = new Dictionary<string, object?>
        {
            ["status"] = target.Status,
            ["accountEnabled"] = target.AccountEnabled,
            ["sourceOfAuthority"] = target.SourceOfAuthority,
            ["providerVersion"] = target.ProviderVersion
        };
        foreach (var property in new[]
        {
            "usageLocation",
            "department",
            "jobTitle",
            "officeLocation",
            "managerObjectId",
            "membershipType",
            "groupKind",
            "readOnly",
            "deviceName",
            "managementState",
            "lastSyncDateTime",
            "complianceState",
            "isEncrypted",
            "actionState",
            "lastRequestedAction",
            "physicalCompletion"
        })
        {
            if (properties.TryGetValue(property, out var value))
            {
                state[property] = JsonValue(value);
            }
        }

        if (parameters.TryGetValue("memberObjectId", out var member))
        {
            var memberId = ToGuid(member);
            state["directMembershipExists"] = relationships.Any(item =>
                item.Relationship.RelationshipType == "HAS_MEMBER"
                && item.Relationship.ProjectionType == "direct"
                && item.Target.Id == memberId);
        }

        return state;
    }

    private static IReadOnlyDictionary<string, object?> ProposedState(
        IdentityActionDefinition definition,
        ManagedObject target,
        IReadOnlyDictionary<string, object?> parameters) => definition.Code switch
        {
            McopConstants.DisableUserActionCode => new Dictionary<string, object?> { ["accountEnabled"] = false },
            McopConstants.EnableUserActionCode => new Dictionary<string, object?> { ["accountEnabled"] = true },
            McopConstants.RevokeSessionsActionCode => new Dictionary<string, object?> { ["sessions"] = "revocationAcceptedEventually" },
            McopConstants.SetUsageLocationActionCode => new Dictionary<string, object?> { ["usageLocation"] = parameters["usageLocation"] },
            McopConstants.UpdateUserProfileActionCode => parameters
                .Where(item => item.Key != "reason")
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal),
            McopConstants.AddGroupMemberActionCode => new Dictionary<string, object?> { ["directMemberObjectId"] = parameters["memberObjectId"], ["present"] = true },
            McopConstants.RemoveGroupMemberActionCode => new Dictionary<string, object?> { ["directMemberObjectId"] = parameters["memberObjectId"], ["present"] = false },
            McopConstants.SyncDeviceActionCode => new Dictionary<string, object?> { ["requestedAction"] = "syncDevice", ["completion"] = "pendingExternal" },
            McopConstants.RestartDeviceActionCode => new Dictionary<string, object?> { ["requestedAction"] = "rebootNow", ["completion"] = "pendingExternal" },
            _ => new Dictionary<string, object?> { ["freshness"] = "refreshed", ["targetId"] = target.Id }
        };

    private static bool IsNoOp(
        IdentityActionDefinition definition,
        ManagedObject target,
        IReadOnlyList<IdentityRelationshipData> relationships,
        IReadOnlyDictionary<string, object?> parameters)
    {
        var properties = DeserializeObjectDictionary(target.PropertiesJson);
        return definition.Code switch
        {
            McopConstants.DisableUserActionCode => !target.AccountEnabled,
            McopConstants.EnableUserActionCode => target.AccountEnabled,
            McopConstants.SetUsageLocationActionCode => StringValue(properties, "usageLocation") == parameters["usageLocation"]?.ToString(),
            McopConstants.UpdateUserProfileActionCode => parameters
                .Where(item => item.Key != "reason")
                .All(item => MatchesProfileValue(properties, item.Key, item.Value)),
            McopConstants.AddGroupMemberActionCode => HasDirectMembership(relationships, ReadGuid(parameters, "memberObjectId")),
            McopConstants.RemoveGroupMemberActionCode => !HasDirectMembership(relationships, ReadGuid(parameters, "memberObjectId")),
            McopConstants.SyncDeviceActionCode or McopConstants.RestartDeviceActionCode => false,
            McopConstants.RefreshObjectActionCode => true,
            _ => false
        };
    }

    private static bool MatchesProfileValue(
        IReadOnlyDictionary<string, object?> properties,
        string field,
        object? requested)
    {
        var current = JsonValue(properties.GetValueOrDefault(field));
        if (field != "managerObjectId")
        {
            return Equals(current, requested);
        }

        if (requested is null)
        {
            return current is null || string.IsNullOrWhiteSpace(current.ToString());
        }

        return Guid.TryParse(current?.ToString(), out var currentId)
            && currentId == ToGuid(requested);
    }

    private static IReadOnlyDictionary<string, object?> Impact(
        IdentityActionDefinition definition,
        ManagedObject target,
        IReadOnlyList<IdentityRelationshipData> relationships,
        IReadOnlyDictionary<string, object?> parameters,
        bool noOp)
    {
        var partial = relationships.Any(item => item.Relationship.Coverage is "partial" or "unknown");
        var result = new Dictionary<string, object?>
        {
            ["summary"] = noOp
                ? "De gewenste toestand bestaat al; uitvoering wordt een gecontroleerde no-op."
                : $"{definition.Name} wordt op één object uitgevoerd.",
            ["noOp"] = noOp,
            ["relationshipsChecked"] = true,
            ["relationshipCoverage"] = partial ? "partial" : "complete",
            ["impactMayBeIncomplete"] = partial,
            ["validationPlan"] = ValidationAssertion(definition)
        };
        if (definition.Code == McopConstants.RemoveGroupMemberActionCode)
        {
            var memberId = ReadGuid(parameters, "memberObjectId");
            result["directMembershipPresent"] = HasDirectMembership(relationships, memberId);
            result["indirectAccessMayRemain"] = true;
            result["groupBasedLicensingImpact"] = "possible-not-remediated-in-M3";
        }

        if (definition.Code == McopConstants.RevokeSessionsActionCode)
        {
            result["validationModel"] = "eventualPending";
            result["immediateSessionRemovalPromised"] = false;
        }
        else if (definition.Code is McopConstants.SyncDeviceActionCode or McopConstants.RestartDeviceActionCode)
        {
            result["validationModel"] = "eventualPending";
            result["providerAcknowledgementIsCompletion"] = false;
            result["physicalDeviceCompletion"] = "unknown";
            result["interruptionRisk"] = definition.Code == McopConstants.RestartDeviceActionCode
                ? "active work can be interrupted"
                : "low";
        }

        _ = target;
        return result;
    }

    private static string Fingerprint(
        IdentityActionDefinition definition,
        ManagedObject target,
        IReadOnlyList<IdentityRelationshipData> relationships,
        IReadOnlyDictionary<string, object?> parameters)
    {
        var normalizedParameters = parameters
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        var relevantRelationships = relationships
            .Select(item => new
            {
                item.Relationship.RelationshipType,
                item.Relationship.ProjectionType,
                item.Relationship.TargetObjectId,
                item.Relationship.Coverage,
                item.Relationship.DeletedAt
            })
            .OrderBy(item => item.RelationshipType, StringComparer.Ordinal)
            .ThenBy(item => item.ProjectionType, StringComparer.Ordinal)
            .ThenBy(item => item.TargetObjectId)
            .ToArray();
        return Hash(Serialize(new
        {
            definition.Code,
            target.Id,
            target.ExternalId,
            target.ObjectType,
            target.Status,
            target.SourceOfAuthority,
            target.AccountEnabled,
            target.ProviderVersion,
            target.PropertiesJson,
            normalizedParameters,
            relevantRelationships
        }));
    }

    private static bool IsReadOnlyGroup(ManagedObject target)
    {
        var properties = DeserializeObjectDictionary(target.PropertiesJson);
        return BooleanValue(properties, "readOnly")
            || StringValue(properties, "membershipType") == "dynamic"
            || target.SourceOfAuthority != "cloud"
            || StringValue(properties, "groupKind") is "distribution" or "mailEnabledSecurity";
    }

    private static string GroupReadOnlyReason(ManagedObject target)
    {
        var properties = DeserializeObjectDictionary(target.PropertiesJson);
        if (StringValue(properties, "membershipType") == "dynamic")
        {
            return "Dynamische groepslidmaatschappen worden door de membershipregel beheerd.";
        }

        if (target.SourceOfAuthority != "cloud")
        {
            return "Deze groep wordt niet als cloud-authoritative beheerd.";
        }

        return "Dit mail-enabled of distributiegroeptype is voor directe Graphlidwijzigingen alleen-lezen.";
    }

    private static IReadOnlyList<string> BuildWarnings(
        ManagedObject target,
        IReadOnlyDictionary<string, string> coverage,
        IReadOnlyList<IdentityRelationshipData> relationships)
    {
        var warnings = new List<string>();
        if (target.SourceOfAuthority == "unknown")
        {
            warnings.Add("De bron van waarheid is onbekend; relevante writes zijn fail-closed geblokkeerd.");
        }
        else if (target.SourceOfAuthority == "hybridOnPremises")
        {
            warnings.Add("Dit object wordt on-premises beheerd; cloud-controlled writes zijn beperkt.");
        }

        if (coverage.Values.Any(value => value is "partial" or "unknown")
            || relationships.Any(item => item.Relationship.Coverage is "partial" or "unknown"))
        {
            warnings.Add("Sommige relaties hebben partial of unknown dekking en mogen niet als afwezig worden geïnterpreteerd.");
        }

        if (target.FreshUntil <= DateTimeOffset.UtcNow)
        {
            warnings.Add("De gecachete inventaris is stale; voer een veilige live refresh uit vóór een write.");
        }

        return warnings;
    }

    private static void ValidateConfirmation(
        IdentityActionDefinition definition,
        IReadOnlyDictionary<string, JsonElement> confirmation,
        ActionPreview preview)
    {
        var confirmationLevel = PreviewConfirmationLevel(preview, definition.Confirmation);
        if (confirmationLevel == "none")
        {
            return;
        }

        if (!ReadBoolean(confirmation, "confirmed"))
        {
            throw Problem(400, "confirmation.required", "Bevestiging vereist", "Bevestig de actie expliciet.");
        }

        if (confirmationLevel == "strong")
        {
            var snapshot = DeserializeArray(preview.TargetSnapshotJson).FirstOrDefault();
            var expected = snapshot?.GetValueOrDefault("displayName")?.ToString();
            if (!string.Equals(ReadString(confirmation, "confirmationText"), expected, StringComparison.Ordinal))
            {
                throw Problem(400, "confirmation.strongMismatch", "Sterke bevestiging ongeldig", "Typ exact de getoonde objectnaam.");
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

    private static string CapabilityFor(
        IdentityActionDefinition definition,
        ManagedObject target,
        IReadOnlyDictionary<string, object?>? parameters = null) =>
        definition.Code == McopConstants.RefreshObjectActionCode && target.ObjectType == "identity.group"
            ? "group.members.read"
            : definition.Code == McopConstants.UpdateUserProfileActionCode
                && parameters?.ContainsKey("managerObjectId") == true
                ? "user.manager.manage"
                : definition.Capability;

    private static ActionDefinitionSummaryDto MapDefinition(
        IdentityActionDefinition definition,
        IReadOnlyList<CapabilityEvidence> capabilities)
    {
        var capability = capabilities.SingleOrDefault(item => item.Code == definition.Capability)
            ?? (definition.Code == McopConstants.RefreshObjectActionCode
                ? capabilities.FirstOrDefault(item => item.Code == "user.read")
                : null)
            ?? (capabilities.Count == 1 ? capabilities[0] : null);
        var available = capability?.Availability is "available" or "readOnly";
        return new ActionDefinitionSummaryDto(
            definition.Code,
            1,
            definition.Name,
            definition.Risk,
            available ? capability!.Availability : "unavailable",
            available ? capability?.Explanation : capability?.Explanation ?? "De capability is niet beschikbaar.");
    }

    private static IdentityActionDefinition RequiredDefinition(string code, int version)
    {
        if (version != 1 || Definitions.SingleOrDefault(item => item.Code == code) is not { } definition)
        {
            throw Problem(400, "action.unsupported", "Actie niet ondersteund", "Gebruik een geregistreerde typed actiondefinition versie 1.");
        }

        return definition;
    }

    private static void EnsureTargetType(IdentityActionDefinition definition, ManagedObject target)
    {
        if (definition.TargetType != "*" && definition.TargetType != target.ObjectType)
        {
            throw Problem(400, "action.targetType", "Ongeldig doeltype", $"{definition.Code} vereist {definition.TargetType}.");
        }
    }

    private static void ValidateIdempotencyKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length is < 16 or > 128)
        {
            throw Problem(400, "idempotency.invalid", "Ongeldige idempotency key", "Gebruik een unieke sleutel van 16 tot 128 tekens.");
        }
    }

    private static ManagedObjectSummaryDto MapSummary(ManagedObject item) =>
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
            MapFreshness(item));

    private static ManagedObjectDetailDto MapDetail(
        ManagedObject item,
        IReadOnlyList<CapabilityEvidence> capabilities,
        IReadOnlyList<string> warnings) =>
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
            MapFreshness(item),
            DeserializeObjectDictionary(item.PropertiesJson)
                .ToDictionary(pair => pair.Key, pair => JsonValue(pair.Value), StringComparer.Ordinal),
            capabilities.Select(MapCapability).ToArray(),
            warnings);

    private static RelationshipDto MapRelationship(IdentityRelationshipData data) =>
        new(
            data.Relationship.Id,
            data.Relationship.SourceObjectId,
            data.Relationship.TargetObjectId,
            data.Relationship.RelationshipType,
            data.Relationship.ProjectionType,
            data.Relationship.Coverage,
            data.Relationship.CoverageReason,
            data.Target.DisplayName,
            data.Target.ObjectType,
            new FreshnessDto(
                data.Relationship.FreshUntil > DateTimeOffset.UtcNow ? "recent" : "stale",
                data.Relationship.CollectedAt,
                data.Relationship.FreshUntil,
                data.Relationship.ProviderCode));

    private static FreshnessDto MapFreshness(ManagedObject item) =>
        new(
            item.FreshUntil > DateTimeOffset.UtcNow ? "recent" : "stale",
            item.CollectedAt,
            item.FreshUntil,
            item.ProviderCode);

    private static CapabilityDto MapCapability(CapabilityEvidence item) =>
        new(
            item.Code,
            item.Provider,
            item.Availability,
            item.ReasonCode,
            item.Explanation,
            DeserializeStrings(item.RequiredConditionsJson),
            item.CheckedAt,
            item.ValidUntil);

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
            string.Equals(item.PayloadHash, Hash(item.PayloadJson), StringComparison.OrdinalIgnoreCase)
                ? "valid"
                : "invalid");

    private static ChangeRecordDto MapChange(ChangeRecord item) =>
        new(
            item.Id,
            item.ActionCode,
            item.TargetObjectId,
            item.Risk,
            DeserializeObjectDictionary(item.BeforeStateJson).ToDictionary(pair => pair.Key, pair => JsonValue(pair.Value), StringComparer.Ordinal),
            DeserializeObjectDictionary(item.ProposedStateJson).ToDictionary(pair => pair.Key, pair => JsonValue(pair.Value), StringComparer.Ordinal),
            DeserializeObjectDictionary(item.AfterStateJson).ToDictionary(pair => pair.Key, pair => JsonValue(pair.Value), StringComparer.Ordinal),
            item.ExecutionResult,
            item.ValidationResult,
            item.CorrelationId,
            item.CreatedAt);

    private static ActionPreviewDto MapPreview(ActionPreview preview) =>
        new(
            preview.Id,
            preview.ActionCode,
            DeserializeArray(preview.TargetSnapshotJson),
            DeserializeObjectDictionary(preview.CurrentStateJson).ToDictionary(pair => pair.Key, pair => JsonValue(pair.Value), StringComparer.Ordinal),
            DeserializeObjectDictionary(preview.ProposedStateJson).ToDictionary(pair => pair.Key, pair => JsonValue(pair.Value), StringComparer.Ordinal),
            DeserializeObjectDictionary(preview.ImpactJson).ToDictionary(pair => pair.Key, pair => JsonValue(pair.Value), StringComparer.Ordinal),
            DeserializeObjectDictionary(preview.GuardrailsJson).ToDictionary(pair => pair.Key, pair => JsonValue(pair.Value), StringComparer.Ordinal),
            preview.Risk,
            preview.Reversibility,
            DeserializeObjectDictionary(preview.ConfirmationJson).ToDictionary(pair => pair.Key, pair => JsonValue(pair.Value), StringComparer.Ordinal),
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
            Deserialize<TargetResultDto[]>(run.TargetResultsJson) ?? [],
            DeserializeObjectDictionary(run.ValidationJson).ToDictionary(pair => pair.Key, pair => JsonValue(pair.Value), StringComparer.Ordinal),
            run.CorrelationId,
            run.CreatedAt,
            run.CompletedAt);

    private static AuditEvent CreateAudit(
        Guid tenantId,
        Guid? actorId,
        string eventType,
        string? targetType,
        string? targetId,
        string correlationId,
        string summary,
        object payload)
    {
        var payloadJson = Serialize(payload);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = actorId,
            OccurredAt = DateTimeOffset.UtcNow,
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

    private static string ValidationAssertion(IdentityActionDefinition definition) => definition.Code switch
    {
        McopConstants.DisableUserActionCode => "accountEnabled == false",
        McopConstants.EnableUserActionCode => "accountEnabled == true",
        McopConstants.RevokeSessionsActionCode => "providerAccepted; eventual propagation pending",
        McopConstants.SetUsageLocationActionCode => "usageLocation == requested",
        McopConstants.UpdateUserProfileActionCode => "requestedFieldsMatch",
        McopConstants.AddGroupMemberActionCode => "directMembershipExists",
        McopConstants.RemoveGroupMemberActionCode => "directMembershipAbsent",
        McopConstants.SyncDeviceActionCode => "providerAccepted; device sync completion pending",
        McopConstants.RestartDeviceActionCode => "providerAccepted; physical reboot completion pending",
        _ => "objectFreshnessUpdated"
    };

    private static GuardrailResult Block(string code, string reason, IReadOnlyList<string> warnings) =>
        new(true, code, reason, warnings);

    private static bool HasDirectMembership(IReadOnlyList<IdentityRelationshipData> relationships, Guid memberId) =>
        relationships.Any(item => item.Relationship.RelationshipType == "HAS_MEMBER"
            && item.Relationship.ProjectionType == "direct"
            && item.Relationship.TargetObjectId == memberId);

    private static string RequiredString(IReadOnlyDictionary<string, JsonElement> values, string name, int min, int max)
    {
        if (!values.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw Problem(400, "action.parameterRequired", "Parameter vereist", $"Veld {name} is vereist.");
        }

        var text = value.GetString()?.Trim() ?? string.Empty;
        if (text.Length < min || text.Length > max)
        {
            throw Problem(400, "action.parameterLength", "Parameterlengte ongeldig", $"Veld {name} moet {min} tot {max} tekens bevatten.");
        }

        return text;
    }

    private static string? ValidateOptionalString(JsonElement value, string name, int max)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw Problem(400, "action.parameterType", "Parametertype ongeldig", $"Veld {name} moet tekst of null zijn.");
        }

        var text = value.GetString()?.Trim();
        if (text?.Length > max)
        {
            throw Problem(400, "action.parameterLength", "Parameter te lang", $"Veld {name} mag maximaal {max} tekens bevatten.");
        }

        return text;
    }

    private static int DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return 0;
        }

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            return text.StartsWith("m3:", StringComparison.Ordinal)
                && int.TryParse(text[3..], out var offset)
                && offset >= 0
                ? offset
                : throw new FormatException();
        }
        catch (FormatException)
        {
            throw Problem(400, "paging.cursorInvalid", "Pagingcursor ongeldig", "Herstart de lijst vanaf de eerste pagina.");
        }
    }

    private static string EncodeCursor(int offset) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"m3:{offset}"))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string NormalizeSort(string? sort) => sort is "name-desc" or "freshness" or "status" ? sort : "name";
    private static string? NormalizeFilter(string? value) => string.IsNullOrWhiteSpace(value) ? null : Limit(value, 64);
    private static string? Limit(string? value, int max) => string.IsNullOrWhiteSpace(value) ? null : value.Trim()[..Math.Min(value.Trim().Length, max)];

    private static IReadOnlyDictionary<string, object?> DeserializeObjectDictionary(string json) =>
        Deserialize<Dictionary<string, object?>>(json) ?? new Dictionary<string, object?>();

    private static IReadOnlyDictionary<string, string> DeserializeStringDictionary(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.EnumerateObject()
                .Where(item => item.Value.ValueKind == JsonValueKind.String)
                .ToDictionary(item => item.Name, item => item.Value.GetString()!, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> DeserializeArray(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.EnumerateArray()
                .Select(item => (IReadOnlyDictionary<string, object?>)item.EnumerateObject()
                    .ToDictionary(property => property.Name, property => JsonValue(property.Value), StringComparer.Ordinal))
                .ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> DeserializeStrings(string json) => Deserialize<string[]>(json) ?? [];

    private static T? Deserialize<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static object? JsonValue(object? value) => value is JsonElement element ? JsonValue(element) : value;

    private static object? JsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.TryGetGuid(out var guid) ? guid : value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var number) ? number : value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        JsonValueKind.Array => value.EnumerateArray().Select(JsonValue).ToArray(),
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(item => item.Name, item => JsonValue(item.Value), StringComparer.Ordinal),
        _ => value.ToString()
    };

    private static string? StringValue(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value) ? JsonValue(value)?.ToString() : null;

    private static bool BooleanValue(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value) && JsonValue(value) is true;

    private static Guid ReadGuid(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value)
            ? ToGuid(value)
            : throw Problem(400, "action.parameterRequired", "Parameter vereist", $"Veld {name} ontbreekt.");

    private static Guid ToGuid(object? value)
    {
        if (value is Guid guid)
        {
            return guid;
        }

        var text = value is JsonElement element && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : value?.ToString();
        return Guid.TryParse(text, out var parsed)
            ? parsed
            : throw Problem(400, "action.parameterInvalid", "Parameter ongeldig", "Het object-id is geen UUID.");
    }

    private static bool ReadBoolean(IReadOnlyDictionary<string, JsonElement> values, string name) =>
        values.TryGetValue(name, out var value) && value.ValueKind is JsonValueKind.True;

    private static string? ReadString(IReadOnlyDictionary<string, JsonElement> values, string name) =>
        values.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool FixedEquals(string left, string right) =>
        left.Length == right.Length
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private static McopProblemException Problem(int status, string code, string title, string detail) =>
        new(status, code, title, detail);

    private sealed record IdentityActionDefinition(
        string Code,
        string Name,
        string TargetType,
        string Capability,
        string Risk,
        string Reversibility,
        string Confirmation,
        bool IsWrite);

    private sealed record GuardrailResult(
        bool Blocked,
        string? Code,
        string? Reason,
        IReadOnlyList<string> Warnings);
}
