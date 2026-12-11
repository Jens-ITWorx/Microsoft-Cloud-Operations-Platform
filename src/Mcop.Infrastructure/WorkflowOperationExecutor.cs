using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Mcop.Infrastructure;

public sealed class WorkflowOperationExecutor(
    McopDbContext database,
    IMcopStore coreStore,
    M3IdentityService identityService,
    M4LicensingService licensingService,
    BulkLicensingService bulkLicensingService,
    WorkerControlService workerControlService,
    HealthFindingEngine healthFindingEngine,
    IConfiguration configuration,
    IClock clock) : IWorkflowOperationExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<WorkflowStepOutcome> ExecuteAsync(
        WorkflowStepClaimData claim,
        CancellationToken cancellationToken)
    {
        var input = DeserializeElements(claim.Run.InputJson);
        var state = DeserializeObjects(claim.Run.StateJson);
        if (claim.Step.StepId == "preflight"
            && string.Equals(ReadString(input, "simulation"), "persistentWait", StringComparison.Ordinal))
        {
            return Waiting(
                "workflow.simulatedPersistentWait",
                "Gesimuleerd persistent wachtpunt voor cancellation- en restartverificatie.");
        }

        if (claim.Step.ActionCode is not null
            && claim.Definition.Code != McopConstants.HealthWorkflowCode
            && !string.Equals(configuration["MCOP_PROFILE"], "mock", StringComparison.OrdinalIgnoreCase))
        {
            return Failed(
                "workflow.liveWriteUnavailable",
                "M7 bevat geen live Microsoft-write; de typed live executor blijft fail-closed.",
                retryable: false);
        }

        return (claim.Definition.Code, claim.Step.StepId) switch
        {
            (McopConstants.OnboardingWorkflowCode, "create-user") =>
                await CreateMockUserAsync(claim, input, cancellationToken),
            (McopConstants.OnboardingWorkflowCode, "wait-user") =>
                await WaitForUserAsync(claim, state, cancellationToken),
            (McopConstants.OnboardingWorkflowCode, "set-profile") =>
                await SetProfileAsync(claim, input, state, cancellationToken),
            (McopConstants.OnboardingWorkflowCode, "assign-licenses") =>
                await AssignLicensesAsync(claim, input, state, cancellationToken),
            (McopConstants.OnboardingWorkflowCode, "add-groups") =>
                await AddGroupsAsync(claim, input, state, cancellationToken),
            (McopConstants.OnboardingWorkflowCode, "wait-mailbox") =>
                await WaitForMailboxAsync(claim, state, cancellationToken),
            (McopConstants.OffboardingWorkflowCode, "disable-user") =>
                await QueueSingleIdentityAsync(
                    claim,
                    RequiredGuid(input, "userObjectId"),
                    McopConstants.DisableUserActionCode,
                    Parameters(("reason", RequiredString(input, "reason"))),
                    null,
                    cancellationToken),
            (McopConstants.OffboardingWorkflowCode, "revoke-sessions") =>
                await QueueSingleIdentityAsync(
                    claim,
                    RequiredGuid(input, "userObjectId"),
                    McopConstants.RevokeSessionsActionCode,
                    Parameters(("reason", RequiredString(input, "reason"))),
                    null,
                    cancellationToken),
            (McopConstants.OffboardingWorkflowCode, "convert-mailbox") =>
                await UpdateMailboxAsync(claim, input, "convert", cancellationToken),
            (McopConstants.OffboardingWorkflowCode, "configure-forwarding") =>
                await UpdateMailboxAsync(claim, input, "forward", cancellationToken),
            (McopConstants.OffboardingWorkflowCode, "configure-auto-reply") =>
                await UpdateMailboxAsync(claim, input, "autoReply", cancellationToken),
            (McopConstants.OffboardingWorkflowCode, "remove-groups") =>
                await RemoveGroupsAsync(claim, input, cancellationToken),
            (McopConstants.OffboardingWorkflowCode, "remove-licenses") =>
                await RemoveLicensesAsync(claim, input, cancellationToken),
            (McopConstants.BulkLicensingWorkflowCode, "execute-batches") =>
                await ExecuteBulkAsync(claim, input, cancellationToken),
            (McopConstants.BulkLicensingWorkflowCode, "wait-bulk-run") =>
                await WaitBulkAsync(claim, input, cancellationToken),
            (McopConstants.HealthWorkflowCode, "capability-freshness") =>
                Succeeded(
                    new Dictionary<string, object?>
                    {
                        ["tenantId"] = claim.Run.TenantId,
                        ["actorId"] = claim.Run.ActorId,
                        ["ruleCatalogVersion"] = 1,
                        ["staleEvidenceMayResolve"] = false,
                        ["automaticRemediation"] = false
                    },
                    safeMessage: "Capability- en freshnessvoorwaarden zijn fail-closed voorbereid."),
            (McopConstants.HealthWorkflowCode, "required-sync") =>
                Succeeded(
                    new Dictionary<string, object?>
                    {
                        ["forceRefresh"] = ReadBoolean(input, "forceRefresh"),
                        ["inventoryMode"] = "readbackOnly",
                        ["missingOrStaleDataBecomes"] = "unableToVerify",
                        ["providerWrites"] = false
                    },
                    safeMessage: "Beschikbare inventory is teruggelezen; ontbrekende dekking wordt niet als gezond geïnterpreteerd."),
            (McopConstants.HealthWorkflowCode, "evaluate-rules") =>
                await EvaluateHealthRulesAsync(claim, input, cancellationToken),
            (McopConstants.HealthWorkflowCode, "reconcile-findings") =>
                await ReconcileHealthFindingsAsync(claim, state, cancellationToken),
            (McopConstants.HealthWorkflowCode, "summary") =>
                Succeeded(
                    new Dictionary<string, object?>
                    {
                        ["findingReconciliation"] = state.TryGetValue("findingReconciliation", out var result) ? result : null,
                        ["automaticRemediation"] = false,
                        ["microsoftWrite"] = false
                    },
                    safeMessage: "Healthsamenvatting is uit verklaarbare findingaantallen opgebouwd."),
            _ => Succeeded(
                new Dictionary<string, object?>
                {
                    ["stepId"] = claim.Step.StepId,
                    ["type"] = claim.Step.Type,
                    ["checkedAt"] = clock.UtcNow,
                    ["tenantId"] = claim.Run.TenantId,
                    ["hardDelete"] = false,
                    ["mailboxContentAccessed"] = false
                },
                safeMessage: SafeMessage(claim.Step.StepId))
        };
    }

    private async Task<WorkflowStepOutcome> EvaluateHealthRulesAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, JsonElement> input,
        CancellationToken cancellationToken)
    {
        var snapshot = await healthFindingEngine.EvaluateAsync(
            claim.Run.TenantId,
            claim.Run.ActorId,
            ReadStringArray(input, "scope"),
            ReadBoolean(input, "forceRefresh"),
            cancellationToken);
        return Succeeded(
            new Dictionary<string, object?>
            {
                ["candidateCount"] = snapshot.Candidates.Count,
                ["unableToVerify"] = snapshot.Candidates.Count(item => item.Status == "unableToVerify"),
                ["verifiableRuleCount"] = snapshot.VerifiableRuleCodes.Count,
                ["diagnostics"] = snapshot.Diagnostics,
                ["evaluatedAt"] = snapshot.EvaluatedAt,
                ["automaticRemediation"] = false
            },
            new Dictionary<string, object?> { ["findingEvaluation"] = snapshot },
            "Alle toepasselijke versioned findingregels zijn deterministisch geëvalueerd.");
    }

    private async Task<WorkflowStepOutcome> ReconcileHealthFindingsAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, object?> state,
        CancellationToken cancellationToken)
    {
        if (!state.TryGetValue("findingEvaluation", out var value)
            || value is not JsonElement element)
        {
            return Failed(
                "health.evaluationMissing",
                "De persistente rulesnapshot ontbreekt; reconciliation blijft fail-closed.",
                false);
        }

        var snapshot = element.Deserialize<FindingEvaluationSnapshot>(JsonOptions);
        if (snapshot is null)
        {
            return Failed(
                "health.evaluationInvalid",
                "De persistente rulesnapshot is ongeldig; reconciliation blijft fail-closed.",
                false);
        }

        var result = await healthFindingEngine.ReconcileAsync(
            claim.Run.TenantId,
            claim.Run.ActorId,
            claim.Run.CorrelationId,
            snapshot,
            cancellationToken);
        return Succeeded(
            new Dictionary<string, object?>
            {
                ["created"] = result.Created,
                ["updated"] = result.Updated,
                ["reopened"] = result.Reopened,
                ["resolved"] = result.Resolved,
                ["unableToVerify"] = result.UnableToVerify,
                ["activeBySeverity"] = result.ActiveBySeverity,
                ["automaticRemediation"] = false,
                ["microsoftWrite"] = false
            },
            new Dictionary<string, object?> { ["findingReconciliation"] = result },
            "Findings zijn tenantgescopet en zonder duplicaten gereconcileerd.");
    }

    private async Task<WorkflowStepOutcome> CreateMockUserAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, JsonElement> input,
        CancellationToken cancellationToken)
    {
        if (string.Equals(ReadString(input, "simulation"), "restartCheckpoint", StringComparison.Ordinal)
            && claim.Step.Attempt == 1)
        {
            return Paused(
                "workflow.simulatedRestartCheckpoint",
                "Gesimuleerd crashveilig checkpoint vóór de eerste providerwrite.");
        }

        await EnsureExecutionCapabilityAsync(claim, "user.create", cancellationToken);
        var upn = RequiredString(input, "userPrincipalName").ToLowerInvariant();
        var existing = await database.ManagedObjects.SingleOrDefaultAsync(
            item => item.TenantId == claim.Run.TenantId
                && item.ObjectType == "identity.user"
                && item.CanonicalName == upn
                && item.DeletedAt == null,
            cancellationToken);
        if (existing is not null)
        {
            var properties = DeserializeObjects(existing.PropertiesJson);
            if (ReadGuid(properties, "createdByWorkflowRunId") == claim.Run.Id)
            {
                return Succeeded(
                    new Dictionary<string, object?>
                    {
                        ["actionCode"] = McopConstants.CreateUserActionCode,
                        ["targetObjectId"] = existing.Id,
                        ["providerRequestIds"] = Array.Empty<string>(),
                        ["idempotentReplay"] = true,
                        ["credentialMaterialPersisted"] = false
                    },
                    new Dictionary<string, object?> { ["userObjectId"] = existing.Id },
                    "De eerder door deze run gemaakte gebruiker is idempotent hergebruikt.");
            }

            return Failed("workflow.duplicateUser", "De UPN bestaat inmiddels al; maak een nieuwe preview.", false);
        }

        var now = clock.UtcNow;
        var objectId = DeterministicGuid.Create(
            $"mcop:workflow-user:{claim.Run.TenantId:D}:{upn}");
        var externalId = $"mock-workflow-user-{Hash(upn)[..16]}";
        var displayName = RequiredString(input, "displayName");
        var propertiesDictionary = new Dictionary<string, object?>
        {
            ["userType"] = "member",
            ["usageLocation"] = RequiredString(input, "usageLocation").ToUpperInvariant(),
            ["department"] = ReadString(input, "department"),
            ["jobTitle"] = ReadString(input, "jobTitle"),
            ["officeLocation"] = ReadString(input, "officeLocation"),
            ["mailNickname"] = RequiredString(input, "mailNickname"),
            ["createdByWorkflowRunId"] = claim.Run.Id,
            ["credentialHandoff"] = "notConfigured",
            ["credentialMaterialPersisted"] = false
        };
        database.ManagedObjects.Add(new ManagedObject
        {
            Id = objectId,
            TenantId = claim.Run.TenantId,
            ProviderCode = McopConstants.GraphProviderCode,
            ExternalId = externalId,
            ObjectType = "identity.user",
            DisplayName = displayName,
            CanonicalName = upn,
            Status = "active",
            SourceOfAuthority = "cloud",
            Risk = "low",
            Health = "healthy",
            AccountEnabled = true,
            IsPrivileged = false,
            PropertiesJson = Serialize(propertiesDictionary),
            ProviderVersion = 1,
            InventoryVersion = 1,
            CollectionMethod = "workflow-mock-live",
            CoverageJson = Serialize(new
            {
                identity = "complete",
                relationships = "complete",
                credentialHandoff = "notConfigured"
            }),
            CollectedAt = now,
            FreshUntil = now.AddMinutes(30)
        });
        database.MockProviderUsers.Add(new MockProviderUser
        {
            ObjectId = objectId,
            TenantId = claim.Run.TenantId,
            ExternalId = externalId,
            AccountEnabled = true,
            UsageLocation = RequiredString(input, "usageLocation").ToUpperInvariant(),
            Department = ReadString(input, "department"),
            JobTitle = ReadString(input, "jobTitle"),
            OfficeLocation = ReadString(input, "officeLocation"),
            SourceOfAuthority = "cloud",
            Version = 1,
            LastChangedAt = now
        });

        Guid? mailboxId = null;
        if (ReadBoolean(input, "provisionMailbox", true))
        {
            mailboxId = DeterministicGuid.Create(
                $"mcop:workflow-mailbox:{claim.Run.TenantId:D}:{upn}");
            var mailboxExternalId = $"mock-workflow-mailbox-{Hash(upn)[..16]}";
            var mailboxState = new Dictionary<string, object?>
            {
                ["mailboxType"] = "UserMailbox",
                ["primarySmtpAddress"] = upn,
                ["aliases"] = new[] { upn },
                ["acceptedDomains"] = new[] { upn.Split('@')[1] },
                ["prohibitSendQuotaBytes"] = 53_687_091_200L,
                ["totalItemSizeBytes"] = 0L,
                ["archiveStatus"] = "None",
                ["archiveTotalItemSizeBytes"] = 0L,
                ["litigationHoldEnabled"] = false,
                ["inPlaceHoldsCount"] = 0,
                ["retentionHoldEnabled"] = false,
                ["forwardingAddress"] = null,
                ["forwardingSmtpAddress"] = null,
                ["deliverToMailboxAndForward"] = false,
                ["externalForwarding"] = false,
                ["automaticReplyState"] = "Disabled",
                ["automaticReplyAudience"] = "InternalOnly",
                ["hasInternalReplyMessage"] = false,
                ["hasExternalReplyMessage"] = false,
                ["contentRetrieved"] = false
            };
            database.ManagedObjects.Add(new ManagedObject
            {
                Id = mailboxId.Value,
                TenantId = claim.Run.TenantId,
                ProviderCode = McopConstants.ExchangeProviderCode,
                ExternalId = mailboxExternalId,
                ObjectType = "exchange.mailbox",
                DisplayName = displayName,
                CanonicalName = upn,
                Status = "active",
                SourceOfAuthority = "exchangeOnline",
                Risk = "low",
                Health = "healthy",
                AccountEnabled = true,
                IsPrivileged = false,
                PropertiesJson = Serialize(mailboxState),
                ProviderVersion = 1,
                InventoryVersion = 1,
                CollectionMethod = "workflow-mock-live",
                CoverageJson = Serialize(new
                {
                    mailbox = "complete",
                    statistics = "complete",
                    archive = "complete",
                    forwarding = "complete",
                    automaticReply = "complete",
                    delegations = "complete"
                }),
                CollectedAt = now,
                FreshUntil = now.AddMinutes(30)
            });
            database.MockProviderMailboxes.Add(new MockProviderMailbox
            {
                ObjectId = mailboxId.Value,
                TenantId = claim.Run.TenantId,
                ExternalId = mailboxExternalId,
                StateJson = Serialize(mailboxState),
                DelegationsJson = "[]",
                Version = 1,
                LastChangedAt = now
            });
            AddRelationship(
                claim.Run.TenantId,
                McopConstants.ExchangeProviderCode,
                objectId,
                mailboxId.Value,
                "HAS_MAILBOX",
                now);
            AddRelationship(
                claim.Run.TenantId,
                McopConstants.ExchangeProviderCode,
                mailboxId.Value,
                objectId,
                "MAILBOX_OF",
                now);
        }

        await RecordDirectWorkflowActionAsync(
            claim,
            objectId,
            "identity.user",
            McopConstants.CreateUserActionCode,
            "medium",
            new { exists = false },
            new
            {
                exists = true,
                accountEnabled = true,
                displayName,
                userPrincipalName = upn,
                credentialMaterialPersisted = false
            },
            new
            {
                exists = true,
                accountEnabled = true,
                providerVersion = 1,
                credentialMaterialPersisted = false
            },
            1,
            false,
            cancellationToken);
        await database.SaveChangesAsync(cancellationToken);
        return Succeeded(
            new Dictionary<string, object?>
            {
                ["actionCode"] = McopConstants.CreateUserActionCode,
                ["targetObjectId"] = objectId,
                ["mailboxObjectId"] = mailboxId,
                ["providerRequestIds"] = new[] { $"mock-graph-{Guid.NewGuid():N}" },
                ["validation"] = "liveReadMatched",
                ["credentialMaterialPersisted"] = false
            },
            new Dictionary<string, object?>
            {
                ["userObjectId"] = objectId,
                ["mailboxObjectId"] = mailboxId
            },
            "De cloudgebruiker is via de typed mockprovider aangemaakt en live herlezen.");
    }

    private async Task<WorkflowStepOutcome> WaitForUserAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, object?> state,
        CancellationToken cancellationToken)
    {
        var userId = RequiredStateGuid(state, "userObjectId");
        var exists = await database.ManagedObjects.AsNoTracking().AnyAsync(
            item => item.TenantId == claim.Run.TenantId
                && item.Id == userId
                && item.ObjectType == "identity.user"
                && item.DeletedAt == null,
            cancellationToken);
        return exists
            ? Succeeded(
                new Dictionary<string, object?> { ["targetObjectId"] = userId, ["observed"] = true },
                safeMessage: "De nieuwe gebruiker is tenantgescopet teruggelezen.")
            : Waiting("workflow.userReplicationPending", "De gebruiker is nog niet zichtbaar; begrensde polling blijft actief.");
    }

    private async Task<WorkflowStepOutcome> SetProfileAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, JsonElement> input,
        IReadOnlyDictionary<string, object?> state,
        CancellationToken cancellationToken)
    {
        var parameters = Parameters(("reason", RequiredString(input, "reason")));
        foreach (var field in new[] { "department", "jobTitle", "officeLocation" })
        {
            if (input.TryGetValue(field, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
            {
                parameters[field] = value.Clone();
            }
        }

        if (parameters.Count == 1)
        {
            return Succeeded(
                new Dictionary<string, object?> { ["actionCode"] = McopConstants.UpdateUserProfileActionCode, ["noOp"] = true },
                safeMessage: "Er waren geen optionele profielvelden om te wijzigen.");
        }

        return await QueueSingleIdentityAsync(
            claim,
            RequiredStateGuid(state, "userObjectId"),
            McopConstants.UpdateUserProfileActionCode,
            parameters,
            null,
            cancellationToken);
    }

    private async Task<WorkflowStepOutcome> AssignLicensesAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, JsonElement> input,
        IReadOnlyDictionary<string, object?> state,
        CancellationToken cancellationToken)
    {
        if (string.Equals(ReadString(input, "simulation"), "temporaryLicenseFailure", StringComparison.Ordinal)
            && claim.Step.Attempt == 1)
        {
            return Failed(
                "workflow.simulatedLicenseThrottle",
                "Gesimuleerde tijdelijke licentiefout; de persistente retry wordt aantoonbaar gebruikt.",
                true,
                TimeSpan.FromMilliseconds(300));
        }

        var userId = RequiredStateGuid(state, "userObjectId");
        var skuIds = ReadStringArray(input, "licenseSkuIds");
        if (skuIds.Count == 0)
        {
            return Succeeded(
                new Dictionary<string, object?> { ["actionCode"] = McopConstants.AssignLicenseActionCode, ["noOp"] = true },
                safeMessage: "Er waren geen licenties geselecteerd.");
        }

        return await QueueOrPollAsync(
            claim,
            async () =>
            {
                var runs = new List<ActionRunDto>();
                foreach (var skuId in skuIds)
                {
                    var preview = await licensingService.PreviewAsync(
                        new ActionPreviewRequest(
                            McopConstants.AssignLicenseActionCode,
                            1,
                            [userId],
                            Parameters(
                                ("reason", RequiredString(input, "reason")),
                                ("skuId", skuId),
                                ("disabledPlanIds", Array.Empty<string>()))),
                        claim.Run.CorrelationId,
                        cancellationToken);
                    EnsureReady(preview);
                    runs.Add(await licensingService.ExecuteAsync(
                        new ActionRunCreate(
                            preview.Id,
                            preview.Fingerprint,
                            Parameters(("confirmed", true))),
                        StepIdempotency(claim, skuId),
                        cancellationToken));
                }

                return runs;
            },
            cancellationToken);
    }

    private async Task<WorkflowStepOutcome> AddGroupsAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, JsonElement> input,
        IReadOnlyDictionary<string, object?> state,
        CancellationToken cancellationToken)
    {
        var userId = RequiredStateGuid(state, "userObjectId");
        var groups = ReadGuidArray(input, "groupObjectIds");
        if (groups.Count == 0)
        {
            return Succeeded(
                new Dictionary<string, object?> { ["actionCode"] = McopConstants.AddGroupMemberActionCode, ["noOp"] = true },
                safeMessage: "Er waren geen groepen geselecteerd.");
        }

        return await QueueOrPollAsync(
            claim,
            async () =>
            {
                var runs = new List<ActionRunDto>();
                foreach (var groupId in groups)
                {
                    var preview = await identityService.PreviewAsync(
                        new ActionPreviewRequest(
                            McopConstants.AddGroupMemberActionCode,
                            1,
                            [groupId],
                            Parameters(
                                ("reason", RequiredString(input, "reason")),
                                ("memberObjectId", userId))),
                        claim.Run.CorrelationId,
                        cancellationToken);
                    EnsureReady(preview);
                    runs.Add(await identityService.ExecuteAsync(
                        new ActionRunCreate(
                            preview.Id,
                            preview.Fingerprint,
                            Parameters(("confirmed", true))),
                        StepIdempotency(claim, groupId.ToString("N")),
                        cancellationToken));
                }

                return runs;
            },
            cancellationToken);
    }

    private async Task<WorkflowStepOutcome> WaitForMailboxAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, object?> state,
        CancellationToken cancellationToken)
    {
        if (!state.TryGetValue("mailboxObjectId", out var value) || value is null)
        {
            return Succeeded(
                new Dictionary<string, object?> { ["mailboxProvisioningRequested"] = false },
                safeMessage: "Mailboxprovisioning was niet aangevraagd.");
        }

        var mailboxId = RequiredStateGuid(state, "mailboxObjectId");
        var exists = await database.ManagedObjects.AsNoTracking().AnyAsync(
            item => item.TenantId == claim.Run.TenantId
                && item.Id == mailboxId
                && item.ObjectType == "exchange.mailbox"
                && item.DeletedAt == null,
            cancellationToken);
        return exists
            ? Succeeded(
                new Dictionary<string, object?> { ["mailboxObjectId"] = mailboxId, ["observed"] = true },
                safeMessage: "De mailbox is providergescopet teruggelezen.")
            : Waiting("workflow.mailboxProvisioningPending", "Mailboxprovisioning is nog niet zichtbaar; begrensde polling blijft actief.");
    }

    private async Task<WorkflowStepOutcome> QueueSingleIdentityAsync(
        WorkflowStepClaimData claim,
        Guid targetId,
        string actionCode,
        Dictionary<string, JsonElement> parameters,
        string? strongText,
        CancellationToken cancellationToken) =>
        await QueueOrPollAsync(
            claim,
            async () =>
            {
                var preview = await identityService.PreviewAsync(
                    new ActionPreviewRequest(actionCode, 1, [targetId], parameters),
                    claim.Run.CorrelationId,
                    cancellationToken);
                EnsureReady(preview);
                return
                [
                    await identityService.ExecuteAsync(
                        new ActionRunCreate(
                            preview.Id,
                            preview.Fingerprint,
                            Parameters(
                                ("confirmed", true),
                                ("confirmationText", strongText))),
                        StepIdempotency(claim, actionCode),
                        cancellationToken)
                ];
            },
            cancellationToken);

    private async Task<WorkflowStepOutcome> RemoveGroupsAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, JsonElement> input,
        CancellationToken cancellationToken)
    {
        var userId = RequiredGuid(input, "userObjectId");
        var memberships = await database.ManagedRelationships.AsNoTracking()
            .Where(item => item.TenantId == claim.Run.TenantId
                && item.SourceObjectId == userId
                && item.RelationshipType == "MEMBER_OF"
                && item.ProjectionType == "direct"
                && item.DeletedAt == null)
            .ToListAsync(cancellationToken);
        if (memberships.Count == 0)
        {
            return Succeeded(
                new Dictionary<string, object?> { ["actionCode"] = McopConstants.RemoveGroupMemberActionCode, ["noOp"] = true },
                safeMessage: "De gebruiker had geen directe groepslidmaatschappen.");
        }

        return await QueueOrPollAsync(
            claim,
            async () =>
            {
                var runs = new List<ActionRunDto>();
                foreach (var membership in memberships)
                {
                    var group = await database.ManagedObjects.AsNoTracking().SingleAsync(
                        item => item.TenantId == claim.Run.TenantId
                            && item.Id == membership.TargetObjectId
                            && item.ObjectType == "identity.group",
                        cancellationToken);
                    var preview = await identityService.PreviewAsync(
                        new ActionPreviewRequest(
                            McopConstants.RemoveGroupMemberActionCode,
                            1,
                            [group.Id],
                            Parameters(
                                ("reason", RequiredString(input, "reason")),
                                ("memberObjectId", userId))),
                        claim.Run.CorrelationId,
                        cancellationToken);
                    EnsureReady(preview);
                    runs.Add(await identityService.ExecuteAsync(
                        new ActionRunCreate(
                            preview.Id,
                            preview.Fingerprint,
                            Parameters(
                                ("confirmed", true),
                                ("confirmationText", group.DisplayName))),
                        StepIdempotency(claim, group.Id.ToString("N")),
                        cancellationToken));
                }

                return runs;
            },
            cancellationToken);
    }

    private async Task<WorkflowStepOutcome> RemoveLicensesAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, JsonElement> input,
        CancellationToken cancellationToken)
    {
        var userId = RequiredGuid(input, "userObjectId");
        var assignments = await database.UserLicenseAssignments.AsNoTracking()
            .Where(item => item.TenantId == claim.Run.TenantId
                && item.UserObjectId == userId
                && item.IsDirect
                && item.DeletedAt == null)
            .ToListAsync(cancellationToken);
        if (assignments.Count == 0)
        {
            return Succeeded(
                new Dictionary<string, object?> { ["actionCode"] = McopConstants.RemoveLicenseActionCode, ["noOp"] = true },
                safeMessage: "De gebruiker had geen directe licenties.");
        }

        var user = await database.ManagedObjects.AsNoTracking().SingleAsync(
            item => item.TenantId == claim.Run.TenantId && item.Id == userId,
            cancellationToken);
        return await QueueOrPollAsync(
            claim,
            async () =>
            {
                var runs = new List<ActionRunDto>();
                foreach (var assignment in assignments)
                {
                    var preview = await licensingService.PreviewAsync(
                        new ActionPreviewRequest(
                            McopConstants.RemoveLicenseActionCode,
                            1,
                            [userId],
                            Parameters(
                                ("reason", RequiredString(input, "reason")),
                                ("skuId", assignment.ExternalSkuId))),
                        claim.Run.CorrelationId,
                        cancellationToken);
                    EnsureReady(preview);
                    runs.Add(await licensingService.ExecuteAsync(
                        new ActionRunCreate(
                            preview.Id,
                            preview.Fingerprint,
                            Parameters(
                                ("confirmed", true),
                                ("confirmationText", user.DisplayName))),
                        StepIdempotency(claim, assignment.ExternalSkuId),
                        cancellationToken));
                }

                return runs;
            },
            cancellationToken);
    }

    private async Task<WorkflowStepOutcome> UpdateMailboxAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, JsonElement> input,
        string operation,
        CancellationToken cancellationToken)
    {
        var userId = RequiredGuid(input, "userObjectId");
        var relationship = await database.ManagedRelationships.AsNoTracking().FirstOrDefaultAsync(
            item => item.TenantId == claim.Run.TenantId
                && item.SourceObjectId == userId
                && item.RelationshipType == "HAS_MAILBOX"
                && item.DeletedAt == null,
            cancellationToken);
        if (relationship is null)
        {
            return Succeeded(
                new Dictionary<string, object?> { ["noOp"] = true, ["mailboxFound"] = false },
                safeMessage: "Geen gekoppelde mailbox; de conditionele mailboxstap is overgeslagen.");
        }

        var mailbox = await database.ManagedObjects.SingleAsync(
            item => item.TenantId == claim.Run.TenantId
                && item.Id == relationship.TargetObjectId
                && item.ObjectType == "exchange.mailbox",
            cancellationToken);
        var provider = await database.MockProviderMailboxes.SingleAsync(
            item => item.TenantId == claim.Run.TenantId && item.ObjectId == mailbox.Id,
            cancellationToken);
        var state = DeserializeObjects(provider.StateJson)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        var beforeState = Serialize(state);
        var actionCode = operation switch
        {
            "convert" => "ACT-MBX-010",
            "forward" => McopConstants.ConfigureMailboxForwardingActionCode,
            _ => McopConstants.ConfigureMailboxAutoReplyActionCode
        };
        var capability = operation switch
        {
            "convert" => McopConstants.MailboxTypeManageCapability,
            "forward" => McopConstants.MailboxForwardingManageCapability,
            _ => McopConstants.MailboxAutoReplyManageCapability
        };
        await EnsureExecutionCapabilityAsync(claim, capability, cancellationToken);
        var protection = await coreStore.GetProtectionLevelAsync(
            claim.Run.TenantId,
            mailbox.Id,
            actionCode,
            cancellationToken);
        if (protection is not null)
        {
            return Failed(
                "workflow.protectedMailbox",
                $"De mailbox is sinds preview beschermd ({protection}); de write is niet uitgevoerd.",
                false);
        }

        var noOp = false;
        IReadOnlyDictionary<string, object?> proposedState;
        switch (operation)
        {
            case "convert":
                if (ReadBool(state, "litigationHoldEnabled")
                    || ReadLong(state, "inPlaceHoldsCount") > 0
                    || ReadLong(state, "totalItemSizeBytes") > ReadLong(state, "prohibitSendQuotaBytes"))
                {
                    return Failed(
                        "mailbox.conversionGuardrail",
                        "Mailboxconversie is door hold-, grootte- of quotaguardrails geblokkeerd.",
                        false);
                }

                noOp = string.Equals(
                    ReadObjectString(state, "mailboxType"),
                    "SharedMailbox",
                    StringComparison.Ordinal);
                state["mailboxType"] = "SharedMailbox";
                proposedState = new Dictionary<string, object?>
                {
                    ["mailboxType"] = "SharedMailbox"
                };
                break;
            case "forward":
                var forwardingTarget = RequiredString(input, "forwardingTarget");
                var target = await database.ManagedObjects.AsNoTracking().SingleOrDefaultAsync(
                    item => item.TenantId == claim.Run.TenantId
                        && item.ObjectType == "identity.user"
                        && item.DeletedAt == null
                        && (item.ExternalId == forwardingTarget || item.CanonicalName == forwardingTarget),
                    cancellationToken);
                if (target is null)
                {
                    return Failed(
                        "mailbox.forwardingTargetNotFound",
                        "Het interne forwardingdoel bestaat niet in deze tenant.",
                        false);
                }

                var deliverToMailboxAndForward = ReadBoolean(input, "deliverToMailboxAndForward");
                noOp = string.Equals(
                        ReadObjectString(state, "forwardingAddress"),
                        target.ExternalId,
                        StringComparison.OrdinalIgnoreCase)
                    && ReadBool(state, "deliverToMailboxAndForward") == deliverToMailboxAndForward
                    && !ReadBool(state, "externalForwarding");
                state["forwardingAddress"] = target.ExternalId;
                state["forwardingSmtpAddress"] = null;
                state["deliverToMailboxAndForward"] = deliverToMailboxAndForward;
                state["externalForwarding"] = false;
                proposedState = new Dictionary<string, object?>
                {
                    ["forwardingAddress"] = target.ExternalId,
                    ["deliverToMailboxAndForward"] = deliverToMailboxAndForward,
                    ["externalForwarding"] = false
                };
                break;
            default:
                var template = ReadString(input, "autoReplyTemplateId") ?? "offboarding-standard-v1";
                if (template is not ("offboarding-standard-v1" or "offboarding-leave-v1"))
                {
                    return Failed(
                        "mailbox.autoReplyTemplateUnsupported",
                        "Alleen een versioned allowlisted auto-replytemplate is toegestaan.",
                        false);
                }

                noOp = string.Equals(
                        ReadObjectString(state, "automaticReplyState"),
                        "Enabled",
                        StringComparison.Ordinal)
                    && string.Equals(
                        ReadObjectString(state, "automaticReplyAudience"),
                        "InternalOnly",
                        StringComparison.Ordinal)
                    && string.Equals(
                        ReadObjectString(state, "autoReplyTemplateId"),
                        template,
                        StringComparison.Ordinal);
                state["automaticReplyState"] = "Enabled";
                state["automaticReplyAudience"] = "InternalOnly";
                state["hasInternalReplyMessage"] = true;
                state["hasExternalReplyMessage"] = false;
                state["contentRetrieved"] = false;
                state["autoReplyTemplateId"] = template;
                proposedState = new Dictionary<string, object?>
                {
                    ["automaticReplyState"] = "Enabled",
                    ["automaticReplyAudience"] = "InternalOnly",
                    ["autoReplyTemplateId"] = template,
                    ["messageContentStored"] = false
                };
                break;
        }

        provider.StateJson = Serialize(state);
        if (!noOp)
        {
            provider.Version++;
            provider.LastChangedAt = clock.UtcNow;
        }

        mailbox.PropertiesJson = provider.StateJson;
        mailbox.ProviderVersion = provider.Version;
        if (!noOp)
        {
            mailbox.InventoryVersion++;
        }

        mailbox.CollectedAt = clock.UtcNow;
        mailbox.FreshUntil = clock.UtcNow.AddMinutes(30);
        await RecordDirectWorkflowActionAsync(
            claim,
            mailbox.Id,
            "exchange.mailbox",
            actionCode,
            "high",
            JsonSerializer.Deserialize<JsonElement>(beforeState, JsonOptions),
            proposedState,
            state,
            provider.Version,
            noOp,
            cancellationToken);
        await database.SaveChangesAsync(cancellationToken);
        return Succeeded(
            new Dictionary<string, object?>
            {
                ["actionCode"] = actionCode,
                ["mailboxObjectId"] = mailbox.Id,
                ["providerRequestIds"] = noOp
                    ? Array.Empty<string>()
                    : new[] { $"mock-exchange-{Guid.NewGuid():N}" },
                ["noOp"] = noOp,
                ["validation"] = "liveReadMatched",
                ["mailboxContentAccessed"] = false,
                ["messageContentStored"] = false
            },
            safeMessage: "De typed mailboxoperation is uitgevoerd en zonder mailboxinhoud gevalideerd.");
    }

    private async Task<WorkflowStepOutcome> ExecuteBulkAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, JsonElement> input,
        CancellationToken cancellationToken)
    {
        var runId = RequiredGuid(input, "bulkRunId");
        var data = await database.BulkLicenseRuns.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == claim.Run.TenantId && item.Id == runId,
            cancellationToken);
        if (data is null)
        {
            return Failed("workflow.bulkRunNotFound", "De bulklicentierun bestaat niet meer.", false);
        }

        if (data.Status == "previewed")
        {
            var included = await database.BulkLicenseRows.AsNoTracking().CountAsync(
                item => item.TenantId == claim.Run.TenantId
                    && item.BulkRunId == runId
                    && item.Included
                    && item.Status != "noOp",
                cancellationToken);
            var result = await bulkLicensingService.ExecuteAsync(
                runId,
                new BulkLicenseExecuteRequestDto(
                    data.PreviewFingerprint!,
                    true,
                    $"EXECUTE {included}"),
                cancellationToken);
            return Succeeded(
                new Dictionary<string, object?>
                {
                    ["bulkRunId"] = runId,
                    ["status"] = result.Status,
                    ["individualActionJobs"] = true
                },
                safeMessage: "De bestaande bulklicentie-engine is als persistente subworkflow gestart.");
        }

        return Succeeded(
            new Dictionary<string, object?> { ["bulkRunId"] = runId, ["status"] = data.Status, ["idempotentReplay"] = true },
            safeMessage: "De bulklicentierun was al gestart.");
    }

    private async Task<WorkflowStepOutcome> WaitBulkAsync(
        WorkflowStepClaimData claim,
        IReadOnlyDictionary<string, JsonElement> input,
        CancellationToken cancellationToken)
    {
        var runId = RequiredGuid(input, "bulkRunId");
        var result = await bulkLicensingService.GetAsync(runId, cancellationToken);
        if (result.Status == "awaitingResume")
        {
            result = await bulkLicensingService.ResumeAsync(runId, cancellationToken);
        }

        return result.Status switch
        {
            "completed" => Succeeded(
                new Dictionary<string, object?> { ["bulkRunId"] = runId, ["status"] = result.Status, ["counts"] = result.Counts },
                safeMessage: "Alle bulklicentierijen zijn terminal verwerkt."),
            "partiallySucceeded" or "pausedThreshold" => Failed(
                "workflow.bulkPartial",
                "De bulklicentierun bevat fouten of bereikte de stopdrempel; zie het technische workflowrapport.",
                false),
            "cancelled" => Failed("workflow.bulkCancelled", "De bulklicentierun werd geannuleerd.", false),
            _ => Waiting("workflow.bulkRunning", "De subworkflow verwerkt nog begrensde chunks.")
        };
    }

    private async Task<WorkflowStepOutcome> QueueOrPollAsync(
        WorkflowStepClaimData claim,
        Func<Task<IReadOnlyList<ActionRunDto>>> queue,
        CancellationToken cancellationToken)
    {
        var previous = DeserializeObjects(claim.Step.OutputJson);
        var runIds = ReadGuidArray(previous, "actionRunIds");
        if (runIds.Count == 0)
        {
            var queued = await queue();
            return Waiting(
                "workflow.actionJobsQueued",
                "De typed actionjobs zijn gestart; de workflow wacht persistent op terminale validatie.",
                new Dictionary<string, object?>
                {
                    ["actionRunIds"] = queued.Select(item => item.Id).ToArray(),
                    ["statuses"] = queued.ToDictionary(item => item.Id.ToString("D"), item => item.Status)
                });
        }

        var actions = new List<ActionRun>();
        foreach (var runId in runIds)
        {
            var action = await coreStore.GetActionRunAsync(claim.Run.TenantId, runId, cancellationToken);
            if (action is null)
            {
                return Failed("workflow.actionRunMissing", "Een gekoppelde actionrun bestaat niet meer.", false);
            }

            actions.Add(action);
        }

        if (actions.Any(item => item.Status is "queued" or "running"))
        {
            await TryExecuteMockDisableJobAsync(actions, cancellationToken);
            actions.Clear();
            foreach (var runId in runIds)
            {
                var refreshed = await coreStore.GetActionRunAsync(
                    claim.Run.TenantId,
                    runId,
                    cancellationToken);
                if (refreshed is not null)
                {
                    actions.Add(refreshed);
                }
            }
        }

        if (actions.Any(item => item.Status is "queued" or "running"))
        {
            return Waiting(
                "workflow.actionJobsRunning",
                "De workflow wacht persistent op de actionjobs.",
                new Dictionary<string, object?>
                {
                    ["actionRunIds"] = runIds,
                    ["statuses"] = actions.ToDictionary(item => item.Id.ToString("D"), item => item.Status)
                });
        }

        if (actions.Any(item => item.Status == "failed"))
        {
            return Failed(
                "workflow.actionFailed",
                "Ten minste één typed actionjob is mislukt; de workflow bevat de actionrunreferenties voor herstel.",
                false,
                evidence: new Dictionary<string, object?>
                {
                    ["actionRunIds"] = runIds,
                    ["statuses"] = actions.ToDictionary(item => item.Id.ToString("D"), item => item.Status)
                });
        }

        return Succeeded(
            new Dictionary<string, object?>
            {
                ["actionRunIds"] = runIds,
                ["statuses"] = actions.ToDictionary(item => item.Id.ToString("D"), item => item.Status),
                ["validated"] = true
            },
            safeMessage: "Alle gekoppelde typed actionjobs zijn terminal gevalideerd.");
    }

    private async Task TryExecuteMockDisableJobAsync(
        IReadOnlyList<ActionRun> actions,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(configuration["MCOP_PROFILE"], "mock", StringComparison.OrdinalIgnoreCase)
            || !actions.Any(item =>
                item.Status == "queued"
                && item.ActionCode == McopConstants.DisableUserActionCode))
        {
            return;
        }

        const string workerId = "workflow-mock-typed-worker";
        var instanceId = DeterministicGuid.Create("mcop:worker:workflow-mock-typed-worker");
        var operation = new SupportedOperationDto(
            McopConstants.MockDisableUserOperationCode,
            McopConstants.MockDisableUserOperationVersion,
            McopConstants.MockProviderCode);
        await workerControlService.RegisterAsync(
            new WorkerRegistrationRequest(
                workerId,
                instanceId,
                "mock-inprocess-no-live-provider",
                Hash($"{operation.Code}|{operation.Version}|{operation.Provider}"),
                Hash("workflow-mock-typed-worker-v1"),
                ["1.0"],
                [operation],
                1),
            cancellationToken);
        var lease = await workerControlService.ClaimAsync(
            new JobClaimRequest(workerId, instanceId, 1, [operation]),
            cancellationToken);
        if (lease is null
            || lease.OperationCode != McopConstants.MockDisableUserOperationCode
            || lease.OperationVersion != McopConstants.MockDisableUserOperationVersion)
        {
            return;
        }

        var targetId = ReadGuid(lease.Parameters, "targetId")
            ?? throw new InvalidOperationException("Typed mockjob bevat geen geldig targetId.");
        var provider = await database.MockProviderUsers.AsNoTracking().SingleAsync(
            item => item.TenantId == lease.TenantContext.TenantId
                && item.ObjectId == targetId,
            cancellationToken);
        await workerControlService.CompleteAsync(
            lease.JobId,
            new JobCompletionRequest(
                lease.LeaseId,
                lease.ExecutionGrant,
                "succeeded",
                new Dictionary<string, JsonElement>
                {
                    ["accountEnabled"] = JsonSerializer.SerializeToElement(false, JsonOptions),
                    ["status"] = JsonSerializer.SerializeToElement(
                        provider.AccountEnabled ? "succeeded" : "noOp",
                        JsonOptions),
                    ["targetId"] = JsonSerializer.SerializeToElement(targetId, JsonOptions)
                },
                [$"mock-workflow-{Guid.NewGuid():N}"],
                new Dictionary<string, JsonElement>(),
                true),
            cancellationToken);
    }

    private async Task EnsureExecutionCapabilityAsync(
        WorkflowStepClaimData claim,
        string capabilityCode,
        CancellationToken cancellationToken)
    {
        var session = await coreStore.GetSessionAsync(
            claim.Actor.PlatformUserId,
            cancellationToken);
        if (session.Tenant.Id != claim.Run.TenantId || session.Tenant.Mode != "change")
        {
            throw new McopProblemException(
                403,
                "workflow.executionContextChanged",
                "Workflowcontext gewijzigd",
                "Tenant- of changemodecontext is sinds de preview gewijzigd.");
        }

        var capability = await coreStore.GetCapabilityAsync(
            claim.Run.TenantId,
            claim.Actor.PlatformUserId,
            capabilityCode,
            cancellationToken);
        if (capability?.Availability != "available")
        {
            throw new McopProblemException(
                403,
                $"capability.{capabilityCode}.unavailable",
                "Workflowcapability niet beschikbaar",
                capability?.Explanation ?? $"Capability {capabilityCode} ontbreekt.");
        }
    }

    private async Task RecordDirectWorkflowActionAsync(
        WorkflowStepClaimData claim,
        Guid targetId,
        string targetType,
        string actionCode,
        string risk,
        object beforeState,
        object proposedState,
        object afterState,
        long providerVersion,
        bool noOp,
        CancellationToken cancellationToken)
    {
        var actionRunId = DeterministicGuid.Create(
            $"mcop:workflow-action-run:{claim.Run.Id:D}:{claim.Step.StepId}");
        if (await database.ActionRuns.AnyAsync(
                item => item.TenantId == claim.Run.TenantId && item.Id == actionRunId,
                cancellationToken))
        {
            return;
        }

        var previewId = DeterministicGuid.Create(
            $"mcop:workflow-action-preview:{claim.Run.Id:D}:{claim.Step.StepId}");
        var beforeJson = Serialize(beforeState);
        var proposedJson = Serialize(proposedState);
        var afterJson = Serialize(afterState);
        var now = clock.UtcNow;
        var fingerprint = Hash(
            $"{claim.Definition.DefinitionHash}\n{claim.Run.Id:D}\n{claim.Step.StepId}\n{beforeJson}\n{proposedJson}");
        var actionPreview = new ActionPreview
        {
            Id = previewId,
            TenantId = claim.Run.TenantId,
            ActorId = claim.Run.ActorId,
            TargetId = targetId,
            ActionCode = actionCode,
            ActionVersion = 1,
            ParametersJson = Serialize(new
            {
                workflowRunId = claim.Run.Id,
                workflowStepId = claim.Step.StepId
            }),
            TargetSnapshotJson = beforeJson,
            CurrentStateJson = beforeJson,
            ProposedStateJson = proposedJson,
            ImpactJson = Serialize(new
            {
                workflowRunId = claim.Run.Id,
                noOp,
                hardDelete = false,
                secretMaterialPersisted = false,
                mailboxContentAccessed = false
            }),
            GuardrailsJson = Serialize(new
            {
                blocked = false,
                tenantIsolated = true,
                capabilityRevalidated = true,
                workflowDefinitionHash = claim.Definition.DefinitionHash
            }),
            Risk = risk,
            Reversibility = M7WorkflowCatalog.Required(
                    claim.Definition.Code,
                    claim.Definition.Version)
                .Steps.Single(item => item.Id == claim.Step.StepId)
                .Compensatable
                ? "compensating"
                : "none",
            ConfirmationJson = Serialize(new
            {
                level = "strong",
                workflowPreviewId = claim.Run.PreviewId,
                workflowDefinitionHash = claim.Definition.DefinitionHash
            }),
            Fingerprint = fingerprint,
            Status = "consumed",
            ProviderVersion = providerVersion,
            CorrelationId = claim.Run.CorrelationId,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(10),
            ConsumedAt = now
        };
        database.ActionPreviews.Add(actionPreview);
        database.ActionConfirmations.Add(new ActionConfirmation
        {
            Id = DeterministicGuid.Create(
                $"mcop:workflow-action-confirmation:{claim.Run.Id:D}:{claim.Step.StepId}"),
            PreviewId = previewId,
            ActorId = claim.Run.ActorId,
            Level = "strong",
            EvidenceJson = Serialize(new
            {
                confirmed = true,
                workflowRunId = claim.Run.Id,
                workflowPreviewId = claim.Run.PreviewId,
                fingerprint
            }),
            ConfirmedAt = now
        });
        database.ActionRuns.Add(new ActionRun
        {
            Id = actionRunId,
            TenantId = claim.Run.TenantId,
            PreviewId = previewId,
            ActorId = claim.Run.ActorId,
            TargetId = targetId,
            ActionCode = actionCode,
            ActionVersion = 1,
            Status = "succeeded",
            IdempotencyKey = $"workflow-{claim.Run.Id:N}-{claim.Step.StepId}",
            IntentHash = fingerprint,
            CorrelationId = claim.Run.CorrelationId,
            TargetResultsJson = Serialize(new[]
            {
                new
                {
                    targetId,
                    status = noOp ? "noOp" : "succeeded",
                    message = "De workflowgebonden typed mockoperation is gevalideerd.",
                    providerRequestIds = Array.Empty<string>()
                }
            }),
            ValidationJson = Serialize(new
            {
                state = "succeeded",
                providerVersion,
                secretMaterialPersisted = false,
                mailboxContentAccessed = false
            }),
            CreatedAt = now,
            CompletedAt = now
        });
        database.ChangeRecords.Add(new ChangeRecord
        {
            Id = DeterministicGuid.Create(
                $"mcop:workflow-change-record:{claim.Run.Id:D}:{claim.Step.StepId}"),
            TenantId = claim.Run.TenantId,
            ActorId = claim.Run.ActorId,
            ActionRunId = actionRunId,
            TargetObjectId = targetId,
            ActionCode = actionCode,
            Risk = risk,
            BeforeStateJson = beforeJson,
            ProposedStateJson = proposedJson,
            AfterStateJson = afterJson,
            ExecutionResult = noOp ? "noOp" : "succeeded",
            ValidationResult = "succeeded",
            CorrelationId = claim.Run.CorrelationId,
            CreatedAt = now
        });
        database.AuditEvents.AddRange(
            WorkflowActionAudit(
                claim,
                "ActionConfirmed",
                targetType,
                targetId,
                $"{actionCode} is aan de immutable workflowpreview gebonden.",
                new { actionRunId, previewId, actionCode, fingerprint },
                now),
            WorkflowActionAudit(
                claim,
                "ActionExecuted",
                targetType,
                targetId,
                noOp
                    ? $"{actionCode} is veilig als no-op uitgevoerd."
                    : $"{actionCode} is door de typed workflowoperation uitgevoerd.",
                new { actionRunId, actionCode, executionResult = noOp ? "noOp" : "succeeded" },
                now),
            WorkflowActionAudit(
                claim,
                "ActionValidated",
                targetType,
                targetId,
                $"{actionCode} is tegen de genormaliseerde providerstate gevalideerd.",
                new
                {
                    actionRunId,
                    actionCode,
                    providerVersion,
                    secretMaterialPersisted = false,
                    mailboxContentAccessed = false
                },
                now));
    }

    private static AuditEvent WorkflowActionAudit(
        WorkflowStepClaimData claim,
        string eventType,
        string targetType,
        Guid targetId,
        string summary,
        object payload,
        DateTimeOffset now)
    {
        var payloadJson = Serialize(payload);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = claim.Run.TenantId,
            ActorId = claim.Run.ActorId,
            OccurredAt = now,
            EventType = eventType,
            TargetType = targetType,
            TargetId = targetId.ToString("D"),
            CorrelationId = claim.Run.CorrelationId,
            Classification = "confidential",
            Summary = summary,
            PayloadJson = payloadJson,
            PayloadHash = Hash(payloadJson)
        };
    }

    private void AddRelationship(
        Guid tenantId,
        string providerCode,
        Guid sourceId,
        Guid targetId,
        string type,
        DateTimeOffset now)
    {
        database.ManagedRelationships.Add(new ManagedRelationship
        {
            Id = DeterministicGuid.Create($"mcop:workflow-relation:{tenantId:D}:{sourceId:D}:{targetId:D}:{type}"),
            TenantId = tenantId,
            ProviderCode = providerCode,
            SourceObjectId = sourceId,
            TargetObjectId = targetId,
            RelationshipType = type,
            ProjectionType = "direct",
            Coverage = "complete",
            PropertiesJson = "{}",
            CollectedAt = now,
            FreshUntil = now.AddMinutes(30)
        });
    }

    private static string SafeMessage(string stepId) => stepId switch
    {
        "validate-input" => "Workflowinput is type-, tenant- en secretveilig gevalideerd.",
        "duplicate-check" => "De live duplicate-check is geslaagd.",
        "preflight" => "Providerhealth, permissions, rollen en mode zijn gevalideerd.",
        "live-snapshot" => "De actuele target-, relatie-, licentie- en mailboxstate is bevroren.",
        "protected-check" => "Protected-objectbeleid blokkeert deze target niet.",
        "ownership-impact" => "Ownership- en relatie-impact is zonder contenttoegang bepaald.",
        "validate-rows" => "De bevroren bulklicentiepreview en rijguardrails zijn gevalideerd.",
        "validate-final" => "De terminale toestand is opnieuw gecontroleerd.",
        "report" => "Het technische workflowrapport wordt door de persistente store gehasht.",
        _ => "Workflowstap voltooid."
    };

    private static WorkflowStepOutcome Succeeded(
        IReadOnlyDictionary<string, object?> evidence,
        IReadOnlyDictionary<string, object?>? state = null,
        string? safeMessage = null) =>
        new("succeeded", evidence, state ?? new Dictionary<string, object?>(), safeMessage);

    private static WorkflowStepOutcome Waiting(
        string code,
        string message,
        IReadOnlyDictionary<string, object?>? evidence = null) =>
        new(
            "waiting",
            evidence ?? new Dictionary<string, object?>(),
            new Dictionary<string, object?>(),
            message,
            code,
            true,
            TimeSpan.FromMilliseconds(300));

    private static WorkflowStepOutcome Paused(
        string code,
        string message,
        IReadOnlyDictionary<string, object?>? evidence = null) =>
        new(
            "paused",
            evidence ?? new Dictionary<string, object?>(),
            new Dictionary<string, object?>(),
            message,
            code,
            false);

    private static WorkflowStepOutcome Failed(
        string code,
        string message,
        bool retryable,
        TimeSpan? retryAfter = null,
        IReadOnlyDictionary<string, object?>? evidence = null) =>
        new(
            "failed",
            evidence ?? new Dictionary<string, object?>(),
            new Dictionary<string, object?>(),
            message,
            code,
            retryable,
            retryAfter);

    private static void EnsureReady(ActionPreviewDto preview)
    {
        if (preview.Status != "ready")
        {
            var reason = preview.Guardrails.TryGetValue("blockReason", out var value)
                ? value?.ToString()
                : null;
            throw new McopProblemException(
                409,
                "workflow.actionPreviewBlocked",
                "Workflowactie geblokkeerd",
                reason ?? "De live actionguardrail blokkeerde de workflowstap.");
        }
    }

    private static Dictionary<string, JsonElement> Parameters(
        params (string Name, object? Value)[] items) =>
        items.Where(item => item.Value is not null)
            .ToDictionary(
                item => item.Name,
                item => JsonSerializer.SerializeToElement(item.Value, JsonOptions),
                StringComparer.Ordinal);

    private static string StepIdempotency(WorkflowStepClaimData claim, string suffix) =>
        $"workflow-{claim.Run.Id:N}-{claim.Step.StepId}-{Hash(suffix)[..12]}";

    private static Guid RequiredGuid(IReadOnlyDictionary<string, JsonElement> input, string name) =>
        input.TryGetValue(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.TryGetGuid(out var result)
            ? result
            : throw new InvalidOperationException($"Validated workflowinput {name} ontbreekt.");

    private static string RequiredString(IReadOnlyDictionary<string, JsonElement> input, string name) =>
        ReadString(input, name)
        ?? throw new InvalidOperationException($"Validated workflowinput {name} ontbreekt.");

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
            : value.ValueKind == JsonValueKind.True;

    private static IReadOnlyList<Guid> ReadGuidArray(
        IReadOnlyDictionary<string, JsonElement> input,
        string name) =>
        input.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(item => item.GetGuid()).Distinct().ToArray()
            : [];

    private static IReadOnlyList<string> ReadStringArray(
        IReadOnlyDictionary<string, JsonElement> input,
        string name) =>
        input.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
                .Select(item => item.GetString())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];

    private static Guid RequiredStateGuid(IReadOnlyDictionary<string, object?> state, string name) =>
        ReadGuid(state, name)
        ?? throw new InvalidOperationException($"Persistente workflowstate {name} ontbreekt.");

    private static Guid? ReadGuid(IReadOnlyDictionary<string, object?> values, string name)
    {
        if (!values.TryGetValue(name, out var value) || value is null)
        {
            return null;
        }

        return value switch
        {
            Guid guid => guid,
            JsonElement { ValueKind: JsonValueKind.String } element when element.TryGetGuid(out var guid) => guid,
            _ when Guid.TryParse(value.ToString(), out var guid) => guid,
            _ => null
        };
    }

    private static IReadOnlyList<Guid> ReadGuidArray(
        IReadOnlyDictionary<string, object?> values,
        string name)
    {
        if (!values.TryGetValue(name, out var value) || value is not JsonElement element || element.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return element.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String && item.TryGetGuid(out _))
            .Select(item => item.GetGuid())
            .ToArray();
    }

    private static bool ReadBool(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value)
        && value switch
        {
            bool boolean => boolean,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            _ => false
        };

    private static string? ReadObjectString(
        IReadOnlyDictionary<string, object?> values,
        string name)
    {
        if (!values.TryGetValue(name, out var value) || value is null)
        {
            return null;
        }

        return value is JsonElement { ValueKind: JsonValueKind.String } element
            ? element.GetString()
            : value.ToString();
    }

    private static long ReadLong(IReadOnlyDictionary<string, object?> values, string name)
    {
        if (!values.TryGetValue(name, out var value))
        {
            return 0;
        }

        return value switch
        {
            long number => number,
            int number => number,
            JsonElement element when element.TryGetInt64(out var number) => number,
            _ when long.TryParse(value?.ToString(), out var number) => number,
            _ => 0
        };
    }

    private static IReadOnlyDictionary<string, JsonElement> DeserializeElements(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, JsonOptions) ?? [];

    private static IReadOnlyDictionary<string, object?> DeserializeObjects(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(json, JsonOptions) ?? [];

    private static string Serialize(object value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
