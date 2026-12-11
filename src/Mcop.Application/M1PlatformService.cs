using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class M1PlatformService(
    IMcopStore store,
    IIdentityStore identityStore,
    IActorContextAccessor actorAccessor,
    IClock clock,
    ICapabilityRefreshService capabilityRefresh)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<SessionContextDto> GetSessionAsync(CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var data = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        return new SessionContextDto(
            new ActorDto(data.User.Id, data.User.DisplayName, data.User.Email),
            MapTenant(data.Tenant),
            actor.Roles,
            data.Capabilities.Select(MapCapability).ToArray(),
            string.Equals(actor.AuthenticationMethod, "demo", StringComparison.OrdinalIgnoreCase));
    }

    public async Task<TenantContextDto> GetContextAsync(CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var tenant = await store.GetTenantAsync(
            (await store.GetSessionAsync(actor.PlatformUserId, cancellationToken)).Tenant.Id,
            cancellationToken);
        return MapTenant(tenant);
    }

    public async Task<TenantContextDto> SetModeAsync(
        OperatingModeRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        EnsureRole(actor, McopConstants.CloudAdministratorRole, "Platform Administrator");

        var allowed = new[] { "read-only", "planning", "change" };
        if (!allowed.Contains(request.Mode, StringComparer.Ordinal))
        {
            throw Problem(400, "mode.invalid", "Ongeldige modus", "Kies read-only, planning of change.");
        }

        if (request.Mode == "change" && string.IsNullOrWhiteSpace(request.Reason))
        {
            throw Problem(
                400,
                "mode.reasonRequired",
                "Reden vereist",
                "Geef aan waarom de wijzigingsmodus nodig is.");
        }

        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "configuration", "execute");
        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "OperatingModeChanged",
            "platform.tenant",
            session.Tenant.Id.ToString("D"),
            correlationId,
            $"Werkmodus gewijzigd van {session.Tenant.Mode} naar {request.Mode}.",
            new { before = session.Tenant.Mode, after = request.Mode, reason = request.Reason });

        await store.SetModeAsync(session.Tenant.Id, request.Mode, audit, cancellationToken);
        await capabilityRefresh.RefreshAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            actor.Roles,
            request.Mode,
            cancellationToken);
        return MapTenant(await store.GetTenantAsync(session.Tenant.Id, cancellationToken));
    }

    public async Task<ObjectCollectionDto> SearchAsync(
        string query,
        int pageSize,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length > 256)
        {
            throw Problem(400, "search.invalidQuery", "Ongeldige zoekopdracht", "Gebruik 1 tot 256 tekens.");
        }

        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var objects = await store.SearchAsync(
            session.Tenant.Id,
            query.Trim(),
            Math.Clamp(pageSize, 1, 200),
            cancellationToken);
        var authorizedObjects = objects
            .Where(item => ObjectReadAuthorization.CanRead(actor, session, item))
            .ToArray();

        var freshness = authorizedObjects.Length == 0
            ? new FreshnessDto("unknown", null, null, "mock")
            : MapFreshness(authorizedObjects.MinBy(item => item.FreshUntil)!);

        return new ObjectCollectionDto(
            authorizedObjects.Select(MapSummary).ToArray(),
            new PageInfoDto(null, authorizedObjects.Length),
            freshness,
            session.Capabilities.Select(MapCapability).ToArray());
    }

    public async Task<ObjectCollectionDto> ListUsersAsync(
        int pageSize,
        CancellationToken cancellationToken)
    {
        var result = await SearchAsync("*", pageSize, cancellationToken);
        var users = result.Items
            .Where(item => item.ObjectType == "identity.user")
            .ToArray();
        return result with
        {
            Items = users,
            Page = new PageInfoDto(null, users.Length)
        };
    }

    /// <summary>
    /// Levert de relaties van één object. Het bronobject valt onder dezelfde
    /// leesregels als <see cref="GetObjectAsync"/>; daarnaast wordt elk doelobject
    /// afzonderlijk getoetst, zodat een relatie geen naam of type prijsgeeft van
    /// een object dat de actor niet rechtstreeks mag opvragen.
    /// </summary>
    public async Task<RelationshipCollectionDto> ListObjectRelationshipsAsync(
        Guid objectId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var item = await store.GetObjectAsync(session.Tenant.Id, objectId, cancellationToken)
            ?? throw Problem(404, "object.notFound", "Object niet gevonden", "Het object bestaat niet binnen de actieve tenant.");
        if (!ObjectReadAuthorization.CanRead(actor, session, item))
        {
            throw Problem(404, "object.notFound", "Object niet gevonden", "Het object bestaat niet binnen de actieve tenant.");
        }

        var relationships = await identityStore.ListRelationshipsAsync(
            session.Tenant.Id,
            item.Id,
            cancellationToken);
        var readable = relationships
            .Where(relationship => ObjectReadAuthorization.CanRead(actor, session, relationship.Target))
            .Select(relationship => new RelationshipDto(
                relationship.Relationship.Id,
                relationship.Relationship.SourceObjectId,
                relationship.Relationship.TargetObjectId,
                relationship.Relationship.RelationshipType,
                relationship.Relationship.ProjectionType,
                relationship.Relationship.Coverage,
                relationship.Relationship.CoverageReason,
                relationship.Target.DisplayName,
                relationship.Target.ObjectType,
                new FreshnessDto(
                    relationship.Relationship.FreshUntil > clock.UtcNow ? "recent" : "stale",
                    relationship.Relationship.CollectedAt,
                    relationship.Relationship.FreshUntil,
                    relationship.Relationship.ProviderCode)))
            .ToArray();
        return new RelationshipCollectionDto(readable, new PageInfoDto(null, readable.Length));
    }

    public async Task<ManagedObjectDetailDto> GetObjectAsync(
        Guid objectId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var item = await store.GetObjectAsync(session.Tenant.Id, objectId, cancellationToken)
            ?? throw Problem(404, "object.notFound", "Object niet gevonden", "Het object bestaat niet binnen de actieve tenant.");
        if (!ObjectReadAuthorization.CanRead(actor, session, item))
        {
            throw Problem(404, "object.notFound", "Object niet gevonden", "Het object bestaat niet binnen de actieve tenant.");
        }

        var properties = DeserializeDictionary(item.PropertiesJson);
        properties["accountEnabled"] = item.AccountEnabled;
        properties["externalId"] = item.ExternalId;

        var warnings = new List<string>();
        if (item.FreshUntil < clock.UtcNow)
        {
            warnings.Add("Deze inventarisgegevens zijn verouderd. Een actie voert eerst een live mockrefresh uit.");
        }

        if (!string.Equals(item.SourceOfAuthority, "cloud", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add("Dit object heeft een externe bron en is voor cloudwijzigingen alleen-lezen.");
        }

        return new ManagedObjectDetailDto(
            item.Id,
            item.ExternalId,
            item.ObjectType,
            item.DisplayName,
            item.CanonicalName,
            item.AccountEnabled ? "active" : "disabled",
            item.SourceOfAuthority,
            item.Risk,
            item.Health,
            MapFreshness(item),
            properties,
            session.Capabilities.Select(MapCapability).ToArray(),
            warnings);
    }

    public async Task<IReadOnlyList<ActionDefinitionSummaryDto>> ListActionDefinitionsAsync(
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "identity", "read");
        var capability = session.Capabilities.SingleOrDefault(
            item => item.Code == McopConstants.DisableUserCapability);
        var available = capability?.Availability == "available"
            && actor.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal);

        return
        [
            new ActionDefinitionSummaryDto(
                McopConstants.DisableUserActionCode,
                McopConstants.DisableUserActionVersion,
                "Aanmelding blokkeren",
                "medium",
                available ? "available" : "unavailable",
                available ? null : capability?.Explanation ?? "Uw rol staat deze actie niet toe.")
        ];
    }

    public async Task<ActionPreviewDto> PreviewDisableUserAsync(
        ActionPreviewRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (request.ActionCode != McopConstants.DisableUserActionCode
            || request.ActionVersion != McopConstants.DisableUserActionVersion)
        {
            throw Problem(
                400,
                "action.unsupported",
                "Actie niet ondersteund",
                "Alleen ACT-USER-001 versie 1 is beschikbaar in Milestone M1.");
        }

        if (request.TargetIds.Count != 1)
        {
            throw Problem(
                400,
                "action.singleTargetRequired",
                "Eén doelobject vereist",
                "Deze M1-actie accepteert exact één gebruiker.");
        }

        var reason = GetRequiredString(request.Parameters, "reason", 5, 500);
        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "identity", "plan");
        if (session.Tenant.Mode == "read-only")
        {
            throw Problem(
                403,
                "mode.readOnly",
                "Read-onlymodus actief",
                "Schakel naar planning of change om een preview te maken.");
        }

        var target = await store.GetObjectAsync(session.Tenant.Id, request.TargetIds[0], cancellationToken)
            ?? throw Problem(404, "object.notFound", "Gebruiker niet gevonden", "Het doelobject bestaat niet in deze tenant.");
        if (target.ObjectType != "identity.user")
        {
            throw Problem(400, "action.targetType", "Ongeldig doeltype", "ACT-USER-001 vereist identity.user.");
        }

        var providerState = await store.RefreshUserFromProviderAsync(
            session.Tenant.Id,
            target.Id,
            cancellationToken)
            ?? throw Problem(
                503,
                "provider.userUnavailable",
                "Live status niet beschikbaar",
                "De mockprovider kon de actuele gebruikerstoestand niet leveren.");
        target = await store.GetObjectAsync(session.Tenant.Id, target.Id, cancellationToken)
            ?? throw new InvalidOperationException("Live refresh removed the managed object.");

        var capability = await store.GetCapabilityAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            McopConstants.DisableUserCapability,
            cancellationToken);
        var protectionLevel = await store.GetProtectionLevelAsync(
            session.Tenant.Id,
            target.Id,
            McopConstants.DisableUserActionCode,
            cancellationToken);
        var snapshot = CreateSnapshot(target, providerState, protectionLevel);
        var decision = DisableUserPolicy.Evaluate(
            snapshot,
            actor.DirectoryExternalId,
            capability?.Availability is "available" or "readOnly",
            actor.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal));

        var previewId = Guid.NewGuid();
        var now = clock.UtcNow;
        var fingerprint = DisableUserFingerprint.Create(snapshot, reason);
        var targetSnapshot = new[]
        {
            new Dictionary<string, object?>
            {
                ["id"] = target.Id,
                ["externalId"] = target.ExternalId,
                ["displayName"] = target.DisplayName,
                ["objectType"] = target.ObjectType,
                ["providerVersion"] = providerState.Version,
                ["collectedAt"] = now
            }
        };
        var currentState = new Dictionary<string, object?>
        {
            ["accountEnabled"] = providerState.AccountEnabled,
            ["providerVersion"] = providerState.Version
        };
        var proposedState = new Dictionary<string, object?> { ["accountEnabled"] = false };
        var impact = new Dictionary<string, object?>
        {
            ["summary"] = providerState.AccountEnabled
                ? "Nieuwe aanmeldingen worden geblokkeerd."
                : "Het account is al geblokkeerd; uitvoering wordt een no-op.",
            ["activeSessions"] = "Bestaande sessies worden niet door deze actie ingetrokken.",
            ["relationshipsChecked"] = true,
            ["estimatedCalls"] = providerState.AccountEnabled ? 2 : 1,
            ["validationPlan"] = "Live herlezing controleert accountEnabled == false."
        };
        var guardrails = new Dictionary<string, object?>
        {
            ["blocked"] = decision.Blocked,
            ["blockCode"] = decision.BlockCode,
            ["blockReason"] = decision.BlockReason,
            ["warnings"] = decision.Warnings
        };
        var confirmation = new Dictionary<string, object?>
        {
            ["level"] = decision.Blocked ? "blocked" : "standard",
            ["required"] = !decision.Blocked,
            ["buttonLabel"] = "Aanmelding blokkeren"
        };

        var preview = new ActionPreview
        {
            Id = previewId,
            TenantId = session.Tenant.Id,
            ActorId = actor.PlatformUserId,
            TargetId = target.Id,
            ActionCode = request.ActionCode,
            ActionVersion = request.ActionVersion,
            ParametersJson = Serialize(new { reason }),
            TargetSnapshotJson = Serialize(targetSnapshot),
            CurrentStateJson = Serialize(currentState),
            ProposedStateJson = Serialize(proposedState),
            ImpactJson = Serialize(impact),
            GuardrailsJson = Serialize(guardrails),
            Risk = "medium",
            Reversibility = "full",
            ConfirmationJson = Serialize(confirmation),
            Fingerprint = fingerprint,
            Status = decision.Blocked ? "blocked" : "ready",
            ProviderVersion = providerState.Version,
            CorrelationId = correlationId,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(10)
        };
        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            decision.Blocked ? "ActionPreviewBlocked" : "ActionPreviewCreated",
            target.ObjectType,
            target.Id.ToString("D"),
            correlationId,
            decision.Blocked
                ? $"Preview voor {request.ActionCode} geblokkeerd door guardrails."
                : $"Preview voor {request.ActionCode} aangemaakt.",
            new
            {
                previewId,
                actionCode = request.ActionCode,
                targetId = target.Id,
                status = preview.Status,
                blockCode = decision.BlockCode,
                reason
            });
        await store.SavePreviewAsync(preview, audit, cancellationToken);
        return MapPreview(preview);
    }

    public async Task<ActionRunDto> ExecuteDisableUserAsync(
        ActionRunCreate request,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length is < 16 or > 128)
        {
            throw Problem(
                400,
                "idempotency.invalid",
                "Ongeldige idempotency key",
                "Gebruik een unieke sleutel van 16 tot 128 tekens.");
        }

        if (!GetBoolean(request.Confirmation, "confirmed"))
        {
            throw Problem(
                400,
                "confirmation.required",
                "Bevestiging vereist",
                "Bevestig expliciet dat de aanmelding wordt geblokkeerd.");
        }

        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "identity", "execute");
        EnsureRole(actor, McopConstants.CloudAdministratorRole);
        if (session.Tenant.Mode != "change")
        {
            throw Problem(
                403,
                "mode.changeRequired",
                "Change-modus vereist",
                "Uitvoeren is alleen toegestaan in change-modus.");
        }

        var data = await store.GetPreviewDataAsync(session.Tenant.Id, request.PreviewId, cancellationToken)
            ?? throw Problem(404, "preview.notFound", "Preview niet gevonden", "Maak een nieuwe preview.");
        if (data.Preview.ActorId != actor.PlatformUserId)
        {
            throw Problem(403, "preview.actorMismatch", "Preview niet van deze actor", "Maak zelf een nieuwe preview.");
        }

        var intentHash = Hash($"{data.Preview.Id:D}\n{request.Fingerprint}");
        var existing = await store.FindActionRunByIdempotencyAsync(
            session.Tenant.Id,
            idempotencyKey,
            cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.IntentHash, intentHash, StringComparison.Ordinal))
            {
                throw Problem(
                    409,
                    "idempotency.intentMismatch",
                    "Idempotencyconflict",
                    "Deze sleutel is al voor een andere actie-intentie gebruikt.");
            }

            return MapRun(existing);
        }

        if (data.Preview.Status == "blocked")
        {
            var blockedAudit = CreateAudit(
                session.Tenant.Id,
                actor.PlatformUserId,
                "ProtectedActionBlocked",
                data.Target.ObjectType,
                data.Target.Id.ToString("D"),
                data.Preview.CorrelationId,
                "Uitvoering server-side geblokkeerd door protected-objectguardrail.",
                new { previewId = data.Preview.Id, actionCode = data.Preview.ActionCode });
            await store.RecordBlockedExecuteAsync(data.Preview.Id, blockedAudit, cancellationToken);
            throw Problem(
                409,
                "protected.object",
                "Beschermd object",
                "Deze gebruiker mag niet worden gewijzigd.");
        }

        if (data.Preview.Status != "ready" || data.Preview.ExpiresAt <= clock.UtcNow)
        {
            throw Problem(409, "preview.notReady", "Preview niet uitvoerbaar", "Maak een nieuwe preview.");
        }

        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(data.Preview.Fingerprint),
                Encoding.UTF8.GetBytes(request.Fingerprint)))
        {
            throw Problem(409, "preview.fingerprintMismatch", "Preview gewijzigd", "Maak een nieuwe preview.");
        }

        var liveState = await store.RefreshUserFromProviderAsync(
            session.Tenant.Id,
            data.Target.Id,
            cancellationToken)
            ?? throw Problem(503, "provider.userUnavailable", "Live status niet beschikbaar", "Probeer later opnieuw.");
        var protectionLevel = await store.GetProtectionLevelAsync(
            session.Tenant.Id,
            data.Target.Id,
            data.Preview.ActionCode,
            cancellationToken);
        var capability = await store.GetCapabilityAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            McopConstants.DisableUserCapability,
            cancellationToken);
        var snapshot = CreateSnapshot(data.Target, liveState, protectionLevel);
        var decision = DisableUserPolicy.Evaluate(
            snapshot,
            actor.DirectoryExternalId,
            capability?.Availability is "available" or "readOnly",
            actor.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal));
        if (decision.Blocked)
        {
            var audit = CreateAudit(
                session.Tenant.Id,
                actor.PlatformUserId,
                "ProtectedActionBlocked",
                data.Target.ObjectType,
                data.Target.Id.ToString("D"),
                data.Preview.CorrelationId,
                decision.BlockReason ?? "Actie geblokkeerd.",
                new { previewId = data.Preview.Id, decision.BlockCode });
            await store.RecordBlockedExecuteAsync(data.Preview.Id, audit, cancellationToken);
            throw Problem(409, decision.BlockCode ?? "guardrail.blocked", "Actie geblokkeerd", decision.BlockReason ?? "Guardrail blokkeert uitvoering.");
        }

        var reason = DeserializeDictionary(data.Preview.ParametersJson)["reason"]?.ToString() ?? string.Empty;
        var currentFingerprint = DisableUserFingerprint.Create(snapshot, reason);
        if (!string.Equals(currentFingerprint, data.Preview.Fingerprint, StringComparison.Ordinal))
        {
            var audit = CreateAudit(
                session.Tenant.Id,
                actor.PlatformUserId,
                "ActionPreviewStale",
                data.Target.ObjectType,
                data.Target.Id.ToString("D"),
                data.Preview.CorrelationId,
                "Uitvoering geblokkeerd omdat de live toestand na preview wijzigde.",
                new
                {
                    previewId = data.Preview.Id,
                    beforeProviderVersion = data.Preview.ProviderVersion,
                    currentProviderVersion = liveState.Version,
                    beforeAccountEnabled = ReadBoolean(data.Preview.CurrentStateJson, "accountEnabled"),
                    currentAccountEnabled = liveState.AccountEnabled
                });
            await store.MarkPreviewStaleAsync(data.Preview.Id, audit, cancellationToken);
            throw new McopProblemException(
                409,
                "preview.stale",
                "Preview is verouderd",
                "De gebruikerstoestand veranderde na de preview. Controleer het verschil en maak een nieuwe preview.",
                new Dictionary<string, object?>
                {
                    ["recoveryActions"] = new[]
                    {
                        new
                        {
                            action = "createNewPreview",
                            before = new
                            {
                                accountEnabled = ReadBoolean(data.Preview.CurrentStateJson, "accountEnabled"),
                                providerVersion = data.Preview.ProviderVersion
                            },
                            current = new
                            {
                                accountEnabled = liveState.AccountEnabled,
                                providerVersion = liveState.Version
                            }
                        }
                    }
                });
        }

        var now = clock.UtcNow;
        var run = new ActionRun
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            PreviewId = data.Preview.Id,
            ActorId = actor.PlatformUserId,
            TargetId = data.Target.Id,
            ActionCode = data.Preview.ActionCode,
            ActionVersion = data.Preview.ActionVersion,
            Status = "queued",
            IdempotencyKey = idempotencyKey,
            IntentHash = intentHash,
            CorrelationId = data.Preview.CorrelationId,
            TargetResultsJson = Serialize(new[]
            {
                new
                {
                    targetId = data.Target.Id,
                    status = "pendingExternal",
                    message = "De typed workeroperation staat in de wachtrij.",
                    providerRequestIds = Array.Empty<string>()
                }
            }),
            ValidationJson = Serialize(new { state = "pending", assertion = "accountEnabled == false" }),
            CreatedAt = now
        };
        var job = new Job
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActionRunId = run.Id,
            JobType = "providerOperation",
            Status = "queued",
            Provider = "mock",
            OperationCode = McopConstants.MockDisableUserOperationCode,
            OperationVersion = McopConstants.MockDisableUserOperationVersion,
            ParametersJson = Serialize(new
            {
                targetId = data.Target.Id,
                externalId = data.Target.ExternalId,
                reason,
                currentAccountEnabled = liveState.AccountEnabled,
                desiredAccountEnabled = false,
                expectedProviderVersion = liveState.Version,
                capability = McopConstants.DisableUserCapability,
                protectionLevel,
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
            PreviewId = data.Preview.Id,
            ActorId = actor.PlatformUserId,
            Level = "standard",
            EvidenceJson = Serialize(new { confirmed = true, fingerprint = request.Fingerprint }),
            ConfirmedAt = now
        };
        var audits = new[]
        {
            CreateAudit(
                session.Tenant.Id,
                actor.PlatformUserId,
                "ActionConfirmed",
                data.Target.ObjectType,
                data.Target.Id.ToString("D"),
                run.CorrelationId,
                "ACT-USER-001 bevestigd.",
                new { previewId = data.Preview.Id, actionRunId = run.Id }),
            CreateAudit(
                session.Tenant.Id,
                actor.PlatformUserId,
                "ActionQueued",
                data.Target.ObjectType,
                data.Target.Id.ToString("D"),
                run.CorrelationId,
                "ACT-USER-001 als typed workerjob vastgelegd.",
                new { previewId = data.Preview.Id, actionRunId = run.Id, jobId = job.Id, job.OperationCode })
        };
        await store.CommitActionAsync(
            new ActionCommit(data.Preview, confirmation, run, job, audits),
            cancellationToken);
        return MapRun(run);
    }

    /// <summary>
    /// Vraagt annulering aan van een eigen of tenantbrede actierun. Alleen een run
    /// die de providergrens nog niet is gepasseerd komt in aanmerking; zodra
    /// externe validatie loopt is het effect al aangevraagd en zou annuleren een
    /// belofte zijn die MCOP niet kan waarmaken.
    /// </summary>
    public async Task<OperationReferenceDto> CancelActionRunAsync(
        Guid id,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "configuration", "read");
        var run = await store.GetActionRunAsync(session.Tenant.Id, id, cancellationToken)
            ?? throw Problem(404, "actionRun.notFound", "Actierun niet gevonden", "Controleer de actierun-ID.");
        EnsureLegacyOperationRead(actor, run.ActorId, "actionRun.notFound", "Actierun niet gevonden", "Controleer de actierun-ID.");
        if (run.Status is not ("queued" or "running" or "cancelRequested"))
        {
            throw Problem(
                409,
                "actionRun.notCancellable",
                "Actierun niet annuleerbaar",
                "Alleen een run die de providergrens nog niet is gepasseerd kan worden geannuleerd.");
        }

        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "ActionCancellationRequested",
            "platform.actionRun",
            run.Id.ToString("D"),
            correlationId,
            "Annulering van actierun aangevraagd; de worker stopt uitsluitend vóór een providercall.",
            new { actionRunId = run.Id, run.ActionCode });
        await store.RequestActionRunCancellationAsync(
            session.Tenant.Id,
            run.Id,
            clock.UtcNow,
            audit,
            cancellationToken);
        return new OperationReferenceDto(run.Id, $"/api/v1/action-runs/{run.Id:D}", correlationId);
    }

    /// <summary>
    /// Probeert de waarneming van een actierun opnieuw. Alleen een run die op
    /// <c>validationUnknown</c> is geëindigd komt in aanmerking; een run die
    /// menselijke tussenkomst vereist wordt geweigerd, omdat automatische
    /// waarneming daar per definitie geen uitsluitsel kan geven.
    /// </summary>
    public async Task<OperationReferenceDto> RetryActionRunValidationAsync(
        Guid id,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "configuration", "read");
        var run = await store.GetActionRunAsync(session.Tenant.Id, id, cancellationToken)
            ?? throw Problem(404, "actionRun.notFound", "Actierun niet gevonden", "Controleer de actierun-ID.");
        EnsureLegacyOperationRead(actor, run.ActorId, "actionRun.notFound", "Actierun niet gevonden", "Controleer de actierun-ID.");
        if (run.Status != "validationUnknown")
        {
            throw Problem(
                409,
                "actionRun.validationNotRetryable",
                "Validatie niet herhaalbaar",
                "Alleen een run met een onzekere waarneming kan opnieuw worden gevalideerd.");
        }

        if (ValidationRequiresManualIntervention(run))
        {
            throw Problem(
                409,
                "actionRun.manualInterventionRequired",
                "Handmatige validatie vereist",
                "Deze uitkomst is niet automatisch waarneembaar; bevestig de toestand buiten MCOP.");
        }

        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "ActionValidationRetryRequested",
            "platform.actionRun",
            run.Id.ToString("D"),
            correlationId,
            "Heropening van het begrensde validatievenster aangevraagd; de providerwrite wordt niet herhaald.",
            new { actionRunId = run.Id, run.ActionCode });
        await store.RetryActionRunValidationAsync(
            session.Tenant.Id,
            run.Id,
            clock.UtcNow,
            audit,
            cancellationToken);
        return new OperationReferenceDto(run.Id, $"/api/v1/action-runs/{run.Id:D}", correlationId);
    }

    /// <summary>
    /// Leest uit de vastgelegde validatie-uitkomst of deze run menselijke
    /// tussenkomst vereist. Ontbreekt of faalt die uitlezing, dan is het antwoord
    /// fail-closed: geen automatische herhaling.
    /// </summary>
    private static bool ValidationRequiresManualIntervention(ActionRun run)
    {
        if (string.IsNullOrWhiteSpace(run.ValidationJson))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(run.ValidationJson);
            return document.RootElement.TryGetProperty("disposition", out var disposition)
                && disposition.ValueKind == JsonValueKind.String
                && string.Equals(
                    disposition.GetString(),
                    "needsManualIntervention",
                    StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return true;
        }
    }

    public async Task<ActionRunDto> GetActionRunAsync(Guid id, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "configuration", "read");
        var run = await store.GetActionRunAsync(session.Tenant.Id, id, cancellationToken)
            ?? throw Problem(404, "actionRun.notFound", "Actierun niet gevonden", "Controleer de actierun-ID.");
        EnsureLegacyOperationRead(actor, run.ActorId, "actionRun.notFound", "Actierun niet gevonden", "Controleer de actierun-ID.");
        return MapRun(run);
    }

    public async Task<JobDto> GetJobAsync(Guid id, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "configuration", "read");
        var job = await store.GetJobAsync(session.Tenant.Id, id, cancellationToken)
            ?? throw Problem(404, "job.notFound", "Job niet gevonden", "Controleer de job-ID.");
        var run = await store.GetActionRunAsync(session.Tenant.Id, job.ActionRunId, cancellationToken)
            ?? throw Problem(404, "job.notFound", "Job niet gevonden", "Controleer de job-ID.");
        EnsureLegacyOperationRead(actor, run.ActorId, "job.notFound", "Job niet gevonden", "Controleer de job-ID.");
        return MapJob(job);
    }

    public async Task<JobCollectionDto> ListJobsAsync(int pageSize, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "configuration", "read");
        var jobs = await store.ListJobsAsync(session.Tenant.Id, Math.Clamp(pageSize, 1, 200), cancellationToken);
        if (!IsTenantOperationsReader(actor))
        {
            var authorized = new List<Job>();
            foreach (var job in jobs)
            {
                var run = await store.GetActionRunAsync(session.Tenant.Id, job.ActionRunId, cancellationToken);
                if (run?.ActorId == actor.PlatformUserId)
                {
                    authorized.Add(job);
                }
            }

            jobs = authorized;
        }

        return new JobCollectionDto(jobs.Select(MapJob).ToArray(), new PageInfoDto(null, jobs.Count));
    }

    public async Task<AuditEventCollectionDto> ListAuditEventsAsync(
        string? correlationId,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "security", "read");
        var events = await store.ListAuditEventsAsync(
            session.Tenant.Id,
            correlationId,
            Math.Clamp(pageSize, 1, 200),
            cancellationToken);
        return new AuditEventCollectionDto(
            events.Select(item => new AuditEventDto(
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
                    : "invalid")).ToArray(),
            new PageInfoDto(null, events.Count));
    }

    public async Task<ChangeRecordCollectionDto> ListChangeRecordsAsync(
        string? correlationId,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "security", "read");
        var records = await store.ListChangeRecordsAsync(
            session.Tenant.Id,
            correlationId,
            Math.Clamp(pageSize, 1, 200),
            cancellationToken);
        return new ChangeRecordCollectionDto(
            records.Select(item => new ChangeRecordDto(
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
                item.CreatedAt)).ToArray(),
            new PageInfoDto(null, records.Count));
    }

    public async Task<IReadOnlyList<WorkerHealthDto>> ListWorkersAsync(CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        EnsureRole(actor, McopConstants.PlatformAdministratorRole);
        var session = await store.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "configuration", "read");
        var workers = await store.ListWorkersAsync(session.Tenant.Id, cancellationToken);
        var now = clock.UtcNow;
        return workers.Select(item => new WorkerHealthDto(
            item.WorkerId,
            item.LastHeartbeatAt < now.AddMinutes(-2) ? "offline" : item.Status,
            item.LastHeartbeatAt,
            item.ImageDigest,
            item.CatalogHash,
            item.ModuleLockHash,
            item.FreeSlots)).ToArray();
    }

    private static UserStateSnapshot CreateSnapshot(
        ManagedObject target,
        MockProviderUser providerState,
        string? protectionLevel) =>
        new(
            target.Id,
            target.TenantId,
            target.ExternalId,
            target.DisplayName,
            target.SourceOfAuthority,
            providerState.AccountEnabled,
            providerState.Version,
            target.IsPrivileged,
            protectionLevel);

    private static ActionPreviewDto MapPreview(ActionPreview preview) =>
        new(
            preview.Id,
            preview.ActionCode,
            DeserializeArray(preview.TargetSnapshotJson),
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

    private static ActionRunDto MapRun(ActionRun run)
    {
        var results = JsonSerializer.Deserialize<TargetResultDto[]>(run.TargetResultsJson, JsonOptions)
            ?? Array.Empty<TargetResultDto>();
        return new ActionRunDto(
            run.Id,
            run.ActionCode,
            run.ActionVersion,
            run.Status,
            results,
            DeserializeDictionary(run.ValidationJson),
            run.CorrelationId,
            run.CreatedAt,
            run.CompletedAt);
    }

    private static JobDto MapJob(Job job) =>
        new(
            job.Id,
            job.JobType,
            job.Status,
            job.Provider,
            job.Attempts,
            DeserializeDictionary(job.ProgressJson),
            job.CreatedAt,
            job.CorrelationId);

    private static TenantContextDto MapTenant(Tenant tenant) =>
        new(
            tenant.Id,
            tenant.ExternalTenantId,
            tenant.DisplayName,
            tenant.PrimaryDomain,
            tenant.Environment,
            tenant.Mode,
            null,
            tenant.Cloud);

    private static CapabilityDto MapCapability(CapabilityEvidence capability) =>
        new(
            capability.Code,
            capability.Provider,
            capability.Availability,
            capability.ReasonCode,
            capability.Explanation,
            JsonSerializer.Deserialize<string[]>(capability.RequiredConditionsJson, JsonOptions)
                ?? Array.Empty<string>(),
            capability.CheckedAt,
            capability.ValidUntil);

    private FreshnessDto MapFreshness(ManagedObject item)
    {
        var state = item.FreshUntil < clock.UtcNow ? "stale" : "recent";
        return new FreshnessDto(state, item.CollectedAt, item.FreshUntil, item.ProviderCode);
    }

    private static ManagedObjectSummaryDto MapSummary(ManagedObject item) =>
        new(
            item.Id,
            item.ExternalId,
            item.ObjectType,
            item.DisplayName,
            item.CanonicalName,
            item.AccountEnabled ? "active" : "disabled",
            item.SourceOfAuthority,
            item.Risk,
            item.Health,
            new FreshnessDto(
                item.FreshUntil < DateTimeOffset.UtcNow ? "stale" : "recent",
                item.CollectedAt,
                item.FreshUntil,
                item.ProviderCode));

    private static void EnsureReadCapability(SessionData session, string code)
    {
        if (session.Capabilities.All(
                item => item.Code != code || item.Availability is not ("available" or "readOnly")))
        {
            throw Problem(403, "capability.unavailable", "Capability niet beschikbaar", $"De capability {code} ontbreekt.");
        }
    }

    private static void EnsureRole(ActorContext actor, params string[] roles)
    {
        if (!roles.Any(role => actor.Roles.Contains(role, StringComparer.Ordinal)))
        {
            throw Problem(403, "authorization.denied", "Geen toegang", "Uw platformrol staat deze handeling niet toe.");
        }
    }

    private static bool IsTenantOperationsReader(ActorContext actor) =>
        actor.Roles.Any(role => role is
            McopConstants.CloudAdministratorRole
            or McopConstants.PlatformAdministratorRole);

    private static void EnsureLegacyOperationRead(
        ActorContext actor,
        Guid ownerId,
        string code,
        string title,
        string detail)
    {
        if (!IsTenantOperationsReader(actor) && ownerId != actor.PlatformUserId)
        {
            throw Problem(404, code, title, detail);
        }
    }

    private static string GetRequiredString(
        IReadOnlyDictionary<string, JsonElement> values,
        string key,
        int minLength,
        int maxLength)
    {
        if (!values.TryGetValue(key, out var element) || element.ValueKind != JsonValueKind.String)
        {
            throw Problem(400, "validation.reasonRequired", "Reden vereist", "Geef een reden voor deze wijziging.");
        }

        var value = element.GetString()?.Trim() ?? string.Empty;
        if (value.Length < minLength || value.Length > maxLength)
        {
            throw Problem(400, "validation.reasonLength", "Ongeldige reden", $"Gebruik {minLength} tot {maxLength} tekens.");
        }

        return value;
    }

    private static bool GetBoolean(IReadOnlyDictionary<string, JsonElement> values, string key) =>
        values.TryGetValue(key, out var element)
        && element.ValueKind is JsonValueKind.True or JsonValueKind.False
        && element.GetBoolean();

    private static bool ReadBoolean(string json, string key)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(key, out var value) && value.GetBoolean();
    }

    private static Dictionary<string, object?> DeserializeDictionary(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(json, JsonOptions)
        ?? new Dictionary<string, object?>();

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> DeserializeArray(string json)
    {
        var result = JsonSerializer.Deserialize<Dictionary<string, object?>[]>(json, JsonOptions)
            ?? Array.Empty<Dictionary<string, object?>>();
        return result;
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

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

    private static McopProblemException Problem(int status, string code, string title, string detail) =>
        new(status, code, title, detail);
}
