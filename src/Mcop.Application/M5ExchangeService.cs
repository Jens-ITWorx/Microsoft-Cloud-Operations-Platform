using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class M5ExchangeService(
    IMcopStore coreStore,
    IIdentityStore identityStore,
    IProviderFoundationStore providerStore,
    IProviderRegistry registry,
    IActorContextAccessor actorAccessor,
    IWriteReadinessService writeReadiness,
    IClock clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, MailboxActionDefinition> Definitions =
        new Dictionary<string, MailboxActionDefinition>(StringComparer.Ordinal)
        {
            ["ACT-MBX-001"] = new("ACT-MBX-001", "Full Access toevoegen", McopConstants.MailboxDelegationManageCapability, "high", "full", "strong"),
            ["ACT-MBX-002"] = new("ACT-MBX-002", "Full Access verwijderen", McopConstants.MailboxDelegationManageCapability, "high", "full", "strong"),
            ["ACT-MBX-003"] = new("ACT-MBX-003", "Send As toevoegen", McopConstants.MailboxDelegationManageCapability, "high", "full", "strong"),
            ["ACT-MBX-004"] = new("ACT-MBX-004", "Send As verwijderen", McopConstants.MailboxDelegationManageCapability, "high", "full", "strong"),
            ["ACT-MBX-005"] = new("ACT-MBX-005", "Send on Behalf toevoegen", McopConstants.MailboxDelegationManageCapability, "high", "full", "strong"),
            ["ACT-MBX-006"] = new("ACT-MBX-006", "Send on Behalf verwijderen", McopConstants.MailboxDelegationManageCapability, "high", "full", "strong"),
            ["ACT-MBX-007"] = new("ACT-MBX-007", "Mailboxalias toevoegen", McopConstants.MailboxAliasManageCapability, "medium", "full", "standard"),
            ["ACT-MBX-008"] = new("ACT-MBX-008", "Mailboxalias verwijderen", McopConstants.MailboxAliasManageCapability, "medium", "full", "strong"),
            ["ACT-MBX-009"] = new("ACT-MBX-009", "Externe forwarding uitschakelen", McopConstants.MailboxForwardingManageCapability, "medium", "full", "standard"),
            ["ACT-MBX-010"] = new("ACT-MBX-010", "Omzetten naar gedeelde mailbox", McopConstants.MailboxTypeManageCapability, "high", "limited", "strong")
        };

    public async Task<MailboxCollectionDto> ListMailboxesAsync(
        string? query,
        string? mailboxType,
        bool? externalForwarding,
        string? cursor,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        var capability = RequireReadCapability(session);
        var providerConnection = await providerStore.GetProviderConnectionAsync(
            session.Tenant.Id,
            McopConstants.ExchangeProviderCode,
            cancellationToken);
        var effectiveReadAvailability = capability.Availability == "available"
            && providerConnection?.Status is not "connected"
                ? "readOnly"
                : capability.Availability;
        if (pageSize is < 1 or > 200)
        {
            throw Problem(400, "pagination.pageSizeInvalid", "Ongeldige paginagrootte", "Gebruik 1 tot 200.");
        }

        var offset = ParseCursor(cursor);
        var all = await identityStore.ListIdentityObjectsAsync(
            session.Tenant.Id,
            "exchange.mailbox",
            query,
            null,
            null,
            null,
            "name",
            0,
            10_000,
            cancellationToken);
        var filtered = all.Items.Where(item =>
            (string.IsNullOrWhiteSpace(mailboxType)
                || string.Equals(PropertyString(item, "mailboxType"), mailboxType, StringComparison.OrdinalIgnoreCase))
            && (!externalForwarding.HasValue
                || PropertyBool(item, "externalForwarding") == externalForwarding.Value))
            .ToArray();
        var page = filtered.Skip(offset).Take(pageSize).ToArray();
        var next = offset + page.Length < filtered.Length
            ? Convert.ToBase64String(Encoding.UTF8.GetBytes((offset + page.Length).ToString()))
            : null;
        return new MailboxCollectionDto(
            page.Select(MapSummary).ToArray(),
            new PageInfoDto(next, page.Length),
            CollectionFreshness(page),
            MapCapability(capability, effectiveReadAvailability),
            effectiveReadAvailability == "readOnly"
                ? ["Exchange is degraded of niet beschikbaar; deze lijst gebruikt uitsluitend tenantgebonden cachedata."]
                : ["Mailboxmetadata bevat geen berichtinhoud of automatische-antwoordteksten."]);
    }

    public async Task<MailboxDetailDto> GetMailboxAsync(
        Guid mailboxId,
        CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        _ = RequireReadCapability(session);
        var mailbox = await RequiredMailboxAsync(session.Tenant.Id, mailboxId, cancellationToken);
        var relationships = await identityStore.ListRelationshipsAsync(
            session.Tenant.Id,
            mailbox.Id,
            cancellationToken);
        var properties = ParseProperties(mailbox.PropertiesJson);
        var warnings = new List<string>();
        if (mailbox.FreshUntil <= clock.UtcNow)
        {
            warnings.Add("De mailboxsnapshot is stale; writes vereisen altijd een geslaagde live refresh.");
        }

        if (PropertyBool(mailbox, "externalForwarding"))
        {
            warnings.Add("Externe forwarding is actief. De bestemming is security-sensitive en blijft tenantgebonden.");
        }

        if (PropertyBool(mailbox, "litigationHoldEnabled")
            || PropertyLong(mailbox, "inPlaceHoldsCount") > 0
            || PropertyBool(mailbox, "retentionHoldEnabled"))
        {
            warnings.Add("Hold- of retentionevidence blokkeert automatische omzetting naar shared mailbox.");
        }

        return new MailboxDetailDto(
            MapSummary(mailbox),
            PropertyStrings(properties, "aliases"),
            new Dictionary<string, object?>
            {
                ["totalItemSizeBytes"] = PropertyLong(properties, "totalItemSizeBytes"),
                ["prohibitSendQuotaBytes"] = PropertyLong(properties, "prohibitSendQuotaBytes"),
                ["percentageUsed"] = QuotaPercentage(properties)
            },
            new Dictionary<string, object?>
            {
                ["status"] = PropertyString(properties, "archiveStatus"),
                ["totalItemSizeBytes"] = PropertyLong(properties, "archiveTotalItemSizeBytes"),
                ["litigationHoldEnabled"] = PropertyBool(properties, "litigationHoldEnabled"),
                ["inPlaceHoldsCount"] = PropertyLong(properties, "inPlaceHoldsCount"),
                ["retentionHoldEnabled"] = PropertyBool(properties, "retentionHoldEnabled")
            },
            new Dictionary<string, object?>
            {
                ["enabled"] = PropertyString(properties, "forwardingAddress") is not null
                    || PropertyString(properties, "forwardingSmtpAddress") is not null,
                ["external"] = PropertyBool(properties, "externalForwarding"),
                ["forwardingAddress"] = PropertyString(properties, "forwardingAddress"),
                ["forwardingSmtpAddress"] = PropertyString(properties, "forwardingSmtpAddress"),
                ["deliverToMailboxAndForward"] = PropertyBool(properties, "deliverToMailboxAndForward")
            },
            new Dictionary<string, object?>
            {
                ["state"] = PropertyString(properties, "automaticReplyState") ?? "Disabled",
                ["audience"] = PropertyString(properties, "automaticReplyAudience") ?? "InternalOnly",
                ["hasInternalMessage"] = PropertyBool(properties, "hasInternalReplyMessage"),
                ["hasExternalMessage"] = PropertyBool(properties, "hasExternalReplyMessage"),
                ["messageContentStored"] = false
            },
            ObjectReadAuthorization
                .ReadableRelationships(actorAccessor.Current, session, relationships)
                .Where(item => item.Relationship.RelationshipType.StartsWith("MAILBOX_", StringComparison.Ordinal))
                .Select(MapDelegation)
                .ToArray(),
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
            throw Problem(400, "action.singleTargetRequired", "Eén doelobject vereist", "Een mailboxactie accepteert exact één mailbox.");
        }

        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        if (session.Tenant.Mode == "read-only")
        {
            throw Problem(403, "mode.readOnly", "Read-onlymodus actief", "Schakel naar planning of change voor een mailboxpreview.");
        }

        var mailbox = await RequiredMailboxAsync(session.Tenant.Id, request.TargetIds[0], cancellationToken);
        await RefreshAsync(session, actor, mailbox, requireHealthy: false, cancellationToken);
        mailbox = await RequiredMailboxAsync(session.Tenant.Id, mailbox.Id, cancellationToken);
        var relations = await identityStore.ListRelationshipsAsync(session.Tenant.Id, mailbox.Id, cancellationToken);
        var parameters = await NormalizeParametersAsync(
            definition,
            request.Parameters,
            session.Tenant.Id,
            cancellationToken);
        var evaluation = await EvaluateAsync(
            session,
            actor,
            definition,
            mailbox,
            relations,
            parameters,
            cancellationToken);
        var current = CurrentState(mailbox, relations);
        var proposed = ProposedState(definition, parameters);
        var impact = Impact(definition, mailbox, relations, parameters, evaluation.NoOp);
        var fingerprint = Fingerprint(definition, mailbox, relations, parameters);
        var now = clock.UtcNow;
        var protection = await coreStore.GetProtectionLevelAsync(
            session.Tenant.Id,
            mailbox.Id,
            definition.Code,
            cancellationToken);
        var confirmationLevel = EffectiveConfirmation(definition.Confirmation, protection);
        var preview = new ActionPreview
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActorId = actor.PlatformUserId,
            TargetId = mailbox.Id,
            ActionCode = definition.Code,
            ActionVersion = McopConstants.MailboxActionVersion,
            ParametersJson = Serialize(parameters),
            TargetSnapshotJson = Serialize(new[]
            {
                new Dictionary<string, object?>
                {
                    ["id"] = mailbox.Id,
                    ["externalId"] = mailbox.ExternalId,
                    ["displayName"] = mailbox.DisplayName,
                    ["objectType"] = mailbox.ObjectType,
                    ["providerVersion"] = mailbox.ProviderVersion,
                    ["primarySmtpAddress"] = PropertyString(mailbox, "primarySmtpAddress")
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
                liveRefreshed = true,
                mailboxContentAccessed = false
            }),
            Risk = definition.Risk,
            Reversibility = definition.Reversibility,
            ConfirmationJson = Serialize(new
            {
                level = evaluation.Blocked ? "blocked" : confirmationLevel,
                required = !evaluation.Blocked,
                buttonLabel = definition.Name,
                confirmationText = confirmationLevel == "strong" ? mailbox.DisplayName : null
            }),
            Fingerprint = fingerprint,
            Status = evaluation.Blocked ? "blocked" : "ready",
            ProviderVersion = mailbox.ProviderVersion,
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
                mailbox.Id,
                correlationId,
                evaluation.Blocked
                    ? $"Mailboxpreview {definition.Code} is geblokkeerd."
                    : $"Mailboxpreview {definition.Code} is aangemaakt.",
                new
                {
                    previewId = preview.Id,
                    actionCode = definition.Code,
                    targetId = mailbox.Id,
                    preview.Status,
                    evaluation.Code,
                    mailboxContentAccessed = false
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
            ?? throw Problem(404, "preview.notFound", "Preview niet gevonden", "Maak een nieuwe mailboxpreview.");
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

        ValidateConfirmation(definition, request.Confirmation, preview);
        if (session.Tenant.Mode != "change")
        {
            throw Problem(403, "mode.changeRequired", "Change-modus vereist", "Mailboxwrites zijn uitsluitend toegestaan in change-modus.");
        }

        if (preview.Status != "ready" || preview.ExpiresAt <= clock.UtcNow)
        {
            throw Problem(409, "preview.notReady", "Preview niet uitvoerbaar", "Maak een nieuwe geldige preview.");
        }

        if (!FixedEquals(preview.Fingerprint, request.Fingerprint))
        {
            throw Problem(409, "preview.fingerprintMismatch", "Preview gewijzigd", "Maak een nieuwe preview.");
        }

        var mailbox = await RequiredMailboxAsync(session.Tenant.Id, preview.TargetId, cancellationToken);
        await RefreshAsync(session, actor, mailbox, requireHealthy: true, cancellationToken);
        mailbox = await RequiredMailboxAsync(session.Tenant.Id, preview.TargetId, cancellationToken);
        var relations = await identityStore.ListRelationshipsAsync(session.Tenant.Id, mailbox.Id, cancellationToken);
        var parameters = DeserializeDictionary(preview.ParametersJson);
        var currentFingerprint = Fingerprint(definition, mailbox, relations, parameters);
        if (!FixedEquals(currentFingerprint, preview.Fingerprint))
        {
            await coreStore.MarkPreviewStaleAsync(
                preview.Id,
                CreateAudit(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    "ActionPreviewStale",
                    mailbox.Id,
                    preview.CorrelationId,
                    "Mailboxuitvoering geblokkeerd omdat mailbox- of delegatiestate wijzigde.",
                    new { previewId = preview.Id, mailbox.ProviderVersion }),
                cancellationToken);
            throw Problem(409, "preview.stale", "Preview is verouderd", "De mailboxstate veranderde; maak een nieuwe preview.");
        }

        var protection = await coreStore.GetProtectionLevelAsync(
            session.Tenant.Id,
            mailbox.Id,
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

        var evaluation = await EvaluateAsync(
            session,
            actor,
            definition,
            mailbox,
            relations,
            parameters,
            cancellationToken);
        if (evaluation.Blocked)
        {
            await RecordBlockedAsync(preview, actor.PlatformUserId, evaluation.Reason ?? "Mailboxguardrail blokkeert uitvoering.", cancellationToken);
            throw Problem(409, evaluation.Code ?? "guardrail.blocked", "Actie geblokkeerd", evaluation.Reason ?? "De mailboxguardrail blokkeert uitvoering.");
        }

        var now = clock.UtcNow;
        var run = new ActionRun
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            PreviewId = preview.Id,
            ActorId = actor.PlatformUserId,
            TargetId = mailbox.Id,
            ActionCode = definition.Code,
            ActionVersion = McopConstants.MailboxActionVersion,
            Status = "queued",
            IdempotencyKey = idempotencyKey,
            IntentHash = intentHash,
            CorrelationId = preview.CorrelationId,
            TargetResultsJson = Serialize(new[]
            {
                new TargetResultDto(mailbox.Id, "pendingExternal", "De allowlisted Exchangeoperation staat in de wachtrij.", [])
            }),
            ValidationJson = Serialize(new { state = "pending", assertion = ValidationAssertion(definition.Code) }),
            CreatedAt = now
        };
        var job = new Job
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActionRunId = run.Id,
            JobType = "dotnetProviderOperation",
            Status = "queued",
            Provider = McopConstants.ExchangeProviderCode,
            OperationCode = McopConstants.ExchangeMailboxOperationCode,
            OperationVersion = McopConstants.ExchangeMailboxOperationVersion,
            ParametersJson = Serialize(new
            {
                actionCode = definition.Code,
                targetExternalId = mailbox.ExternalId,
                targetObjectType = mailbox.ObjectType,
                parameters,
                expectedProviderVersion = mailbox.ProviderVersion,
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
                    || ReadConfirmationString(request.Confirmation, "confirmationText") == mailbox.DisplayName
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
                        mailbox.Id,
                        run.CorrelationId,
                        $"{definition.Code} bevestigd.",
                        new { previewId = preview.Id, actionRunId = run.Id, definition.Confirmation }),
                    CreateAudit(
                        session.Tenant.Id,
                        actor.PlatformUserId,
                        "ActionQueued",
                        mailbox.Id,
                        run.CorrelationId,
                        "Getypeerde Exchangeoperation queued.",
                        new
                        {
                            actionRunId = run.Id,
                            jobId = job.Id,
                            operationCode = job.OperationCode,
                            mailboxContentAccessed = false
                        })
                ]),
            cancellationToken);
        return MapRun(run);
    }

    private async Task RefreshAsync(
        SessionData session,
        ActorContext actor,
        ManagedObject mailbox,
        bool requireHealthy,
        CancellationToken cancellationToken)
    {
        var connection = await providerStore.GetProviderConnectionAsync(
            session.Tenant.Id,
            McopConstants.ExchangeProviderCode,
            cancellationToken)
            ?? throw Problem(409, "provider.notConfigured", "Exchange niet geconfigureerd", "Configureer Exchange Online.");
        if (requireHealthy && connection.Status != "connected")
        {
            throw Problem(409, "provider.unhealthy", "Exchange niet gezond", "Mailboxwrites zijn fail-closed zolang Exchange niet connected is.");
        }

        if (connection.Status is "notConfigured" or "disabled" or "reauthenticationRequired" or "unavailable")
        {
            throw Problem(409, "provider.unavailable", "Exchange niet beschikbaar", "Herstel de Exchangeprovider voor een live refresh.");
        }

        var providerSession = await providerStore.GetProviderSessionAsync(
            session.Tenant.Id,
            connection.Id,
            actor.PlatformUserId,
            cancellationToken);
        var adapter = registry.GetRequired(McopConstants.ExchangeProviderCode) as IExchangeProviderAdapter
            ?? throw Problem(409, "provider.exchangeUnsupported", "Exchangeadapter ontbreekt", "De provider ondersteunt geen mailboxoperations.");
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
                mailbox.ExternalId,
                mailbox.ObjectType,
                cancellationToken);
        }
        catch (ProviderIdentityActionException exception)
        {
            throw Problem(409, $"provider.{exception.Code}", "Exchange refresh mislukt", exception.SafeMessage);
        }

        if (refreshed is null)
        {
            throw Problem(404, "mailbox.notFoundLive", "Mailbox niet gevonden", "De mailbox bestaat niet meer bij Exchange.");
        }

        await identityStore.UpsertLiveObjectAsync(
            session.Tenant.Id,
            McopConstants.ExchangeProviderCode,
            refreshed,
            clock.UtcNow,
            cancellationToken);
    }

    private async Task<MailboxEvaluation> EvaluateAsync(
        SessionData session,
        ActorContext actor,
        MailboxActionDefinition definition,
        ManagedObject mailbox,
        IReadOnlyList<IdentityRelationshipData> relations,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var capability = await coreStore.GetCapabilityAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            definition.Capability,
            cancellationToken);
        if (capability?.Availability is not ("available" or "readOnly"))
        {
            return Block(capability?.ReasonCode ?? "capabilityUnavailable", capability?.Explanation ?? "De mailboxcapability ontbreekt.", warnings);
        }

        var protection = await coreStore.GetProtectionLevelAsync(
            session.Tenant.Id,
            mailbox.Id,
            definition.Code,
            cancellationToken);
        var protectedObject = ProtectedObjectPolicy.Evaluate(protection, bulk: false);
        warnings.AddRange(protectedObject.Warnings);
        if (protectedObject.Blocked)
        {
            return Block("protectedObject", $"De mailbox is beschermd ({protection}).", warnings);
        }

        if (definition.Code == "ACT-MBX-010")
        {
            return Block(
                "mailbox.workflowRequired",
                "Omzetting naar shared mailbox is alleen uitvoerbaar vanuit een persistente geautoriseerde offboardingrun.",
                [
                    "De typed provideroperation en grootte-, archief-, hold- en licentiechecks zijn aanwezig; directe UI-uitvoering blijft geblokkeerd."
                ]);
        }

        if (definition.Code is "ACT-MBX-001" or "ACT-MBX-002" or "ACT-MBX-003" or "ACT-MBX-004" or "ACT-MBX-005" or "ACT-MBX-006")
        {
            var trustee = StringValue(parameters, "trusteeExternalId");
            var type = definition.Code is "ACT-MBX-001" or "ACT-MBX-002"
                ? "FULLACCESS"
                : definition.Code is "ACT-MBX-003" or "ACT-MBX-004"
                    ? "SENDAS"
                    : "SENDONBEHALF";
            var exists = relations.Any(item =>
                item.Relationship.RelationshipType == $"MAILBOX_{type}"
                && string.Equals(item.Target.ExternalId, trustee, StringComparison.OrdinalIgnoreCase));
            var add = definition.Code is "ACT-MBX-001" or "ACT-MBX-003" or "ACT-MBX-005";
            return new MailboxEvaluation(false, null, null, warnings, add ? exists : !exists);
        }

        if (definition.Code is "ACT-MBX-007" or "ACT-MBX-008")
        {
            var address = StringValue(parameters, "smtpAddress");
            var primary = PropertyString(mailbox, "primarySmtpAddress");
            if (definition.Code == "ACT-MBX-008"
                && string.Equals(address, primary, StringComparison.OrdinalIgnoreCase))
            {
                return Block("mailbox.primarySmtpRemovalBlocked", "De primary SMTP kan niet via aliasbeheer worden verwijderd.", warnings);
            }

            var aliases = PropertyStrings(ParseProperties(mailbox.PropertiesJson), "aliases");
            var exists = aliases.Contains(address, StringComparer.OrdinalIgnoreCase);
            return new MailboxEvaluation(false, null, null, warnings, definition.Code == "ACT-MBX-007" ? exists : !exists);
        }

        if (definition.Code == "ACT-MBX-009")
        {
            var noOp = !PropertyBool(mailbox, "externalForwarding")
                && PropertyString(mailbox, "forwardingAddress") is null
                && PropertyString(mailbox, "forwardingSmtpAddress") is null;
            warnings.Add("De vorige forwardingstate wordt in de preview vastgelegd; herstel vereist altijd een nieuwe expliciete actie.");
            return new MailboxEvaluation(false, null, null, warnings, noOp);
        }

        return new MailboxEvaluation(false, null, null, warnings, false);
    }

    private async Task<IReadOnlyDictionary<string, object?>> NormalizeParametersAsync(
        MailboxActionDefinition definition,
        IReadOnlyDictionary<string, JsonElement> input,
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var allowed = definition.Code switch
        {
            "ACT-MBX-001" => new[] { "trusteeExternalId", "autoMapping", "reason" },
            "ACT-MBX-002" or "ACT-MBX-003" or "ACT-MBX-004" or "ACT-MBX-005" or "ACT-MBX-006" =>
                ["trusteeExternalId", "reason"],
            "ACT-MBX-007" or "ACT-MBX-008" => ["smtpAddress", "reason"],
            _ => new[] { "reason" }
        };
        var unknown = input.Keys.FirstOrDefault(item => !allowed.Contains(item, StringComparer.Ordinal));
        if (unknown is not null)
        {
            throw Problem(400, "action.parameterUnsupported", "Parameter niet ondersteund", $"Parameter {unknown} staat niet in het mailboxcontract.");
        }

        var reason = RequiredString(input, "reason", 5, 500);
        var result = new Dictionary<string, object?>(StringComparer.Ordinal) { ["reason"] = reason };
        if (definition.Code is "ACT-MBX-001" or "ACT-MBX-002" or "ACT-MBX-003" or "ACT-MBX-004" or "ACT-MBX-005" or "ACT-MBX-006")
        {
            var trustee = RequiredString(input, "trusteeExternalId", 3, 256);
            var target = await ResolveTrusteeAsync(tenantId, trustee, cancellationToken)
                ?? throw Problem(400, "mailbox.trusteeNotFound", "Trustee niet gevonden", "Kies een tenantgebonden gebruiker of groep uit de inventaris.");
            result["trusteeExternalId"] = target.ExternalId;
            result["trusteeObjectType"] = target.ObjectType;
            result["autoMapping"] = definition.Code == "ACT-MBX-001"
                && input.TryGetValue("autoMapping", out var autoMapping)
                && autoMapping.ValueKind == JsonValueKind.True;
        }
        else if (definition.Code is "ACT-MBX-007" or "ACT-MBX-008")
        {
            var address = RequiredString(input, "smtpAddress", 3, 320).ToLowerInvariant();
            try
            {
                if (!string.Equals(new MailAddress(address).Address, address, StringComparison.OrdinalIgnoreCase))
                {
                    throw new FormatException();
                }
            }
            catch (FormatException)
            {
                throw Problem(400, "mailbox.smtpInvalid", "SMTP-adres ongeldig", "Gebruik één volledig SMTP-adres.");
            }

            result["smtpAddress"] = address;
        }

        return result;
    }

    private async Task<ManagedObject?> ResolveTrusteeAsync(
        Guid tenantId,
        string externalId,
        CancellationToken cancellationToken)
    {
        foreach (var type in new[] { "identity.user", "identity.group" })
        {
            var page = await identityStore.ListIdentityObjectsAsync(
                tenantId,
                type,
                externalId,
                null,
                null,
                null,
                "name",
                0,
                50,
                cancellationToken);
            var exact = page.Items.SingleOrDefault(item =>
                string.Equals(item.ExternalId, externalId, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return null;
    }

    private async Task<SessionData> SessionAsync(CancellationToken cancellationToken) =>
        await coreStore.GetSessionAsync(actorAccessor.Current.PlatformUserId, cancellationToken);

    private static CapabilityEvidence RequireReadCapability(SessionData session)
    {
        var capability = session.Capabilities.SingleOrDefault(item =>
            item.Code == McopConstants.MailboxReadCapability);
        if (capability?.Availability is not ("available" or "readOnly"))
        {
            throw Problem(403, "capability.unavailable", "Mailboxinventory niet beschikbaar", capability?.Explanation ?? "Exchange mailbox.read ontbreekt.");
        }

        return capability;
    }

    private async Task<ManagedObject> RequiredMailboxAsync(
        Guid tenantId,
        Guid mailboxId,
        CancellationToken cancellationToken)
    {
        var mailbox = await coreStore.GetObjectAsync(tenantId, mailboxId, cancellationToken)
            ?? throw Problem(404, "mailbox.notFound", "Mailbox niet gevonden", "De mailbox bestaat niet in de actieve tenant.");
        if (mailbox.ObjectType != "exchange.mailbox" || mailbox.DeletedAt is not null)
        {
            throw Problem(400, "action.targetType", "Ongeldig doeltype", "Mailboxacties vereisen een actieve Exchange-mailbox.");
        }

        return mailbox;
    }

    private static IReadOnlyDictionary<string, object?> CurrentState(
        ManagedObject mailbox,
        IReadOnlyList<IdentityRelationshipData> relations) =>
        new Dictionary<string, object?>
        {
            ["mailboxType"] = PropertyString(mailbox, "mailboxType"),
            ["primarySmtpAddress"] = PropertyString(mailbox, "primarySmtpAddress"),
            ["aliases"] = PropertyStrings(ParseProperties(mailbox.PropertiesJson), "aliases"),
            ["forwardingAddress"] = PropertyString(mailbox, "forwardingAddress"),
            ["forwardingSmtpAddress"] = PropertyString(mailbox, "forwardingSmtpAddress"),
            ["externalForwarding"] = PropertyBool(mailbox, "externalForwarding"),
            ["delegations"] = relations
                .Where(item => item.Relationship.RelationshipType.StartsWith("MAILBOX_", StringComparison.Ordinal))
                .Select(item => new
                {
                    item.Relationship.RelationshipType,
                    item.Relationship.ProjectionType,
                    item.Target.ExternalId
                }).ToArray()
        };

    private static IReadOnlyDictionary<string, object?> ProposedState(
        MailboxActionDefinition definition,
        IReadOnlyDictionary<string, object?> parameters) =>
        new Dictionary<string, object?>
        {
            ["actionCode"] = definition.Code,
            ["trusteeExternalId"] = StringValue(parameters, "trusteeExternalId"),
            ["smtpAddress"] = StringValue(parameters, "smtpAddress"),
            ["externalForwarding"] = definition.Code == "ACT-MBX-009" ? false : null,
            ["mailboxType"] = definition.Code == "ACT-MBX-010" ? "SharedMailbox" : null
        };

    private static IReadOnlyDictionary<string, object?> Impact(
        MailboxActionDefinition definition,
        ManagedObject mailbox,
        IReadOnlyList<IdentityRelationshipData> relations,
        IReadOnlyDictionary<string, object?> parameters,
        bool noOp) =>
        new Dictionary<string, object?>
        {
            ["summary"] = noOp
                ? "De gewenste mailboxstate bestaat al; uitvoering is idempotent."
                : definition.Name,
            ["noOp"] = noOp,
            ["delegationTypesRemainDistinct"] = true,
            ["directAndGroupProjectionPreserved"] = true,
            ["primarySmtpProtected"] = true,
            ["previousExternalForwardingCaptured"] = definition.Code == "ACT-MBX-009"
                ? PropertyString(mailbox, "forwardingSmtpAddress")
                : null,
            ["mailboxContentAccessed"] = false,
            ["relatedDelegationCount"] = relations.Count(item =>
                item.Relationship.RelationshipType.StartsWith("MAILBOX_", StringComparison.Ordinal)),
            ["reason"] = StringValue(parameters, "reason")
        };

    private static string Fingerprint(
        MailboxActionDefinition definition,
        ManagedObject mailbox,
        IReadOnlyList<IdentityRelationshipData> relations,
        IReadOnlyDictionary<string, object?> parameters) =>
        Hash(Serialize(new
        {
            definition.Code,
            mailbox.Id,
            mailbox.ExternalId,
            mailbox.ProviderVersion,
            mailbox.PropertiesJson,
            relationships = relations
                .Where(item => item.Relationship.RelationshipType.StartsWith("MAILBOX_", StringComparison.Ordinal))
                .OrderBy(item => item.Relationship.RelationshipType, StringComparer.Ordinal)
                .ThenBy(item => item.Target.ExternalId, StringComparer.Ordinal)
                .Select(item => new
                {
                    item.Relationship.RelationshipType,
                    item.Relationship.ProjectionType,
                    item.Target.ExternalId
                }),
            parameters = parameters.OrderBy(item => item.Key, StringComparer.Ordinal)
        }));

    private static MailboxActionDefinition RequiredDefinition(string code, int version)
    {
        if (version != McopConstants.MailboxActionVersion
            || !Definitions.TryGetValue(code, out var definition))
        {
            throw Problem(400, "action.unsupported", "Actie niet ondersteund", "Gebruik een ACT-MBX-001 tot en met ACT-MBX-010 versie 1.");
        }

        return definition;
    }

    private static ActionDefinitionSummaryDto MapDefinition(
        MailboxActionDefinition definition,
        IReadOnlyList<CapabilityEvidence> capabilities)
    {
        var capability = capabilities.SingleOrDefault(item => item.Code == definition.Capability);
        var workflowOnly = definition.Code == "ACT-MBX-010";
        return new ActionDefinitionSummaryDto(
            definition.Code,
            McopConstants.MailboxActionVersion,
            definition.Name,
            definition.Risk,
            workflowOnly ? "unavailable" : capability?.Availability ?? "unavailable",
            workflowOnly
                ? "Alleen beschikbaar als beveiligde stap binnen een persistente offboardingrun."
                : capability?.Availability is "available" or "readOnly"
                    ? null
                    : capability?.Explanation ?? "De Exchange-capability ontbreekt.");
    }

    private static MailboxSummaryDto MapSummary(ManagedObject item) =>
        new(
            item.Id,
            item.ExternalId,
            item.DisplayName,
            PropertyString(item, "mailboxType") ?? "Unknown",
            PropertyString(item, "primarySmtpAddress") ?? item.CanonicalName ?? string.Empty,
            PropertyLong(item, "totalItemSizeBytes"),
            PropertyLong(item, "prohibitSendQuotaBytes"),
            PropertyBool(item, "externalForwarding"),
            MapFreshness(item.CollectedAt, item.FreshUntil));

    private static MailboxDelegationDto MapDelegation(IdentityRelationshipData item) =>
        new(
            item.Relationship.Id,
            item.Relationship.RelationshipType["MAILBOX_".Length..] switch
            {
                "FULLACCESS" => "FullAccess",
                "SENDAS" => "SendAs",
                "SENDONBEHALF" => "SendOnBehalf",
                var value => value
            },
            item.Relationship.ProjectionType,
            item.Target.Id,
            item.Target.DisplayName,
            item.Target.ObjectType,
            item.Target.ExternalId,
            MapFreshness(item.Relationship.CollectedAt, item.Relationship.FreshUntil));

    private static FreshnessDto CollectionFreshness(IReadOnlyList<ManagedObject> items) =>
        items.Count == 0
            ? new FreshnessDto("unknown", null, null, McopConstants.ExchangeProviderCode)
            : MapFreshness(items.Min(item => item.CollectedAt), items.Min(item => item.FreshUntil));

    private static FreshnessDto MapFreshness(DateTimeOffset? collectedAt, DateTimeOffset? freshUntil) =>
        new(
            collectedAt is null ? "unknown" : freshUntil > DateTimeOffset.UtcNow ? "recent" : "stale",
            collectedAt,
            freshUntil,
            McopConstants.ExchangeProviderCode);

    private static CapabilityDto? MapCapability(
        CapabilityEvidence? item,
        string? availabilityOverride = null) =>
        item is null
            ? null
            : new CapabilityDto(
                item.Code,
                item.Provider,
                availabilityOverride ?? item.Availability,
                availabilityOverride == "readOnly" && item.Availability == "available"
                    ? "providerDegradedCachedRead"
                    : item.ReasonCode,
                availabilityOverride == "readOnly" && item.Availability == "available"
                    ? "De provider is niet volledig connected; uitsluitend tenantgebonden cachedata blijft beschikbaar."
                    : item.Explanation,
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
        MailboxActionDefinition definition,
        IReadOnlyDictionary<string, JsonElement> confirmation,
        ActionPreview preview)
    {
        if (!confirmation.TryGetValue("confirmed", out var confirmed)
            || confirmed.ValueKind != JsonValueKind.True)
        {
            throw Problem(400, "confirmation.required", "Bevestiging vereist", "Bevestig de mailboxactie expliciet.");
        }

        var confirmationLevel = PreviewConfirmationLevel(preview, definition.Confirmation);
        if (confirmationLevel == "strong")
        {
            var expected = DeserializeDictionaries(preview.TargetSnapshotJson)
                .First().GetValueOrDefault("displayName")?.ToString();
            if (!string.Equals(ReadConfirmationString(confirmation, "confirmationText"), expected, StringComparison.Ordinal))
            {
                throw Problem(400, "confirmation.strongMismatch", "Sterke bevestiging ongeldig", "Typ exact de getoonde mailboxnaam.");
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

    private static string ValidationAssertion(string code) => code switch
    {
        "ACT-MBX-001" => "fullAccessPermissionExists",
        "ACT-MBX-002" => "fullAccessPermissionAbsent",
        "ACT-MBX-003" => "sendAsExists",
        "ACT-MBX-004" => "sendAsAbsent",
        "ACT-MBX-005" => "sendOnBehalfExists",
        "ACT-MBX-006" => "sendOnBehalfAbsent",
        "ACT-MBX-007" => "aliasExists",
        "ACT-MBX-008" => "aliasAbsent",
        "ACT-MBX-009" => "forwardingDisabled",
        _ => "mailboxTypeShared"
    };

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

    private static bool PropertyBool(ManagedObject item, string name) =>
        PropertyBool(ParseProperties(item.PropertiesJson), name);

    private static bool PropertyBool(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name) =>
        properties.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static long? PropertyLong(ManagedObject item, string name) =>
        PropertyLong(ParseProperties(item.PropertiesJson), name);

    private static long? PropertyLong(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name) =>
        properties.TryGetValue(name, out var value) && value.TryGetInt64(out var result)
            ? result
            : null;

    private static IReadOnlyList<string> PropertyStrings(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name) =>
        properties.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];

    private static double? QuotaPercentage(IReadOnlyDictionary<string, JsonElement> properties)
    {
        var used = PropertyLong(properties, "totalItemSizeBytes");
        var quota = PropertyLong(properties, "prohibitSendQuotaBytes");
        return used.HasValue && quota is > 0
            ? Math.Round(used.Value * 100d / quota.Value, 2)
            : null;
    }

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

    private static string StringValue(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value) ? value?.ToString() ?? string.Empty : string.Empty;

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
            TargetType = "exchange.mailbox",
            TargetId = targetId.ToString("D"),
            CorrelationId = correlationId,
            Classification = "internal",
            Summary = summary,
            PayloadJson = json,
            PayloadHash = Hash(json)
        };
    }

    private static MailboxEvaluation Block(string code, string reason, IReadOnlyList<string> warnings) =>
        new(true, code, reason, warnings, false);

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

    private sealed record MailboxActionDefinition(
        string Code,
        string Name,
        string Capability,
        string Risk,
        string Reversibility,
        string Confirmation);

    private sealed record MailboxEvaluation(
        bool Blocked,
        string? Code,
        string? Reason,
        IReadOnlyList<string> Warnings,
        bool NoOp);
}
