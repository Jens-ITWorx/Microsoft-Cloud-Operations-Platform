using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class M7WorkflowService(
    IMcopStore coreStore,
    IWorkflowStore workflowStore,
    IActorContextAccessor actorAccessor,
    IClock clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> ForbiddenInputNames = new(
        [
            "password", "passwordProfile", "token", "accessToken", "refreshToken",
            "secret", "credential", "clientSecret", "replyMessage", "autoReplyMessage",
            "internalMessage", "externalMessage"
        ],
        StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<WorkflowDefinitionSummaryDto>> ListDefinitionsAsync(
        CancellationToken cancellationToken)
    {
        _ = await SessionAsync(cancellationToken);
        await workflowStore.EnsureDefinitionsAsync(cancellationToken);
        return (await workflowStore.ListDefinitionsAsync(cancellationToken))
            .OrderBy(item => item.Code, StringComparer.Ordinal)
            .ThenBy(item => item.Version)
            .Select(item => new WorkflowDefinitionSummaryDto(
                item.Code,
                item.Version,
                item.Name,
                item.Risk,
                item.Availability,
                item.DefinitionHash))
            .ToArray();
    }

    public async Task<WorkflowPreviewDto> PreviewAsync(
        string code,
        WorkflowPreviewRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        await workflowStore.EnsureDefinitionsAsync(cancellationToken);
        var definition = await workflowStore.GetDefinitionAsync(code, request.Version, cancellationToken)
            ?? throw Problem(404, "workflow.definitionNotFound", "Workflow niet gevonden", "Gebruik een geregistreerde workflowcode en versie.");
        if (definition.Availability != "available")
        {
            throw Problem(409, "workflow.unavailable", "Workflow niet beschikbaar", "Deze workflow wordt in een latere milestone geactiveerd.");
        }

        ValidateSafeInput(request.Input);
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        if (session.Tenant.Mode == "read-only")
        {
            throw Problem(403, "mode.readOnly", "Read-onlymodus actief", "Schakel naar planning of change voor een workflowpreview.");
        }

        var preflight = await workflowStore.InspectAsync(
            session.Tenant.Id,
            definition.Code,
            request.Input,
            cancellationToken);
        var evaluation = await EvaluateAsync(
            session,
            definition,
            request.Input,
            preflight,
            cancellationToken);
        var model = M7WorkflowCatalog.Required(definition.Code, definition.Version);
        var stepPlan = model.Steps
            .Select(step => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = step.Id,
                ["type"] = step.Type,
                ["actionCode"] = step.ActionCode,
                ["mutating"] = step.Mutating,
                ["retryable"] = step.Retryable,
                ["compensatable"] = step.Compensatable,
                ["disposition"] = Disposition(definition.Code, step.Id, request.Input)
            })
            .ToArray();
        var snapshot = Snapshot(preflight);
        var fingerprint = Hash(
            $"{definition.DefinitionHash}\n{CanonicalInput(request.Input)}\n{Serialize(snapshot)}");
        var now = clock.UtcNow;
        var preview = new WorkflowPreview
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActorId = actor.PlatformUserId,
            WorkflowDefinitionId = definition.Id,
            InputJson = CanonicalInput(request.Input),
            SnapshotJson = Serialize(snapshot),
            StepPlanJson = Serialize(stepPlan),
            ImpactJson = Serialize(evaluation.Impact),
            WarningsJson = Serialize(evaluation.Warnings),
            GuardrailsJson = Serialize(new
            {
                blocked = evaluation.Blockers.Count > 0,
                blockers = evaluation.Blockers,
                providerStatuses = preflight.ProviderStatuses,
                tenantIsolated = true,
                livePreflight = true,
                sensitiveInputRejected = true
            }),
            Fingerprint = fingerprint,
            Status = evaluation.Blockers.Count > 0 ? "blocked" : "ready",
            CorrelationId = correlationId,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(10)
        };
        await workflowStore.SavePreviewAsync(
            preview,
            Audit(
                session.Tenant.Id,
                actor.PlatformUserId,
                preview.Status == "ready" ? "WorkflowPreviewCreated" : "WorkflowPreviewBlocked",
                definition.Code,
                preview.Id,
                correlationId,
                preview.Status == "ready"
                    ? $"{definition.Code} preflight en preview zijn bevroren."
                    : $"{definition.Code} is door de server-side preflight geblokkeerd.",
                new
                {
                    previewId = preview.Id,
                    workflowCode = definition.Code,
                    workflowVersion = definition.Version,
                    preview.Status,
                    blockers = evaluation.Blockers.Select(item => item.Code),
                    sensitiveFieldsPersisted = false
                },
                now),
            cancellationToken);
        return MapPreview(definition, preview);
    }

    public async Task<WorkflowRunDto> StartAsync(
        WorkflowRunCreateDto request,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ValidateIdempotencyKey(idempotencyKey);
        ValidateSafeInput(request.Input);
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var existing = await workflowStore.FindRunByIdempotencyAsync(
            session.Tenant.Id,
            idempotencyKey,
            cancellationToken);
        var intentHash = Hash(
            $"{request.WorkflowCode}\n{request.WorkflowVersion}\n{request.PreviewId:D}\n{request.Fingerprint}\n{CanonicalInput(request.Input)}");
        if (existing is not null)
        {
            if (!FixedEquals(existing.Run.IntentHash, intentHash))
            {
                throw Problem(409, "idempotency.intentMismatch", "Idempotencyconflict", "Deze sleutel hoort bij een andere workflowintentie.");
            }

            return MapRun(existing);
        }

        if (session.Tenant.Mode != "change")
        {
            throw Problem(403, "mode.changeRequired", "Change-modus vereist", "Workflowuitvoering is alleen in change-modus toegestaan.");
        }

        var definition = await workflowStore.GetDefinitionAsync(
            request.WorkflowCode,
            request.WorkflowVersion,
            cancellationToken)
            ?? throw Problem(404, "workflow.definitionNotFound", "Workflow niet gevonden", "Gebruik een geregistreerde workflowcode en versie.");
        var preview = request.PreviewId.HasValue
            ? await workflowStore.GetPreviewAsync(session.Tenant.Id, request.PreviewId.Value, cancellationToken)
            : null;
        if (preview is null
            || preview.ActorId != actor.PlatformUserId
            || preview.WorkflowDefinitionId != definition.Id)
        {
            throw Problem(403, "workflow.previewMismatch", "Workflowpreview ongeldig", "Maak zelf een nieuwe preview voor deze workflowversie.");
        }

        if (preview.Status != "ready" || preview.ExpiresAt <= clock.UtcNow)
        {
            throw Problem(409, "workflow.previewNotReady", "Workflowpreview niet uitvoerbaar", "Maak een nieuwe geldige workflowpreview.");
        }

        if (request.Fingerprint is null
            || !FixedEquals(preview.Fingerprint, request.Fingerprint)
            || !JsonSemanticallyEquals(preview.InputJson, CanonicalInput(request.Input)))
        {
            throw Problem(409, "workflow.fingerprintMismatch", "Workflowpreview gewijzigd", "Controleer de actuele preview en bevestig opnieuw.");
        }

        if (!await workflowStore.IsPreviewCurrentAsync(preview, cancellationToken))
        {
            throw Problem(409, "workflow.previewStale", "Workflowpreview verouderd", "Provider- of doelstate wijzigde; maak een nieuwe preview.");
        }

        ValidateConfirmation(definition.Code, request.Input, request.Confirmation);
        var now = clock.UtcNow;
        var workflowModel = M7WorkflowCatalog.Required(definition.Code, definition.Version);
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ActorId = actor.PlatformUserId,
            WorkflowDefinitionId = definition.Id,
            PreviewId = preview.Id,
            Status = "queued",
            CurrentStepId = null,
            InputJson = preview.InputJson,
            StateJson = Serialize(new Dictionary<string, object?>
            {
                ["workflowDefinitionHash"] = definition.DefinitionHash,
                ["previewFingerprint"] = preview.Fingerprint,
                ["permanentSteps"] = Array.Empty<string>(),
                ["compensationCandidates"] = workflowModel.Steps
                    .Where(item => item.Compensatable)
                    .Select(item => item.Id)
                    .ToArray()
            }),
            IdempotencyKey = idempotencyKey,
            IntentHash = intentHash,
            CorrelationId = preview.CorrelationId,
            ReportJson = "{}",
            CreatedAt = now,
            UpdatedAt = now,
            RowVersion = 1
        };
        var steps = workflowModel.Steps
            .Select((step, index) => new WorkflowStepRun
            {
                Id = Guid.NewGuid(),
                TenantId = session.Tenant.Id,
                WorkflowRunId = run.Id,
                StepId = step.Id,
                Type = step.Type,
                ActionCode = step.ActionCode,
                Mutating = step.Mutating,
                Status = Disposition(definition.Code, step.Id, request.Input) == "skip" ? "skipped" : "pending",
                Sequence = index,
                Attempt = 0,
                InputJson = "{}",
                OutputJson = "{}",
                SafeMessage = Disposition(definition.Code, step.Id, request.Input) == "skip"
                    ? "Stap is volgens de bevestigde workflowinput niet van toepassing."
                    : null,
                CompletedAt = Disposition(definition.Code, step.Id, request.Input) == "skip" ? now : null,
                UpdatedAt = now
            })
            .ToArray();
        var confirmation = new WorkflowConfirmation
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            WorkflowPreviewId = preview.Id,
            ActorId = actor.PlatformUserId,
            Level = "strong",
            EvidenceJson = Serialize(new
            {
                confirmed = true,
                fingerprint = preview.Fingerprint,
                strongTextMatched = true,
                inputHash = Hash(preview.InputJson)
            }),
            ConfirmedAt = now
        };
        var aggregate = await workflowStore.CommitRunAsync(
            run,
            confirmation,
            steps,
            [
                Audit(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    "WorkflowConfirmed",
                    definition.Code,
                    run.Id,
                    run.CorrelationId,
                    $"{definition.Code} v{definition.Version} is sterk bevestigd.",
                    new { workflowRunId = run.Id, previewId = preview.Id, definition.DefinitionHash },
                    now),
                Audit(
                    session.Tenant.Id,
                    actor.PlatformUserId,
                    "WorkflowQueued",
                    definition.Code,
                    run.Id,
                    run.CorrelationId,
                    "De persistente workflowrun staat in de wachtrij.",
                    new { workflowRunId = run.Id, steps = steps.Length, idempotencyKeyHash = Hash(idempotencyKey) },
                    now)
            ],
            cancellationToken);
        return MapRun(aggregate);
    }

    public async Task<WorkflowRunDto> GetAsync(Guid runId, CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        var data = await workflowStore.GetRunAsync(session.Tenant.Id, runId, cancellationToken)
            ?? throw Problem(404, "workflow.runNotFound", "Workflowrun niet gevonden", "De run bestaat niet in de actieve tenant.");
        return MapRun(data);
    }

    public async Task<WorkflowRunDto> ResumeAsync(
        Guid runId,
        WorkflowResumeRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (request.CheckpointInput is not null)
        {
            ValidateSafeInput(request.CheckpointInput);
        }

        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        if (session.Tenant.Mode != "change")
        {
            throw Problem(403, "mode.changeRequired", "Change-modus vereist", "Hervatten is alleen in change-modus toegestaan.");
        }

        var reason = RequiredReason(request.Reason);
        return MapRun(await workflowStore.ResumeAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            runId,
            reason,
            request.CheckpointInput,
            correlationId,
            clock.UtcNow,
            cancellationToken));
    }

    public async Task<WorkflowRunDto> CancelAsync(
        Guid runId,
        string reason,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        return MapRun(await workflowStore.RequestCancellationAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            runId,
            RequiredReason(reason),
            correlationId,
            clock.UtcNow,
            cancellationToken));
    }

    public async Task<WorkflowReportDto> GetReportAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        var session = await SessionAsync(cancellationToken);
        var data = await workflowStore.GetReportAsync(session.Tenant.Id, runId, cancellationToken)
            ?? throw Problem(404, "workflow.reportNotFound", "Workflowrapport niet gevonden", "Het rapport bestaat pas zodra de run terminal is.");
        var summary = ReadDictionary(data.Report, "summary");
        var steps = ReadDictionaryList(data.Report, "steps");
        var unresolved = ReadStrings(data.Report, "unresolvedItems");
        return new WorkflowReportDto(
            data.Run.Id,
            data.Definition.Code,
            data.Run.Status,
            summary,
            steps,
            unresolved,
            data.Run.ReportHash ?? Hash(data.Run.ReportJson),
            data.Run.CompletedAt ?? data.Run.UpdatedAt);
    }

    private async Task<WorkflowEvaluation> EvaluateAsync(
        SessionData session,
        WorkflowDefinition definition,
        IReadOnlyDictionary<string, JsonElement> input,
        WorkflowPreflightData preflight,
        CancellationToken cancellationToken)
    {
        var blockers = new List<WorkflowBlocker>();
        var warnings = new List<string>();
        var requiresExchange = definition.Code == McopConstants.OnboardingWorkflowCode
            ? ReadBoolean(input, "provisionMailbox", true)
            : definition.Code == McopConstants.OffboardingWorkflowCode
                && (ReadBoolean(input, "convertMailbox", true)
                    || ReadBoolean(input, "configureForwarding")
                    || ReadBoolean(input, "configureAutoReply"));
        var requiredProviders = requiresExchange
            ? new[] { McopConstants.GraphProviderCode, McopConstants.ExchangeProviderCode }
            : new[] { McopConstants.GraphProviderCode };
        foreach (var provider in requiredProviders)
        {
            if (!preflight.ProviderStatuses.TryGetValue(provider, out var status)
                || status is not ("connected" or "degraded"))
            {
                blockers.Add(new WorkflowBlocker(
                    $"provider.{provider}.unavailable",
                    $"Provider {provider} is niet verbonden."));
            }
            else if (status == "degraded")
            {
                blockers.Add(new WorkflowBlocker(
                    $"provider.{provider}.degraded",
                    $"Provider {provider} is degraded; writes blijven fail-closed."));
            }
        }

        if (definition.Code == McopConstants.OnboardingWorkflowCode)
        {
            _ = RequiredString(input, "displayName", 2, 200);
            var upn = RequiredString(input, "userPrincipalName", 5, 320).ToLowerInvariant();
            ValidateEmail(upn, "userPrincipalName");
            _ = RequiredString(input, "mailNickname", 1, 64);
            var usageLocation = RequiredString(input, "usageLocation", 2, 2).ToUpperInvariant();
            if (usageLocation.Any(character => character is < 'A' or > 'Z'))
            {
                throw Problem(400, "workflow.usageLocationInvalid", "Gebruikslocatie ongeldig", "Gebruik een ISO-3166-1 alpha-2 landcode.");
            }

            _ = RequiredReason(ReadString(input, "reason"));
            if (preflight.Duplicate is not null)
            {
                blockers.Add(new WorkflowBlocker("workflow.duplicateUser", "De UPN bestaat al in de actieve tenant."));
            }

            await RequireCapabilityAsync(session, "user.create", blockers, cancellationToken);
            if (ReadGuidArray(input, "groupObjectIds").Count != preflight.Groups.Count)
            {
                blockers.Add(new WorkflowBlocker("workflow.groupNotFound", "Ten minste één geselecteerde groep bestaat niet in deze tenant."));
            }

            if (ReadStringArray(input, "licenseSkuIds").Count != preflight.Skus.Count)
            {
                blockers.Add(new WorkflowBlocker("workflow.licenseNotFound", "Ten minste één geselecteerde SKU bestaat niet in deze tenant."));
            }

            if (preflight.Groups.Count > 0)
            {
                await RequireCapabilityAsync(session, "group.member.manage", blockers, cancellationToken);
            }

            if (preflight.Skus.Count > 0)
            {
                await RequireCapabilityAsync(session, McopConstants.LicenseAssignCapability, blockers, cancellationToken);
            }

            warnings.Add("Een initiële credential wordt niet door de workflow ontvangen of opgeslagen; veilige one-time handoff is een aparte productie-integratie.");
        }
        else if (definition.Code == McopConstants.OffboardingWorkflowCode)
        {
            _ = RequiredGuid(input, "userObjectId");
            _ = RequiredReason(ReadString(input, "reason"));
            if (preflight.Target is null || preflight.Target.ObjectType != "identity.user" || preflight.Target.DeletedAt is not null)
            {
                blockers.Add(new WorkflowBlocker("workflow.userNotFound", "De geselecteerde gebruiker bestaat niet actief in deze tenant."));
            }
            else
            {
                var protection = await coreStore.GetProtectionLevelAsync(
                    session.Tenant.Id,
                    preflight.Target.Id,
                    McopConstants.DisableUserActionCode,
                    cancellationToken);
                if (protection is not null)
                {
                    blockers.Add(new WorkflowBlocker("workflow.protectedObject", $"De gebruiker is beschermd ({protection})."));
                }
            }

            await RequireCapabilityAsync(session, McopConstants.DisableUserCapability, blockers, cancellationToken);
            await RequireCapabilityAsync(session, "user.revokeSessions", blockers, cancellationToken);
            if (ReadBoolean(input, "convertMailbox", defaultValue: true))
            {
                await RequireCapabilityAsync(
                    session,
                    McopConstants.MailboxTypeManageCapability,
                    blockers,
                    cancellationToken);
            }

            if (ReadBoolean(input, "configureForwarding"))
            {
                await RequireCapabilityAsync(
                    session,
                    McopConstants.MailboxForwardingManageCapability,
                    blockers,
                    cancellationToken);
            }

            if (ReadBoolean(input, "configureAutoReply"))
            {
                await RequireCapabilityAsync(
                    session,
                    McopConstants.MailboxAutoReplyManageCapability,
                    blockers,
                    cancellationToken);
            }

            if (ReadBoolean(input, "convertMailbox", defaultValue: true) && preflight.Mailbox is null)
            {
                warnings.Add("Er is geen gekoppelde mailbox gevonden; mailboxstappen worden overgeslagen.");
            }

            if (ReadBoolean(input, "configureForwarding")
                && string.IsNullOrWhiteSpace(ReadString(input, "forwardingTarget")))
            {
                throw Problem(400, "workflow.forwardingTargetRequired", "Forwardingdoel vereist", "Selecteer een intern forwardingdoel.");
            }

            warnings.Add("Offboarding verwijdert geen gebruiker of mailbox en draait containmentstappen niet automatisch terug.");
        }
        else if (definition.Code == McopConstants.BulkLicensingWorkflowCode)
        {
            _ = RequiredGuid(input, "bulkRunId");
            _ = RequiredReason(ReadString(input, "reason"));
            if (preflight.BulkRun is null)
            {
                blockers.Add(new WorkflowBlocker("workflow.bulkRunNotFound", "De bulklicentierun bestaat niet in deze tenant."));
            }
            else if (preflight.BulkRun.Status != "previewed")
            {
                blockers.Add(new WorkflowBlocker("workflow.bulkRunNotPreviewed", "De bulklicentierun moet een bevroren preview hebben."));
            }

            await RequireCapabilityAsync(session, McopConstants.LicenseAssignCapability, blockers, cancellationToken);
        }

        var impact = new Dictionary<string, object?>
        {
            ["workflowCode"] = definition.Code,
            ["targetId"] = preflight.Target?.Id,
            ["mailboxId"] = preflight.Mailbox?.Id,
            ["groupCount"] = preflight.Groups.Count,
            ["licenseCount"] = preflight.Skus.Count,
            ["directMemberships"] = preflight.Relationships.Count(item => item.RelationshipType == "MEMBER_OF" && item.ProjectionType == "direct"),
            ["directLicenses"] = preflight.LicenseAssignments.Count(item => item.IsDirect),
            ["hardDelete"] = false,
            ["liveWritesInM7"] = false,
            ["mockWritesTypedAndAllowlisted"] = true,
            ["mailboxContentAccessed"] = false
        };
        return new WorkflowEvaluation(blockers, warnings, impact);
    }

    private async Task RequireCapabilityAsync(
        SessionData session,
        string code,
        ICollection<WorkflowBlocker> blockers,
        CancellationToken cancellationToken)
    {
        var capability = await coreStore.GetCapabilityAsync(
            session.Tenant.Id,
            session.User.Id,
            code,
            cancellationToken);
        if (capability?.Availability != "available")
        {
            blockers.Add(new WorkflowBlocker(
                $"capability.{code}.unavailable",
                capability?.Explanation ?? $"Capability {code} ontbreekt."));
        }
    }

    private async Task<SessionData> SessionAsync(CancellationToken cancellationToken) =>
        await coreStore.GetSessionAsync(actorAccessor.Current.PlatformUserId, cancellationToken);

    private static IReadOnlyDictionary<string, object?> Snapshot(WorkflowPreflightData data) =>
        new Dictionary<string, object?>
        {
            ["target"] = data.Target is null
                ? null
                : new
                {
                    data.Target.Id,
                    data.Target.ExternalId,
                    data.Target.DisplayName,
                    data.Target.ObjectType,
                    data.Target.ProviderVersion,
                    data.Target.InventoryVersion,
                    data.Target.CollectedAt
                },
            ["mailbox"] = data.Mailbox is null
                ? null
                : new
                {
                    data.Mailbox.Id,
                    data.Mailbox.ExternalId,
                    data.Mailbox.DisplayName,
                    data.Mailbox.ProviderVersion,
                    data.Mailbox.InventoryVersion
                },
            ["duplicateId"] = data.Duplicate?.Id,
            ["groups"] = data.Groups.Select(item => new { item.Id, item.ExternalId, item.ProviderVersion }),
            ["skus"] = data.Skus.Select(item => new { item.ExternalSkuId, item.ConsumedUnits, item.EnabledUnits, item.ProviderVersion }),
            ["relationships"] = data.Relationships.Select(item => new
            {
                item.Id,
                item.RelationshipType,
                item.ProjectionType,
                item.CollectedAt,
                item.FreshUntil,
                item.DeletedAt
            }),
            ["licenses"] = data.LicenseAssignments.Select(item => new
            {
                item.Id,
                item.ExternalSkuId,
                item.IsDirect,
                item.ProviderVersion,
                item.DeletedAt
            }),
            ["bulkRun"] = data.BulkRun is null
                ? null
                : new { data.BulkRun.Id, data.BulkRun.Status, data.BulkRun.PreviewFingerprint, data.BulkRun.UpdatedAt },
            ["providers"] = data.ProviderStatuses
        };

    private static string Disposition(
        string workflowCode,
        string stepId,
        IReadOnlyDictionary<string, JsonElement> input)
    {
        if (stepId == "confirm"
            || workflowCode == McopConstants.BulkLicensingWorkflowCode && stepId == "preview")
        {
            return "skip";
        }

        if (workflowCode == McopConstants.OffboardingWorkflowCode)
        {
            if (stepId == "convert-mailbox" && !ReadBoolean(input, "convertMailbox", true))
            {
                return "skip";
            }

            if (stepId == "configure-forwarding" && !ReadBoolean(input, "configureForwarding"))
            {
                return "skip";
            }

            if (stepId == "configure-auto-reply" && !ReadBoolean(input, "configureAutoReply"))
            {
                return "skip";
            }
        }

        if (workflowCode == McopConstants.OnboardingWorkflowCode
            && stepId == "wait-mailbox"
            && !ReadBoolean(input, "provisionMailbox", true))
        {
            return "skip";
        }

        return "execute";
    }

    private static WorkflowPreviewDto MapPreview(WorkflowDefinition definition, WorkflowPreview preview) =>
        new(
            preview.Id,
            definition.Code,
            definition.Version,
            DeserializeDictionaryList(preview.StepPlanJson),
            DeserializeDictionary(preview.ImpactJson),
            DeserializeStrings(preview.WarningsJson),
            DeserializeDictionary(preview.GuardrailsJson),
            preview.Fingerprint,
            preview.ExpiresAt,
            preview.Status);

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

    private static void ValidateConfirmation(
        string workflowCode,
        IReadOnlyDictionary<string, JsonElement> input,
        IReadOnlyDictionary<string, JsonElement>? confirmation)
    {
        if (confirmation is null
            || !confirmation.TryGetValue("confirmed", out var confirmed)
            || confirmed.ValueKind != JsonValueKind.True)
        {
            throw Problem(400, "workflow.confirmationRequired", "Bevestiging vereist", "Bevestig de volledige workflowpreview.");
        }

        var expected = workflowCode == McopConstants.OnboardingWorkflowCode
            ? RequiredString(input, "displayName", 2, 200)
            : workflowCode == McopConstants.OffboardingWorkflowCode
                ? $"OFFBOARD {RequiredGuid(input, "userObjectId"):D}"
                : $"EXECUTE {RequiredGuid(input, "bulkRunId"):D}";
        var supplied = confirmation.TryGetValue("confirmationText", out var text)
            && text.ValueKind == JsonValueKind.String
            ? text.GetString()
            : null;
        if (!string.Equals(expected, supplied, StringComparison.Ordinal))
        {
            throw Problem(400, "workflow.strongConfirmationMismatch", "Sterke bevestiging ongeldig", $"Typ exact {expected}.");
        }
    }

    private static void ValidateSafeInput(IReadOnlyDictionary<string, JsonElement> input)
    {
        var json = CanonicalInput(input);
        if (Encoding.UTF8.GetByteCount(json) > 64 * 1024)
        {
            throw Problem(413, "workflow.inputTooLarge", "Workflowinput te groot", "Beperk de input tot 64 KiB.");
        }

        foreach (var item in input)
        {
            ValidateSafeElement(item.Key, item.Value);
        }
    }

    private static void ValidateSafeElement(string name, JsonElement value)
    {
        if (ForbiddenInputNames.Contains(name)
            || name.Contains("password", StringComparison.OrdinalIgnoreCase)
            || name.Contains("token", StringComparison.OrdinalIgnoreCase)
            || name.Contains("secret", StringComparison.OrdinalIgnoreCase))
        {
            throw Problem(
                400,
                "workflow.sensitiveInputRejected",
                "Gevoelige workflowinput geweigerd",
                $"Veld {name} mag niet in workflowinput, audit, jobs of exports worden opgeslagen.");
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                ValidateSafeElement(property.Name, property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in value.EnumerateArray())
            {
                ValidateSafeElement(name, child);
            }
        }
    }

    private static string CanonicalInput(IReadOnlyDictionary<string, JsonElement> input) =>
        JsonSerializer.Serialize(
            input.OrderBy(item => item.Key, StringComparer.Ordinal)
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal),
            JsonOptions);

    private static string RequiredString(
        IReadOnlyDictionary<string, JsonElement> input,
        string name,
        int minimum,
        int maximum)
    {
        var value = ReadString(input, name)?.Trim();
        if (value is null || value.Length < minimum || value.Length > maximum)
        {
            throw Problem(400, $"workflow.{name}Invalid", "Workflowinput ongeldig", $"Veld {name} moet tussen {minimum} en {maximum} tekens bevatten.");
        }

        return value;
    }

    private static Guid RequiredGuid(IReadOnlyDictionary<string, JsonElement> input, string name)
    {
        if (!input.TryGetValue(name, out var value)
            || value.ValueKind != JsonValueKind.String
            || !value.TryGetGuid(out var result))
        {
            throw Problem(400, $"workflow.{name}Invalid", "Workflowinput ongeldig", $"Veld {name} moet een UUID zijn.");
        }

        return result;
    }

    private static string? ReadString(IReadOnlyDictionary<string, JsonElement> input, string name) =>
        input.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ReadBoolean(
        IReadOnlyDictionary<string, JsonElement> input,
        string name,
        bool defaultValue = false) =>
        !input.TryGetValue(name, out var value)
            ? defaultValue
            : value.ValueKind == JsonValueKind.True
                ? true
                : value.ValueKind == JsonValueKind.False
                    ? false
                    : throw Problem(400, $"workflow.{name}Invalid", "Workflowinput ongeldig", $"Veld {name} moet boolean zijn.");

    private static IReadOnlyList<Guid> ReadGuidArray(
        IReadOnlyDictionary<string, JsonElement> input,
        string name)
    {
        if (!input.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Problem(400, $"workflow.{name}Invalid", "Workflowinput ongeldig", $"Veld {name} moet een UUID-array zijn.");
        }

        var result = new List<Guid>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !item.TryGetGuid(out var id))
            {
                throw Problem(400, $"workflow.{name}Invalid", "Workflowinput ongeldig", $"Veld {name} bevat een ongeldige UUID.");
            }

            result.Add(id);
        }

        return result.Distinct().ToArray();
    }

    private static IReadOnlyList<string> ReadStringArray(
        IReadOnlyDictionary<string, JsonElement> input,
        string name)
    {
        if (!input.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Problem(400, $"workflow.{name}Invalid", "Workflowinput ongeldig", $"Veld {name} moet een string-array zijn.");
        }

        return value.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string RequiredReason(string? reason)
    {
        reason = reason?.Trim();
        if (reason is null || reason.Length is < 5 or > 500)
        {
            throw Problem(400, "workflow.reasonInvalid", "Reden vereist", "Geef een reden van 5 tot 500 tekens.");
        }

        return reason;
    }

    private static void ValidateEmail(string value, string field)
    {
        try
        {
            if (!string.Equals(new MailAddress(value).Address, value, StringComparison.OrdinalIgnoreCase))
            {
                throw new FormatException();
            }
        }
        catch (FormatException)
        {
            throw Problem(400, $"workflow.{field}Invalid", "UPN ongeldig", "Gebruik een volledig e-mailadres als UPN.");
        }
    }

    private static void ValidateIdempotencyKey(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length is < 8 or > 128)
        {
            throw Problem(400, "idempotency.invalid", "Idempotencysleutel ongeldig", "Gebruik een unieke sleutel van 8 tot 128 tekens.");
        }
    }

    private static IReadOnlyDictionary<string, object?> DeserializeDictionary(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(json, JsonOptions) ?? [];

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> DeserializeDictionaryList(string json) =>
        (JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(json, JsonOptions) ?? [])
            .Cast<IReadOnlyDictionary<string, object?>>()
            .ToArray();

    private static IReadOnlyList<string> DeserializeStrings(string json) =>
        JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];

    private static IReadOnlyDictionary<string, object?> ReadDictionary(
        IReadOnlyDictionary<string, object?> source,
        string name)
    {
        if (!source.TryGetValue(name, out var value))
        {
            return new Dictionary<string, object?>();
        }

        return value is JsonElement element
            ? element.Deserialize<Dictionary<string, object?>>(JsonOptions) ?? []
            : value as IReadOnlyDictionary<string, object?> ?? new Dictionary<string, object?>();
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> ReadDictionaryList(
        IReadOnlyDictionary<string, object?> source,
        string name)
    {
        if (!source.TryGetValue(name, out var value) || value is not JsonElement element)
        {
            return [];
        }

        return (element.Deserialize<List<Dictionary<string, object?>>>(JsonOptions) ?? [])
            .Cast<IReadOnlyDictionary<string, object?>>()
            .ToArray();
    }

    private static IReadOnlyList<string> ReadStrings(
        IReadOnlyDictionary<string, object?> source,
        string name)
    {
        if (!source.TryGetValue(name, out var value) || value is not JsonElement element)
        {
            return [];
        }

        return element.Deserialize<string[]>(JsonOptions) ?? [];
    }

    private static string Serialize(object value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool FixedEquals(string left, string right) =>
        left.Length == right.Length
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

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

    private static AuditEvent Audit(
        Guid tenantId,
        Guid actorId,
        string eventType,
        string targetType,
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
            TargetType = targetType,
            TargetId = targetId.ToString("D"),
            CorrelationId = correlationId,
            Classification = "confidential",
            Summary = summary,
            PayloadJson = payloadJson,
            PayloadHash = Hash(payloadJson)
        };
    }

    private static McopProblemException Problem(int status, string code, string title, string detail) =>
        new(status, code, title, detail);

    private sealed record WorkflowBlocker(string Code, string Explanation);

    private sealed record WorkflowEvaluation(
        IReadOnlyList<WorkflowBlocker> Blockers,
        IReadOnlyList<string> Warnings,
        IReadOnlyDictionary<string, object?> Impact);
}
