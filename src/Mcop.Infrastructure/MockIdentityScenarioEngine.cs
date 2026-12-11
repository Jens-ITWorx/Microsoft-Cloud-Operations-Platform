using System.Globalization;
using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

internal static class MockIdentityScenarioEngine
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<ProviderInventoryPage> GetPageAsync(
        McopDbContext database,
        Guid tenantId,
        string scenario,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (McopConstants.IdentityGovernanceInventoryScopes.Contains(request.Scope)
            || McopConstants.GraphCollaborationInventoryScopes.Contains(request.Scope)
            || McopConstants.DeviceInventoryScopes.Contains(request.Scope)
            || McopConstants.GraphSecurityOperationsInventoryScopes.Contains(request.Scope))
        {
            return GovernancePage(scenario, request);
        }

        if (request.Scope is not (McopConstants.DefaultInventoryScope or McopConstants.GroupInventoryScope))
        {
            return Error("unsupported", "inventory.scopeUnsupported", "Gebruik de users- of groups-scope.", false);
        }

        if (scenario == "slow")
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        var scenarioError = ScenarioError(scenario, request.Scope);
        if (scenarioError is not null)
        {
            if (scenario == "throttling" && request.Attempt >= 3)
            {
                scenarioError = null;
            }
            else
            {
                return scenarioError;
            }
        }

        if (scenario == "invalid-delta-state"
            && request.Mode == "delta"
            && request.Cursor is not null
            && request.Continuation is null)
        {
            return new ProviderInventoryPage(
                [],
                null,
                null,
                new NormalizedProviderError(
                    "provider",
                    "syncStateNotFound",
                    "De delta state is ongeldig; een gecontroleerde full sync is vereist.",
                    false,
                    null,
                    McopConstants.GraphProviderCode,
                    null),
                true,
                true);
        }

        if (scenario == "partial-sync" && request.Continuation is not null)
        {
            return Error(
                "provider",
                "partialPageFailure",
                "Een vervolgpaginarequest faalde; eerder verwerkte objecten blijven geldig.",
                false);
        }

        if (request.Mode == "delta"
            && request.Cursor is not null
            && request.Continuation is null)
        {
            return await DeltaPageAsync(database, tenantId, scenario, request.Scope, cancellationToken);
        }

        var objectType = request.Scope == McopConstants.GroupInventoryScope
            ? "identity.group"
            : "identity.user";
        var offset = ParseOffset(request.Continuation, request.Scope);
        var pageSize = scenario == "partial-sync" ? 3 : 50;
        var objects = await database.ManagedObjects
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId
                && item.ProviderCode == McopConstants.GraphProviderCode
                && item.ObjectType == objectType
                && item.DeletedAt == null)
            .OrderBy(item => item.ExternalId)
            .Skip(offset)
            .Take(pageSize + 1)
            .ToListAsync(cancellationToken);
        var hasMore = objects.Count > pageSize;
        var pageItems = objects.Take(pageSize).ToArray();
        var providerItems = new List<ProviderInventoryObject>(pageItems.Length);
        foreach (var item in pageItems)
        {
            providerItems.Add(await MapAsync(database, item, request.Mode, cancellationToken));
        }

        var next = hasMore
            ? $"mock:{request.Scope}:{offset + pageSize}"
            : null;
        var delta = hasMore
            ? null
            : $"mock-delta:{request.Scope}:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}";
        return new ProviderInventoryPage(
            providerItems,
            next,
            delta,
            null,
            false,
            !hasMore);
    }

    public static async Task<ProviderInventoryObject?> RefreshObjectAsync(
        McopDbContext database,
        Guid tenantId,
        string scenario,
        string externalId,
        string objectType,
        CancellationToken cancellationToken)
    {
        ThrowForUnavailableScenario(scenario, objectType);
        var managed = await database.ManagedObjects
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.TenantId == tenantId
                && item.ProviderCode == McopConstants.GraphProviderCode
                && item.ExternalId == externalId
                && item.ObjectType == objectType,
                cancellationToken);
        return managed is null ? null : await MapAsync(database, managed, "live", cancellationToken);
    }

    public static async Task<ProviderIdentityActionResult> ExecuteAsync(
        McopDbContext database,
        Guid tenantId,
        string scenario,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken)
    {
        ThrowForUnavailableScenario(scenario, request.TargetObjectType);
        if (scenario is "throttling" or "replication-delay")
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
        }

        var managed = await database.ManagedObjects.SingleOrDefaultAsync(
            item => item.TenantId == tenantId
                && item.ProviderCode == McopConstants.GraphProviderCode
                && item.ExternalId == request.TargetExternalId
                && item.ObjectType == request.TargetObjectType,
            cancellationToken)
            ?? throw new ProviderIdentityActionException("objectNotFound", "Het providerobject bestaat niet meer.");
        var noOp = false;
        var validationState = "succeeded";
        var validationExplanation = "De providerstate is live herlezen en komt overeen met de gewenste toestand.";

        if (request.TargetObjectType == "identity.user")
        {
            var user = await database.MockProviderUsers.SingleAsync(
                item => item.TenantId == tenantId && item.ObjectId == managed.Id,
                cancellationToken);
            if (user.Version != request.ExpectedProviderVersion)
            {
                throw new ProviderIdentityActionException("preview.stale", "De providerstate wijzigde na de preview.");
            }

            switch (request.ActionCode)
            {
                case McopConstants.DisableUserActionCode:
                    noOp = !user.AccountEnabled;
                    user.AccountEnabled = false;
                    break;
                case McopConstants.EnableUserActionCode:
                    noOp = user.AccountEnabled;
                    user.AccountEnabled = true;
                    break;
                case McopConstants.RevokeSessionsActionCode:
                    validationState = "pendingExternal";
                    validationExplanation = "Microsoft accepteerde de intrekking; sessieverval is eventual en kan enkele minuten duren.";
                    break;
                case McopConstants.SetUsageLocationActionCode:
                    var location = RequiredString(request.Parameters, "usageLocation").ToUpperInvariant();
                    noOp = string.Equals(user.UsageLocation, location, StringComparison.Ordinal);
                    user.UsageLocation = location;
                    break;
                case McopConstants.UpdateUserProfileActionCode:
                    noOp = ApplyProfile(user, request.Parameters);
                    break;
                case McopConstants.RefreshObjectActionCode:
                    noOp = true;
                    break;
                default:
                    throw new ProviderIdentityActionException("actionUnsupported", "De provideroperation is niet allowlisted.");
            }

            if (!noOp && request.ActionCode != McopConstants.RevokeSessionsActionCode)
            {
                user.Version++;
                user.LastChangedAt = DateTimeOffset.UtcNow;
            }
        }
        else if (request.TargetObjectType == "identity.group")
        {
            var group = await database.MockProviderGroups.SingleAsync(
                item => item.TenantId == tenantId && item.ObjectId == managed.Id,
                cancellationToken);
            if (group.Version != request.ExpectedProviderVersion)
            {
                throw new ProviderIdentityActionException("preview.stale", "De providerstate wijzigde na de preview.");
            }

            if (request.ActionCode == McopConstants.RefreshObjectActionCode)
            {
                noOp = true;
            }
            else
            {
                if (group.ReadOnly || group.MembershipType == "dynamic" || group.SourceOfAuthority != "cloud")
                {
                    throw new ProviderIdentityActionException("group.readOnly", "Dit groeptype ondersteunt geen directe cloudlidwijziging.");
                }

                var memberId = RequiredGuid(request.Parameters, "memberObjectId");
                var member = await database.ManagedObjects.AsNoTracking().SingleOrDefaultAsync(
                    item => item.TenantId == tenantId && item.Id == memberId && item.DeletedAt == null,
                    cancellationToken)
                    ?? throw new ProviderIdentityActionException("memberNotFound", "Het geselecteerde lid bestaat niet in deze tenant.");
                var membership = await database.MockProviderMemberships.SingleOrDefaultAsync(
                    item => item.TenantId == tenantId
                        && item.GroupObjectId == group.ObjectId
                        && item.MemberObjectId == memberId
                        && item.Direct,
                    cancellationToken);
                if (request.ActionCode == McopConstants.AddGroupMemberActionCode)
                {
                    noOp = membership is not null;
                    if (membership is null)
                    {
                        database.MockProviderMemberships.Add(new MockProviderMembership
                        {
                            Id = DeterministicGuid.Create($"mcop:mock-membership:{tenantId:D}:{group.ObjectId:D}:{memberId:D}:True"),
                            TenantId = tenantId,
                            GroupObjectId = group.ObjectId,
                            MemberObjectId = memberId,
                            Direct = true,
                            Version = 1,
                            LastChangedAt = DateTimeOffset.UtcNow
                        });
                    }
                }
                else if (request.ActionCode == McopConstants.RemoveGroupMemberActionCode)
                {
                    noOp = membership is null;
                    if (membership is not null)
                    {
                        database.MockProviderMemberships.Remove(membership);
                    }
                }
                else
                {
                    throw new ProviderIdentityActionException("actionUnsupported", "De provideroperation is niet allowlisted.");
                }

                if (!noOp)
                {
                    group.Version++;
                    group.LastChangedAt = DateTimeOffset.UtcNow;
                }

                _ = member;
            }
        }
        else if (request.TargetObjectType == "device.managed")
        {
            if (managed.ProviderVersion != request.ExpectedProviderVersion)
            {
                throw new ProviderIdentityActionException("preview.stale", "De providerstate wijzigde na de preview.");
            }

            if (request.ActionCode is not (
                McopConstants.SyncDeviceActionCode
                or McopConstants.RestartDeviceActionCode))
            {
                throw new ProviderIdentityActionException(
                    "actionUnsupported",
                    "De device-provideroperation is niet allowlisted.");
            }

            var properties = new Dictionary<string, object?>(
                DeserializeProperties(managed.PropertiesJson),
                StringComparer.Ordinal);
            properties["lastRequestedAction"] = request.ActionCode == McopConstants.SyncDeviceActionCode
                ? "syncDevice"
                : "rebootNow";
            properties["actionState"] = "pending";
            properties["physicalCompletion"] = "unknown";
            properties["actionRequestedAt"] = DateTimeOffset.UtcNow;
            managed.PropertiesJson = JsonSerializer.Serialize(properties, JsonOptions);
            managed.ProviderVersion++;
            managed.InventoryVersion++;
            managed.CollectedAt = DateTimeOffset.UtcNow;
            managed.FreshUntil = DateTimeOffset.UtcNow.AddMinutes(30);
            validationState = "pendingExternal";
            validationExplanation = request.ActionCode == McopConstants.SyncDeviceActionCode
                ? "De mockprovider accepteerde de syncopdracht; fysiek devicecontact blijft eventual."
                : "De mockprovider accepteerde de herstartopdracht; fysieke herstart is niet direct bewezen.";
        }
        else
        {
            throw new ProviderIdentityActionException("targetTypeUnsupported", "Het doeltype wordt niet ondersteund.");
        }

        await database.SaveChangesAsync(cancellationToken);
        var refreshed = await RefreshObjectAsync(
            database,
            tenantId,
            "healthy",
            request.TargetExternalId,
            request.TargetObjectType,
            cancellationToken)
            ?? throw new ProviderIdentityActionException("validationFailed", "Het object kon niet worden gevalideerd.");
        var providerRequestIds = scenario == "replication-delay"
            ? new[] { "mock-graph-replication-check-1", $"mock-graph-{Guid.NewGuid():N}" }
            : new[] { $"mock-graph-{Guid.NewGuid():N}" };
        if (scenario == "replication-delay")
        {
            validationExplanation = "De eerste providerread liep achter; na een begrensde herleescontrole kwam de doelstate overeen.";
        }

        return new ProviderIdentityActionResult(
            noOp ? "noOp" : validationState == "pendingExternal" ? "accepted" : "succeeded",
            refreshed,
            refreshed.Relationships ?? [],
            providerRequestIds,
            validationState,
            validationExplanation);
    }

    private static async Task<ProviderInventoryPage> DeltaPageAsync(
        McopDbContext database,
        Guid tenantId,
        string scenario,
        string scope,
        CancellationToken cancellationToken)
    {
        if (scenario != "delta-add-update-delete")
        {
            return new ProviderInventoryPage(
                [],
                null,
                $"mock-delta:{scope}:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                null,
                false,
                true);
        }

        var objectType = scope == McopConstants.GroupInventoryScope ? "identity.group" : "identity.user";
        var existing = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.ObjectType == objectType && item.DeletedAt == null)
            .OrderBy(item => item.ExternalId)
            .Take(2)
            .ToListAsync(cancellationToken);
        var items = new List<ProviderInventoryObject>();
        if (existing.Count > 0)
        {
            var updated = await MapAsync(database, existing[0], "delta", cancellationToken);
            items.Add(updated with
            {
                DisplayName = updated.DisplayName + " (delta bijgewerkt)",
                ProviderVersion = updated.ProviderVersion + 1
            });
        }

        var addedExternalId = scope == McopConstants.GroupInventoryScope
            ? "mock-delta-added-group"
            : "mock-delta-added-user";
        items.Add(new ProviderInventoryObject(
            addedExternalId,
            objectType,
            scope == McopConstants.GroupInventoryScope ? "Delta Added Group" : "Delta Added User",
            scope == McopConstants.GroupInventoryScope ? null : "delta.added@northwind.example",
            "active",
            "cloud",
            "low",
            "healthy",
            true,
            false,
            scope == McopConstants.GroupInventoryScope
                ? new Dictionary<string, object?> { ["groupKind"] = "security", ["membershipType"] = "assigned" }
                : new Dictionary<string, object?> { ["userType"] = "member", ["usageLocation"] = "BE" },
            1,
            false,
            "delta"));
        if (existing.Count > 1)
        {
            items.Add(new ProviderInventoryObject(
                existing[1].ExternalId,
                objectType,
                existing[1].DisplayName,
                existing[1].CanonicalName,
                "deleted",
                existing[1].SourceOfAuthority,
                existing[1].Risk,
                "attention",
                false,
                existing[1].IsPrivileged,
                new Dictionary<string, object?> { ["removed"] = true },
                existing[1].ProviderVersion + 1,
                true,
                "delta"));
        }

        return new ProviderInventoryPage(
            items,
            null,
            $"mock-delta:{scope}:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            null,
            false,
            true);
    }

    private static async Task<ProviderInventoryObject> MapAsync(
        McopDbContext database,
        ManagedObject managed,
        string collectionMethod,
        CancellationToken cancellationToken)
    {
        if (managed.ObjectType == "identity.user")
        {
            var provider = await database.MockProviderUsers.AsNoTracking().SingleOrDefaultAsync(
                item => item.TenantId == managed.TenantId && item.ObjectId == managed.Id,
                cancellationToken);
            var stored = DeserializeProperties(managed.PropertiesJson);
            var properties = new Dictionary<string, object?>(stored, StringComparer.Ordinal)
            {
                ["usageLocation"] = provider?.UsageLocation,
                ["department"] = provider?.Department,
                ["jobTitle"] = provider?.JobTitle,
                ["officeLocation"] = provider?.OfficeLocation,
                ["managerObjectId"] = provider?.ManagerObjectId,
                ["onPremisesSyncEnabled"] = provider?.SourceOfAuthority == "hybridOnPremises"
            };
            var relationships = provider?.ManagerObjectId is Guid managerId
                ? new[]
                {
                    await RelationshipAsync(database, managed, managerId, "MANAGED_BY", "direct", "complete", null, cancellationToken)
                }
                : [];
            return new ProviderInventoryObject(
                managed.ExternalId,
                managed.ObjectType,
                managed.DisplayName,
                managed.CanonicalName,
                provider?.AccountEnabled == false ? "disabled" : managed.Status == "deleted" ? "deleted" : "active",
                provider?.SourceOfAuthority ?? managed.SourceOfAuthority,
                managed.Risk,
                managed.Health,
                provider?.AccountEnabled ?? managed.AccountEnabled,
                managed.IsPrivileged,
                properties,
                provider?.Version ?? managed.ProviderVersion,
                managed.DeletedAt is not null,
                collectionMethod,
                DeserializeCoverage(managed.CoverageJson),
                relationships);
        }

        if (managed.ObjectType != "identity.group")
        {
            return new ProviderInventoryObject(
                managed.ExternalId,
                managed.ObjectType,
                managed.DisplayName,
                managed.CanonicalName,
                managed.Status,
                managed.SourceOfAuthority,
                managed.Risk,
                managed.Health,
                managed.AccountEnabled,
                managed.IsPrivileged,
                DeserializeProperties(managed.PropertiesJson),
                managed.ProviderVersion,
                managed.DeletedAt is not null,
                collectionMethod,
                DeserializeCoverage(managed.CoverageJson),
                []);
        }

        var group = await database.MockProviderGroups.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == managed.TenantId && item.ObjectId == managed.Id,
            cancellationToken);
        var groupProperties = new Dictionary<string, object?>(DeserializeProperties(managed.PropertiesJson), StringComparer.Ordinal)
        {
            ["groupKind"] = group?.GroupKind,
            ["membershipType"] = group?.MembershipType,
            ["mailEnabled"] = group?.MailEnabled,
            ["securityEnabled"] = group?.SecurityEnabled,
            ["readOnly"] = group?.ReadOnly
        };
        var memberships = await database.MockProviderMemberships.AsNoTracking()
            .Where(item => item.TenantId == managed.TenantId && item.GroupObjectId == managed.Id && item.Direct)
            .ToListAsync(cancellationToken);
        var relations = new List<ProviderInventoryRelationship>();
        foreach (var membership in memberships)
        {
            relations.Add(await RelationshipAsync(
                database,
                managed,
                membership.MemberObjectId,
                "HAS_MEMBER",
                "direct",
                "complete",
                null,
                cancellationToken));
        }

        var ownerId = DeterministicGuid.Create("mcop:user:mock-user-010");
        var partialOwnerCoverage = group?.GroupKind == "microsoft365";
        relations.Add(await RelationshipAsync(
            database,
            managed,
            ownerId,
            "OWNED_BY",
            "direct",
            partialOwnerCoverage ? "partial" : "complete",
            partialOwnerCoverage ? "servicePrincipalOwnerNotReturnedByV1" : null,
            cancellationToken));
        return new ProviderInventoryObject(
            managed.ExternalId,
            managed.ObjectType,
            managed.DisplayName,
            managed.CanonicalName,
            managed.DeletedAt is null ? "active" : "deleted",
            group?.SourceOfAuthority ?? managed.SourceOfAuthority,
            managed.Risk,
            managed.Health,
            true,
            managed.IsPrivileged,
            groupProperties,
            group?.Version ?? managed.ProviderVersion,
            managed.DeletedAt is not null,
            collectionMethod,
            DeserializeCoverage(managed.CoverageJson),
            relations);
    }

    private static async Task<ProviderInventoryRelationship> RelationshipAsync(
        McopDbContext database,
        ManagedObject source,
        Guid targetId,
        string relationshipType,
        string projectionType,
        string coverage,
        string? coverageReason,
        CancellationToken cancellationToken)
    {
        var target = await database.ManagedObjects.AsNoTracking().SingleAsync(
            item => item.TenantId == source.TenantId && item.Id == targetId,
            cancellationToken);
        return new ProviderInventoryRelationship(
            source.ExternalId,
            source.ObjectType,
            target.ExternalId,
            target.ObjectType,
            relationshipType,
            projectionType,
            coverage,
            coverageReason,
            new Dictionary<string, object?>());
    }

    private static int ParseOffset(string? continuation, string scope)
    {
        if (continuation is null)
        {
            return 0;
        }

        var parts = continuation.Split(':', StringSplitOptions.None);
        if (parts.Length != 3
            || parts[0] != "mock"
            || parts[1] != scope
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
            || offset < 0)
        {
            throw new InvalidOperationException("Invalid mock continuation.");
        }

        return offset;
    }

    private static ProviderInventoryPage? ScenarioError(string scenario, string scope) => scenario switch
    {
        "expired-token" => Error("authentication", "tokenExpired", "De delegated providersessie is verlopen.", false),
        "wrong-tenant" => Error("authorization", "wrongTenant", "De provider hoort bij een andere tenant.", false),
        "missing-permission" => Error(
            "authorization",
            "missingPermission",
            $"{PermissionForScope(scope)} ontbreekt voor {scope} inventory.",
            false),
        "provider-unavailable" => Error("provider", "providerUnavailable", "De provider is tijdelijk niet beschikbaar.", true, 1),
        "throttling" => Error("throttling", "TooManyRequests", "De provider vraagt om begrensd later opnieuw proberen.", true, 0),
        _ => null
    };

    private static string PermissionForScope(string scope) =>
        scope switch
        {
            McopConstants.GroupInventoryScope => "GroupMember.Read.All",
            McopConstants.DirectoryRoleDefinitionsInventoryScope => "RoleManagement.Read.Directory",
            McopConstants.DirectoryRoleAssignmentsInventoryScope => "RoleAssignmentSchedule.Read.Directory",
            McopConstants.DirectoryRoleEligibilitiesInventoryScope => "RoleEligibilitySchedule.Read.Directory",
            McopConstants.AuthenticationMethodsInventoryScope => "AuditLog.Read.All",
            McopConstants.ConditionalAccessInventoryScope => "Policy.Read.All",
            McopConstants.AccessReviewsInventoryScope => "AccessReview.Read.All",
            McopConstants.ApplicationsInventoryScope or
            McopConstants.ServicePrincipalsInventoryScope => "Application.Read.All",
            McopConstants.ConsentGrantsInventoryScope => "Directory.Read.All",
            McopConstants.TeamsInventoryScope => "Team.ReadBasic.All",
            McopConstants.ChannelsInventoryScope => "ChannelMember.Read.All",
            McopConstants.SharePointInventoryScope => "Sites.Read.All",
            McopConstants.OneDriveInventoryScope => "Reports.Read.All",
            McopConstants.ManagedDevicesInventoryScope => "DeviceManagementManagedDevices.Read.All",
            McopConstants.DirectoryDevicesInventoryScope => "Device.Read.All",
            McopConstants.AutopilotDevicesInventoryScope => "DeviceManagementServiceConfig.Read.All",
            McopConstants.DeviceComplianceInventoryScope or
            McopConstants.DeviceConfigurationsInventoryScope => "DeviceManagementConfiguration.Read.All",
            McopConstants.DeviceApplicationsInventoryScope => "DeviceManagementApps.Read.All",
            McopConstants.M365ServiceHealthInventoryScope => "ServiceHealth.Read.All",
            McopConstants.DefenderIncidentsInventoryScope => "SecurityIncident.Read.All",
            McopConstants.DefenderAlertsInventoryScope => "SecurityAlert.Read.All",
            McopConstants.PurviewCasesInventoryScope => "eDiscovery.Read.All",
            McopConstants.PurviewRetentionInventoryScope => "RecordsManagement.Read.All",
            _ => "User.Read.All"
        };

    private static ProviderInventoryPage GovernancePage(
        string scenario,
        ProviderInventoryRequest request)
    {
        if (request.Mode == "delta")
        {
            return Error(
                "unsupported",
                "inventory.deltaUnsupported",
                "Deze metadata-collectie gebruikt een volledige reconciliation.",
                false);
        }

        var scenarioError = ScenarioError(scenario, request.Scope);
        if (scenarioError is not null
            && !(scenario == "throttling" && request.Attempt >= 3))
        {
            return scenarioError;
        }

        if (scenario == "partial-sync" && request.Continuation is not null)
        {
            return Error(
                "provider",
                "partialPageFailure",
                "Een vervolgpaginarequest faalde; eerder verwerkte metadataobjecten blijven geldig.",
                false);
        }

        var all = GovernanceFixtures(request.Scope);
        var offset = ParseOffset(request.Continuation, request.Scope);
        var pageSize = scenario == "partial-sync" ? 1 : 50;
        var items = all.Skip(offset).Take(pageSize).ToArray();
        var next = offset + items.Length < all.Count
            ? $"mock:{request.Scope}:{offset + items.Length}"
            : null;
        return new ProviderInventoryPage(items, next, null, null, false, next is null);
    }

    private static IReadOnlyList<ProviderInventoryObject> GovernanceFixtures(string scope)
    {
        var now = DateTimeOffset.UtcNow;
        return scope switch
        {
            McopConstants.DirectoryRoleDefinitionsInventoryScope =>
            [
                GovernanceObject(
                    "role-global-admin",
                    "identity.directoryRole",
                    "Global Administrator",
                    true,
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["description"] = "Fictieve tenantbrede beheerrol.",
                        ["isBuiltIn"] = true,
                        ["isEnabled"] = true,
                        ["templateId"] = "mock-role-template-global-admin",
                        ["version"] = "1"
                    }),
                GovernanceObject(
                    "role-security-reader",
                    "identity.directoryRole",
                    "Security Reader",
                    false,
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["description"] = "Fictieve read-only beveiligingsrol.",
                        ["isBuiltIn"] = true,
                        ["isEnabled"] = true,
                        ["templateId"] = "mock-role-template-security-reader",
                        ["version"] = "1"
                    })
            ],
            McopConstants.DirectoryRoleAssignmentsInventoryScope =>
            [
                GovernanceObject(
                    "assignment-global-admin-alex",
                    "identity.roleAssignment",
                    "Alex Admin — Global Administrator",
                    true,
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["principalId"] = "mock-principal-alex-admin",
                        ["roleDefinitionId"] = "role-global-admin",
                        ["directoryScopeId"] = "/",
                        ["assignmentType"] = "Assigned",
                        ["memberType"] = "Direct",
                        ["startDateTime"] = now.AddDays(-120),
                        ["endDateTime"] = (DateTimeOffset?)null,
                        ["permanent"] = true
                    })
            ],
            McopConstants.DirectoryRoleEligibilitiesInventoryScope =>
            [
                GovernanceObject(
                    "eligibility-security-reader-nora",
                    "identity.roleEligibility",
                    "Nora Reviewer — Security Reader",
                    true,
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["principalId"] = "mock-principal-nora-reviewer",
                        ["roleDefinitionId"] = "role-security-reader",
                        ["directoryScopeId"] = "/",
                        ["memberType"] = "Direct",
                        ["startDateTime"] = now.AddDays(-30),
                        ["endDateTime"] = now.AddDays(60),
                        ["permanent"] = false
                    })
            ],
            McopConstants.AuthenticationMethodsInventoryScope =>
            [
                GovernanceObject(
                    "auth-alex-admin",
                    "identity.authenticationRegistration",
                    "Alex Admin",
                    true,
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["userPrincipalName"] = "alex.admin@northwind.example",
                        ["isAdmin"] = true,
                        ["isMfaCapable"] = true,
                        ["isMfaRegistered"] = true,
                        ["isPasswordlessCapable"] = true,
                        ["isSsprCapable"] = true,
                        ["methodsRegistered"] = new[] { "microsoftAuthenticatorPush", "passKeyDeviceBound" },
                        ["systemPreferredAuthenticationMethods"] = new[] { "push" }
                    }),
                GovernanceObject(
                    "auth-legacy-admin",
                    "identity.authenticationRegistration",
                    "Legacy Admin",
                    true,
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["userPrincipalName"] = "legacy.admin@northwind.example",
                        ["isAdmin"] = true,
                        ["isMfaCapable"] = false,
                        ["isMfaRegistered"] = false,
                        ["isPasswordlessCapable"] = false,
                        ["isSsprCapable"] = false,
                        ["methodsRegistered"] = Array.Empty<string>(),
                        ["systemPreferredAuthenticationMethods"] = Array.Empty<string>()
                    })
            ],
            McopConstants.GuestsInventoryScope =>
            [
                GovernanceObject(
                    "guest-accepted",
                    "identity.guest",
                    "Adele Partner",
                    false,
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["userPrincipalName"] = "adele_partner#EXT#@northwind.example",
                        ["mail"] = "adele@partner.example",
                        ["userType"] = "Guest",
                        ["externalUserState"] = "Accepted",
                        ["createdDateTime"] = now.AddDays(-45)
                    }),
                GovernanceObject(
                    "guest-pending",
                    "identity.guest",
                    "Pending Guest",
                    false,
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["userPrincipalName"] = "pending_guest#EXT#@northwind.example",
                        ["mail"] = "pending@partner.example",
                        ["userType"] = "Guest",
                        ["externalUserState"] = "PendingAcceptance",
                        ["createdDateTime"] = now.AddDays(-95)
                    })
            ],
            McopConstants.ConditionalAccessInventoryScope =>
            [
                GovernanceObject(
                    "ca-admin-mfa",
                    "identity.conditionalAccessPolicy",
                    "Require phishing-resistant MFA for admins",
                    true,
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["state"] = "enabled",
                        ["createdDateTime"] = now.AddDays(-200),
                        ["modifiedDateTime"] = now.AddDays(-7),
                        ["conditions"] = new { users = new { includeRoles = new[] { "role-global-admin" }, excludeUsers = new[] { "break-glass-1" } } },
                        ["grantControls"] = new { @operator = "AND", authenticationStrength = new { id = "phishing-resistant" } },
                        ["sessionControls"] = new { signInFrequency = new { value = 12, type = "hours" } }
                    }),
                GovernanceObject(
                    "ca-legacy-block-report",
                    "identity.conditionalAccessPolicy",
                    "Block legacy authentication",
                    false,
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["state"] = "enabledForReportingButNotEnforced",
                        ["createdDateTime"] = now.AddDays(-14),
                        ["modifiedDateTime"] = now.AddDays(-2),
                        ["conditions"] = new { clientAppTypes = new[] { "exchangeActiveSync", "other" } },
                        ["grantControls"] = new { @operator = "OR", builtInControls = new[] { "block" } }
                    })
            ],
            McopConstants.AccessReviewsInventoryScope =>
            [
                GovernanceObject(
                    "review-guests-quarterly",
                    "identity.accessReview",
                    "Quarterly guest access review",
                    false,
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["status"] = "Completed",
                        ["createdDateTime"] = now.AddDays(-130),
                        ["lastModifiedDateTime"] = now.AddDays(-100),
                        ["scope"] = new { query = "/groups/mock-guest-access/members", queryType = "MicrosoftGraph" },
                        ["settings"] = new { recurrence = new { pattern = new { type = "absoluteMonthly", interval = 3 } } },
                        ["overdue"] = true
                    })
            ],
            McopConstants.ApplicationsInventoryScope =>
            [
                GovernanceObject(
                    "app-operations-integration",
                    "identity.application",
                    "Operations Integration",
                    false,
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["appId"] = "mock-app-operations-integration",
                        ["signInAudience"] = "AzureADMyOrg",
                        ["publisherDomain"] = "northwind.example",
                        ["verifiedPublisher"] = new { displayName = "Northwind Mock Publisher" },
                        ["createdDateTime"] = now.AddDays(-365),
                        ["requiredResourceAccess"] = new[] { new { resourceAppId = "mock-graph-resource", resourceAccess = new[] { new { id = "mock-user-read", type = "Scope" } } } }
                    }),
                GovernanceObject(
                    "credential-app-operations-expiring",
                    "identity.applicationCredential",
                    "Operations Integration — API certificate",
                    false,
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["applicationId"] = "app-operations-integration",
                        ["credentialType"] = "certificate",
                        ["keyId"] = "mock-key-operations-2026",
                        ["displayName"] = "API certificate",
                        ["startDateTime"] = now.AddDays(-335),
                        ["endDateTime"] = now.AddDays(12),
                        ["daysRemaining"] = 12,
                        ["lifecycleState"] = "expiring"
                    })
            ],
            McopConstants.ServicePrincipalsInventoryScope =>
            [
                GovernanceObject(
                    "sp-operations-integration",
                    "identity.servicePrincipal",
                    "Operations Integration",
                    false,
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["appId"] = "mock-app-operations-integration",
                        ["servicePrincipalType"] = "Application",
                        ["accountEnabled"] = true,
                        ["appOwnerOrganizationId"] = "mock-owner-tenant",
                        ["appRoleAssignmentRequired"] = true,
                        ["createdDateTime"] = now.AddDays(-360)
                    }),
                GovernanceObject(
                    "consent-application-directory-read",
                    "identity.applicationConsentGrant",
                    "Operations Integration — application Directory.Read.All",
                    true,
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["grantType"] = "application",
                        ["clientId"] = "sp-operations-integration",
                        ["resourceId"] = "mock-graph-service-principal",
                        ["appRoleId"] = "mock-directory-read-all"
                    })
            ],
            McopConstants.ConsentGrantsInventoryScope =>
            [
                GovernanceObject(
                    "consent-delegated-user-read",
                    "identity.delegatedConsentGrant",
                    "Operations Integration — delegated User.Read",
                    false,
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["grantType"] = "delegated",
                        ["clientId"] = "sp-operations-integration",
                        ["consentType"] = "AllPrincipals",
                        ["resourceId"] = "mock-graph-service-principal",
                        ["scopes"] = new[] { "User.Read" }
                    })
            ],
            McopConstants.TeamsInventoryScope =>
            [
                GovernanceObject(
                    "mock-team-operations",
                    "collaboration.team",
                    "Cloud Operations",
                    false,
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["groupId"] = "mock-group-cloud-operations",
                        ["webUrl"] = "https://teams.microsoft.com/l/team/mock-team-operations",
                        ["visibility"] = "private",
                        ["classification"] = "Internal",
                        ["isArchived"] = false,
                        ["sharePointSiteId"] = "mock-site-cloud-operations",
                        ["sharePointSiteUrl"] = "https://northwind.example/sites/cloud-operations",
                        ["sharePointLinkCoverage"] = "complete",
                        ["lastActivityDate"] = now.AddDays(-1).Date,
                        ["activeUserCount"] = 18,
                        ["activeChannelCount"] = 4,
                        ["contentRetrieved"] = false
                    }),
                GovernanceObject(
                    "mock-team-partner-delivery",
                    "collaboration.team",
                    "Partner Delivery",
                    false,
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["groupId"] = "mock-group-partner-delivery",
                        ["webUrl"] = "https://teams.microsoft.com/l/team/mock-team-partner-delivery",
                        ["visibility"] = "private",
                        ["classification"] = "External collaboration",
                        ["isArchived"] = false,
                        ["sharePointSiteId"] = "mock-site-partner-delivery",
                        ["sharePointSiteUrl"] = "https://northwind.example/sites/partner-delivery",
                        ["sharePointLinkCoverage"] = "complete",
                        ["lastActivityDate"] = now.AddDays(-12).Date,
                        ["activeUserCount"] = 7,
                        ["activeChannelCount"] = 3,
                        ["contentRetrieved"] = false
                    }),
                GovernanceObject(
                    "mock-team-operations:settings",
                    "collaboration.teamPolicy",
                    "Cloud Operations — team settings",
                    false,
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["teamId"] = "mock-team-operations",
                        ["projectionType"] = "perTeamSettings",
                        ["tenantPolicyCoverage"] = "unsupported",
                        ["allowCreateUpdateChannels"] = true,
                        ["allowDeleteChannels"] = false,
                        ["allowGuestCreateUpdateChannels"] = false,
                        ["allowUserEditMessages"] = true,
                        ["allowUserDeleteMessages"] = false,
                        ["giphyContentRating"] = "strict"
                    }),
                GovernanceObject(
                    "mock-team-partner-delivery:settings",
                    "collaboration.teamPolicy",
                    "Partner Delivery — team settings",
                    false,
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["teamId"] = "mock-team-partner-delivery",
                        ["projectionType"] = "perTeamSettings",
                        ["tenantPolicyCoverage"] = "unsupported",
                        ["allowCreateUpdateChannels"] = true,
                        ["allowDeleteChannels"] = true,
                        ["allowGuestCreateUpdateChannels"] = true,
                        ["allowUserEditMessages"] = true,
                        ["allowUserDeleteMessages"] = true,
                        ["giphyContentRating"] = "moderate"
                    })
            ],
            McopConstants.ChannelsInventoryScope =>
            [
                GovernanceObject(
                    "mock-channel-operations-general",
                    "collaboration.channel",
                    "Cloud Operations / General",
                    false,
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["teamId"] = "mock-team-operations",
                        ["channelId"] = "mock-channel-operations-general",
                        ["membershipType"] = "standard",
                        ["isFavoriteByDefault"] = true,
                        ["email"] = "cloud-operations-general@northwind.example",
                        ["contentRetrieved"] = false
                    }),
                GovernanceObject(
                    "mock-channel-partner-shared",
                    "collaboration.channel",
                    "Partner Delivery / Shared delivery",
                    false,
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["teamId"] = "mock-team-partner-delivery",
                        ["channelId"] = "mock-channel-partner-shared",
                        ["membershipType"] = "shared",
                        ["isFavoriteByDefault"] = false,
                        ["email"] = "partner-shared@northwind.example",
                        ["contentRetrieved"] = false
                    }),
                GovernanceObject(
                    "mock-channel-operations-general:mock-user-001",
                    "collaboration.channelMembership",
                    "Cloud Operations / General — Alex Admin",
                    false,
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["teamId"] = "mock-team-operations",
                        ["channelId"] = "mock-channel-operations-general",
                        ["memberId"] = "mock-user-001",
                        ["userId"] = "mock-user-001",
                        ["roles"] = new[] { "owner" },
                        ["membershipSource"] = "channelEndpoint",
                        ["tenantId"] = "mock-tenant-northwind"
                    }),
                GovernanceObject(
                    "mock-channel-partner-shared:mock-partner-user",
                    "collaboration.channelMembership",
                    "Partner Delivery / Shared delivery — Adele Partner",
                    false,
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["teamId"] = "mock-team-partner-delivery",
                        ["channelId"] = "mock-channel-partner-shared",
                        ["memberId"] = "mock-partner-membership",
                        ["userId"] = "mock-partner-user",
                        ["roles"] = Array.Empty<string>(),
                        ["membershipSource"] = "channelEndpoint",
                        ["tenantId"] = "mock-partner-tenant",
                        ["crossTenant"] = true
                    })
            ],
            McopConstants.SharePointInventoryScope =>
            [
                GovernanceObject(
                    "mock-site-cloud-operations",
                    "collaboration.sharePointSite",
                    "Cloud Operations",
                    false,
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["siteId"] = "mock-site-cloud-operations",
                        ["teamId"] = "mock-team-operations",
                        ["webUrl"] = "https://northwind.example/sites/cloud-operations",
                        ["ownerDisplayName"] = "Alex Admin",
                        ["storageUsedBytes"] = 8_589_934_592L,
                        ["storageAllocatedBytes"] = 107_374_182_400L,
                        ["lastActivityDate"] = now.AddDays(-1).Date,
                        ["template"] = "GROUP#0",
                        ["contentRetrieved"] = false
                    }),
                GovernanceObject(
                    "mock-site-partner-delivery",
                    "collaboration.sharePointSite",
                    "Partner Delivery",
                    false,
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["siteId"] = "mock-site-partner-delivery",
                        ["teamId"] = "mock-team-partner-delivery",
                        ["webUrl"] = "https://northwind.example/sites/partner-delivery",
                        ["ownerDisplayName"] = "Nora Reviewer",
                        ["storageUsedBytes"] = 42_949_672_960L,
                        ["storageAllocatedBytes"] = 53_687_091_200L,
                        ["lastActivityDate"] = now.AddDays(-12).Date,
                        ["template"] = "GROUP#0",
                        ["contentRetrieved"] = false
                    })
            ],
            McopConstants.OneDriveInventoryScope =>
            [
                GovernanceObject(
                    "mock-onedrive-alex-admin",
                    "collaboration.oneDriveAccount",
                    "Alex Admin — OneDrive",
                    false,
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["ownerPrincipalName"] = "alex.admin@northwind.example",
                        ["siteUrl"] = "https://northwind-my.example/personal/alex_admin",
                        ["storageUsedBytes"] = 12_884_901_888L,
                        ["storageAllocatedBytes"] = 1_099_511_627_776L,
                        ["fileCount"] = 1842,
                        ["activeFileCount"] = 37,
                        ["lastActivityDate"] = now.AddDays(-1).Date,
                        ["contentRetrieved"] = false
                    }),
                GovernanceObject(
                    "mock-onedrive-inactive-user",
                    "collaboration.oneDriveAccount",
                    "Inactive User — OneDrive",
                    false,
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["ownerPrincipalName"] = "inactive.user@northwind.example",
                        ["siteUrl"] = "https://northwind-my.example/personal/inactive_user",
                        ["storageUsedBytes"] = 322_122_547_200L,
                        ["storageAllocatedBytes"] = 1_099_511_627_776L,
                        ["fileCount"] = 12044,
                        ["activeFileCount"] = 0,
                        ["lastActivityDate"] = now.AddDays(-181).Date,
                        ["contentRetrieved"] = false
                    })
            ],
            McopConstants.ManagedDevicesInventoryScope =>
            [
                DeviceObject(
                    "mock-managed-device-001",
                    "device.managed",
                    "NW-LAPTOP-001",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["deviceName"] = "NW-LAPTOP-001",
                        ["managedDeviceOwnerType"] = "company",
                        ["managementState"] = "managed",
                        ["lastSyncDateTime"] = now.AddMinutes(-12),
                        ["operatingSystem"] = "Windows",
                        ["osVersion"] = "11.0.26100.4652",
                        ["complianceState"] = "compliant",
                        ["model"] = "FictionalBook Pro 14",
                        ["manufacturer"] = "Northwind Labs",
                        ["serialNumber"] = "MOCK-SERIAL-001",
                        ["userPrincipalName"] = "adele.vance@northwind.example",
                        ["azureADDeviceId"] = "mock-directory-device-001",
                        ["deviceEnrollmentType"] = "windowsAutoEnrollment",
                        ["isEncrypted"] = true,
                        ["partnerReportedThreatState"] = "secured",
                        ["recoveryKeyMaterialRetrieved"] = false,
                        ["hardwareHashRetrieved"] = false,
                        ["productKeyRetrieved"] = false
                    }),
                DeviceObject(
                    "mock-managed-device-002",
                    "device.managed",
                    "NW-LAPTOP-STALE",
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["deviceName"] = "NW-LAPTOP-STALE",
                        ["managedDeviceOwnerType"] = "company",
                        ["managementState"] = "managed",
                        ["lastSyncDateTime"] = now.AddDays(-14),
                        ["operatingSystem"] = "Windows",
                        ["osVersion"] = "10.0.19045.4170",
                        ["complianceState"] = "noncompliant",
                        ["serialNumber"] = "MOCK-SERIAL-002",
                        ["userPrincipalName"] = "nora.review@northwind.example",
                        ["isEncrypted"] = false,
                        ["recoveryKeyMaterialRetrieved"] = false,
                        ["hardwareHashRetrieved"] = false,
                        ["productKeyRetrieved"] = false
                    })
            ],
            McopConstants.DirectoryDevicesInventoryScope =>
            [
                DeviceObject(
                    "mock-directory-object-001",
                    "device.directory",
                    "NW-LAPTOP-001",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["deviceId"] = "mock-directory-device-001",
                        ["accountEnabled"] = true,
                        ["operatingSystem"] = "Windows",
                        ["operatingSystemVersion"] = "11.0.26100.4652",
                        ["trustType"] = "AzureAd",
                        ["isCompliant"] = true,
                        ["isManaged"] = true,
                        ["deviceOwnership"] = "Company"
                    })
            ],
            McopConstants.AutopilotDevicesInventoryScope =>
            [
                DeviceObject(
                    "mock-autopilot-001",
                    "device.autopilotIdentity",
                    "MOCK-SERIAL-001",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["groupTag"] = "Corporate-Laptops",
                        ["serialNumber"] = "MOCK-SERIAL-001",
                        ["manufacturer"] = "Northwind Labs",
                        ["model"] = "FictionalBook Pro 14",
                        ["enrollmentState"] = "enrolled",
                        ["lastContactedDateTime"] = now.AddDays(-2),
                        ["managedDeviceId"] = "mock-managed-device-001",
                        ["azureActiveDirectoryDeviceId"] = "mock-directory-device-001",
                        ["hardwareHashRetrieved"] = false,
                        ["productKeyRetrieved"] = false
                    })
            ],
            McopConstants.DeviceComplianceInventoryScope =>
            [
                DeviceObject(
                    "mock-compliance-policy-001",
                    "device.compliancePolicy",
                    "Windows baseline compliance",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["description"] = "Fictieve baseline zonder secret settings.",
                        ["createdDateTime"] = now.AddDays(-180),
                        ["lastModifiedDateTime"] = now.AddDays(-7),
                        ["version"] = 8
                    })
            ],
            McopConstants.DeviceConfigurationsInventoryScope =>
            [
                DeviceObject(
                    "mock-configuration-001",
                    "device.configurationProfile",
                    "Windows security baseline",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["description"] = "Fictief configuration profile.",
                        ["createdDateTime"] = now.AddDays(-160),
                        ["lastModifiedDateTime"] = now.AddDays(-5),
                        ["version"] = 12
                    })
            ],
            McopConstants.DeviceApplicationsInventoryScope =>
            [
                DeviceObject(
                    "mock-device-app-001",
                    "device.application",
                    "Northwind Support",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["publisher"] = "Northwind Mock Publisher",
                        ["publishingState"] = "published",
                        ["isFeatured"] = false,
                        ["lastModifiedDateTime"] = now.AddDays(-3),
                        ["packageContentRetrieved"] = false,
                        ["iconRetrieved"] = false
                    })
            ],
            McopConstants.M365ServiceHealthInventoryScope =>
            [
                SecurityObject(
                    "mock-m365-health-exchange",
                    "service.m365Health",
                    "Exchange Online",
                    "serviceOperational",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["kind"] = "serviceOverview",
                        ["service"] = "Exchange Online",
                        ["status"] = "serviceOperational",
                        ["sourceAuthority"] = "Microsoft 365 Service Health",
                        ["absenceIsProofOfHealth"] = false,
                        ["vendorPostsCollected"] = false
                    }),
                SecurityObject(
                    "mock-m365-issue-teams-001",
                    "service.m365Health",
                    "Intermittent Teams meeting join failures",
                    "serviceDegradation",
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["kind"] = "serviceIssue",
                        ["service"] = "Microsoft Teams",
                        ["classification"] = "Incident",
                        ["feature"] = "Meetings",
                        ["isResolved"] = false,
                        ["startDateTime"] = now.AddHours(-2),
                        ["lastModifiedDateTime"] = now.AddMinutes(-12),
                        ["impactDescription"] = "A subset of fictional users may be unable to join meetings.",
                        ["vendorPostsCollected"] = false
                    })
            ],
            McopConstants.DefenderIncidentsInventoryScope =>
            [
                SecurityObject(
                    "mock-defender-incident-001",
                    "security.defenderIncident",
                    "Suspicious token activity",
                    "active",
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["severity"] = "high",
                        ["classification"] = "unknown",
                        ["determination"] = "unknown",
                        ["createdDateTime"] = now.AddHours(-4),
                        ["lastUpdateDateTime"] = now.AddMinutes(-20),
                        ["alertCount"] = 3,
                        ["sourceAuthority"] = "microsoftDefenderXdr",
                        ["contentCollected"] = false
                    },
                    privileged: true),
                SecurityObject(
                    "mock-defender-incident-002",
                    "security.defenderIncident",
                    "Resolved phishing simulation",
                    "resolved",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["severity"] = "low",
                        ["classification"] = "falsePositive",
                        ["determination"] = "other",
                        ["createdDateTime"] = now.AddDays(-2),
                        ["lastUpdateDateTime"] = now.AddDays(-1),
                        ["alertCount"] = 1,
                        ["sourceAuthority"] = "microsoftDefenderXdr",
                        ["contentCollected"] = false
                    })
            ],
            McopConstants.DefenderAlertsInventoryScope =>
            [
                SecurityObject(
                    "mock-defender-alert-001",
                    "security.defenderAlert",
                    "Impossible travel followed by token replay",
                    "new",
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["severity"] = "high",
                        ["category"] = "InitialAccess",
                        ["serviceSource"] = "microsoftEntraIdentityProtection",
                        ["createdDateTime"] = now.AddHours(-3),
                        ["lastUpdateDateTime"] = now.AddMinutes(-25),
                        ["mitreTechniques"] = new[] { "T1078" },
                        ["sourceAuthority"] = "microsoftDefenderXdr",
                        ["contentCollected"] = false
                    },
                    privileged: true),
                SecurityObject(
                    "mock-defender-alert-002",
                    "security.defenderAlert",
                    "Suspicious inbox rule metadata",
                    "inProgress",
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["severity"] = "medium",
                        ["category"] = "Persistence",
                        ["serviceSource"] = "microsoftDefenderForOffice365",
                        ["createdDateTime"] = now.AddHours(-8),
                        ["lastUpdateDateTime"] = now.AddHours(-1),
                        ["mitreTechniques"] = new[] { "T1114" },
                        ["sourceAuthority"] = "microsoftDefenderXdr",
                        ["contentCollected"] = false
                    })
            ],
            McopConstants.PurviewCasesInventoryScope =>
            [
                SecurityObject(
                    "mock-purview-case-001",
                    "security.purviewCase",
                    "Northwind Legal Hold Review",
                    "active",
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["externalId"] = "CASE-EXAMPLE-001",
                        ["createdDateTime"] = now.AddDays(-30),
                        ["lastModifiedDateTime"] = now.AddDays(-2),
                        ["sourceAuthority"] = "microsoftPurview",
                        ["classification"] = "restricted",
                        ["contentCollected"] = false
                    }),
                SecurityObject(
                    "mock-purview-case-002",
                    "security.purviewCase",
                    "Closed compliance review",
                    "closed",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["externalId"] = "CASE-EXAMPLE-002",
                        ["createdDateTime"] = now.AddDays(-90),
                        ["lastModifiedDateTime"] = now.AddDays(-10),
                        ["closedDateTime"] = now.AddDays(-10),
                        ["sourceAuthority"] = "microsoftPurview",
                        ["classification"] = "restricted",
                        ["contentCollected"] = false
                    })
            ],
            McopConstants.PurviewRetentionInventoryScope =>
            [
                SecurityObject(
                    "mock-retention-label-001",
                    "security.purviewRetentionLabel",
                    "Finance records — seven years",
                    "active",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["behaviorDuringRetentionPeriod"] = "retain",
                        ["actionAfterRetentionPeriod"] = "startDispositionReview",
                        ["retentionTrigger"] = "dateOfEvent",
                        ["retentionDurationDays"] = 2555,
                        ["defaultRecordBehavior"] = "startLocked",
                        ["sourceAuthority"] = "microsoftPurview",
                        ["contentCollected"] = false
                    }),
                SecurityObject(
                    "mock-retention-label-002",
                    "security.purviewRetentionLabel",
                    "Operational content — one year",
                    "active",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["behaviorDuringRetentionPeriod"] = "retain",
                        ["actionAfterRetentionPeriod"] = "none",
                        ["retentionTrigger"] = "dateOfCreation",
                        ["retentionDurationDays"] = 365,
                        ["defaultRecordBehavior"] = "startUnlocked",
                        ["sourceAuthority"] = "microsoftPurview",
                        ["contentCollected"] = false
                    })
            ],
            _ => []
        };
    }

    private static ProviderInventoryObject GovernanceObject(
        string externalId,
        string objectType,
        string displayName,
        bool privileged,
        string risk,
        IReadOnlyDictionary<string, object?> properties) =>
        new(
            externalId,
            objectType,
            displayName,
            null,
            "active",
            "cloud",
            risk,
            risk == "high" ? "attention" : "healthy",
            true,
            privileged,
            properties,
            1,
            false,
            "full",
            new Dictionary<string, string> { ["metadata"] = "complete" });

    private static ProviderInventoryObject DeviceObject(
        string externalId,
        string objectType,
        string displayName,
        string risk,
        IReadOnlyDictionary<string, object?> properties) =>
        GovernanceObject(
            externalId,
            objectType,
            displayName,
            false,
            risk,
            properties) with
        {
            SourceOfAuthority = objectType == "device.directory" ? "entra" : "intune",
            Health = risk == "high" ? "attention" : "healthy",
            Coverage = new Dictionary<string, string>
            {
                ["metadata"] = "complete",
                ["sensitiveMaterial"] = "notCollected"
            }
        };

    private static ProviderInventoryObject SecurityObject(
        string externalId,
        string objectType,
        string displayName,
        string status,
        string risk,
        IReadOnlyDictionary<string, object?> properties,
        bool privileged = false) =>
        new(
            externalId,
            objectType,
            displayName,
            externalId,
            status,
            objectType.StartsWith("service.", StringComparison.Ordinal)
                ? "microsoftServiceHealth"
                : objectType.StartsWith("security.purview", StringComparison.Ordinal)
                    ? "microsoftPurview"
                    : "microsoftDefenderXdr",
            risk,
            risk == "high" ? "attention" : "healthy",
            true,
            privileged,
            properties,
            1,
            CollectionMethod: "mock-security-operations",
            Coverage: new Dictionary<string, string>
            {
                ["metadata"] = "complete",
                ["content"] = "notCollected",
                ["sensitiveMaterial"] = "notCollected"
            });

    private static void ThrowForUnavailableScenario(string scenario, string objectType)
    {
        var (code, message, retryable) = scenario switch
        {
            "expired-token" => ("tokenExpired", "De providersessie is verlopen; verbind opnieuw.", false),
            "wrong-tenant" => ("wrongTenant", "De provider hoort niet bij de actieve tenant.", false),
            "missing-permission" => ("missingPermission", objectType == "identity.group" ? "GroupMember.Read.All ontbreekt." : "De vereiste userpermission ontbreekt.", false),
            "provider-unavailable" => ("providerUnavailable", "De provider is tijdelijk niet beschikbaar.", true),
            _ => (string.Empty, string.Empty, false)
        };
        if (code.Length > 0)
        {
            throw new ProviderIdentityActionException(code, message, retryable, retryable ? 1 : null);
        }
    }

    private static bool ApplyProfile(
        MockProviderUser user,
        IReadOnlyDictionary<string, object?> parameters)
    {
        var before = (user.Department, user.JobTitle, user.OfficeLocation, user.ManagerObjectId);
        if (TryString(parameters, "department", out var department))
        {
            user.Department = department;
        }

        if (TryString(parameters, "jobTitle", out var jobTitle))
        {
            user.JobTitle = jobTitle;
        }

        if (TryString(parameters, "officeLocation", out var officeLocation))
        {
            user.OfficeLocation = officeLocation;
        }

        if (parameters.TryGetValue("managerObjectId", out var manager))
        {
            user.ManagerObjectId = manager is null
                || manager is JsonElement { ValueKind: JsonValueKind.Null }
                    ? null
                    : RequiredGuid(parameters, "managerObjectId");
        }

        return before == (user.Department, user.JobTitle, user.OfficeLocation, user.ManagerObjectId);
    }

    private static string RequiredString(IReadOnlyDictionary<string, object?> values, string name)
    {
        if (!TryString(values, name, out var result) || string.IsNullOrWhiteSpace(result))
        {
            throw new ProviderIdentityActionException("parameterInvalid", $"Parameter {name} ontbreekt.");
        }

        return result;
    }

    private static Guid RequiredGuid(IReadOnlyDictionary<string, object?> values, string name)
    {
        if (!values.TryGetValue(name, out var value))
        {
            throw new ProviderIdentityActionException("parameterInvalid", $"Parameter {name} ontbreekt.");
        }

        if (value is Guid guid)
        {
            return guid;
        }

        var text = value is JsonElement element && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : value?.ToString();
        return Guid.TryParse(text, out var parsed)
            ? parsed
            : throw new ProviderIdentityActionException("parameterInvalid", $"Parameter {name} is geen UUID.");
    }

    private static bool TryString(
        IReadOnlyDictionary<string, object?> values,
        string name,
        out string? result)
    {
        result = null;
        if (!values.TryGetValue(name, out var value))
        {
            return false;
        }

        result = value is JsonElement element
            ? element.ValueKind == JsonValueKind.Null ? null : element.GetString()
            : value?.ToString();
        return true;
    }

    private static IReadOnlyDictionary<string, object?> DeserializeProperties(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return new Dictionary<string, object?>();
        }
    }

    private static IReadOnlyDictionary<string, string> DeserializeCoverage(string json)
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

    private static ProviderInventoryPage Error(
        string category,
        string code,
        string message,
        bool retryable,
        int? retryAfter = null) =>
        new(
            [],
            null,
            null,
            new NormalizedProviderError(
                category,
                code,
                message,
                retryable,
                retryAfter,
                McopConstants.GraphProviderCode,
                null),
            false,
            true);
}
