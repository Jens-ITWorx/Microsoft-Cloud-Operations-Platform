using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public sealed class MockAzureProviderAdapter(
    McopDbContext database) : IProviderAdapter, IAzureProviderAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public ProviderDefinition Definition { get; } = new(
        McopConstants.AzureProviderCode,
        "Azure",
        "resource-graph/2024-04-01;arm-compute/2025-04-01-mock",
        true,
        true,
        false);

    public Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var observed = MockTenantSeederAzureState.ForScenario(
            CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson).Scenario);
        var result = observed.Scenario switch
        {
            "azure-expired-token" => (
                "reauthenticationRequired",
                new[] { "De afzonderlijke delegated Azure-sessie is verlopen." }),
            "azure-wrong-tenant" => (
                "unavailable",
                new[] { "De Azure-tenant hoort niet bij de actieve platformtenant." }),
            "azure-unavailable" => (
                "unavailable",
                new[] { "Azure Resource Manager is niet bereikbaar; gecachete resourcereads blijven beschikbaar." }),
            "azure-throttling" => (
                "degraded",
                new[] { "Azure simuleert throttling; VM-writes zijn fail-closed." }),
            "azure-missing-permission" => (
                "connected",
                new[] { "Subscription-read werkt, maar één of meer effectieve governance-read- of VM-actionpermissions ontbreken." }),
            _ => (
                "connected",
                new[] { "Azure tenant, ARM-audience, subscriptions, governance-reads en effectieve VM-actions zijn gevalideerd." })
        };
        return Task.FromResult(new ProviderDiagnosticResult(
            result.Item1,
            Definition.Version,
            observed with { LiveWritesEnabled = result.Item1 == "connected" && observed.LiveWritesEnabled },
            result.Item2,
            DateTimeOffset.UtcNow));
    }

    public async Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Scope != McopConstants.AzureInventoryScope
            && !McopConstants.AzureGovernanceInventoryScopes.Contains(request.Scope)
            && !McopConstants.AzureSecurityOperationsInventoryScopes.Contains(request.Scope))
        {
            return Error("azureScopeInvalid", "De Azureprovider accepteert uitsluitend geregistreerde Azure-inventoryscopes.");
        }

        var scenario = CapabilityRefreshService.ParseObservedState(
            context.Connection.ConfigurationJson).Scenario;
        if (scenario == "azure-expired-token")
        {
            return Error("tokenExpired", "De delegated Azure-sessie is verlopen.");
        }

        if (scenario == "azure-wrong-tenant")
        {
            return Error("wrongTenant", "De Azure-tenant hoort bij een andere platformtenant.");
        }

        if (scenario == "azure-unavailable")
        {
            return Error("providerUnavailable", "Azure Resource Manager is tijdelijk niet beschikbaar.", true, 1);
        }

        if (scenario == "azure-throttling" && request.Attempt < 2)
        {
            return Error("TooManyRequests", "Azure vraagt om begrensd later opnieuw proberen.", true, 0);
        }

        if (scenario == "azure-missing-permission"
            && (McopConstants.AzureGovernanceInventoryScopes.Contains(request.Scope)
                || McopConstants.AzureSecurityOperationsInventoryScopes.Contains(request.Scope)))
        {
            return Error(
                "missingPermission",
                "De effectieve Azure RBAC-readpermission voor deze governancecollector ontbreekt.");
        }

        if (scenario == "azure-partial-sync"
            && request.Continuation is not null
            && (request.Continuation == "azure:25"
                || request.Continuation.EndsWith(":partial", StringComparison.Ordinal)))
        {
            return Error("partialPageFailure", "De tweede Azure-inventorypagina kon niet worden gelezen.");
        }

        if (scenario == "azure-invalid-cursor"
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
                    "De Azure pollingstate is ongeldig; een gecontroleerde full sync is vereist.",
                    false,
                    null,
                    McopConstants.AzureProviderCode,
                    null),
                true,
                true);
        }

        if (McopConstants.AzureGovernanceInventoryScopes.Contains(request.Scope)
            || McopConstants.AzureSecurityOperationsInventoryScopes.Contains(request.Scope))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Continuation is not null)
            {
                return Error("continuationInvalid", "De Azure governance-continuation is ongeldig.");
            }

            var governanceItems = McopConstants.AzureSecurityOperationsInventoryScopes.Contains(
                request.Scope)
                ? SecurityOperationsFixtures(request.Scope)
                : GovernanceFixtures(request.Scope);
            var partial = scenario == "azure-partial-sync";
            return new ProviderInventoryPage(
                partial ? governanceItems.Take(1).ToArray() : governanceItems,
                partial ? $"{request.Scope}:partial" : null,
                partial ? null : $"azure-governance:{request.Scope}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
                null,
                false,
                !partial);
        }

        var offset = ParseContinuation(request.Continuation);
        var page = await database.MockProviderAzureResources.AsNoTracking()
            .Where(item => item.TenantId == context.TenantId)
            .OrderBy(item => item.ObjectType)
            .ThenBy(item => item.ExternalId)
            .Skip(offset)
            .Take(26)
            .ToListAsync(cancellationToken);
        var hasMore = page.Count > 25;
        var items = page.Take(25).Select(MapResource).ToArray();
        return new ProviderInventoryPage(
            items,
            hasMore ? $"azure:{offset + 25}" : null,
            hasMore ? null : $"azure-poll:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
            null,
            false,
            !hasMore);
    }

    public async Task<ProviderInventoryObject?> RefreshObjectAsync(
        ProviderAdapterContext context,
        string externalId,
        string objectType,
        CancellationToken cancellationToken)
    {
        EnsureAvailable(context, write: false);
        var item = await database.MockProviderAzureResources.AsNoTracking().SingleOrDefaultAsync(
            candidate => candidate.TenantId == context.TenantId
                && candidate.ObjectType == objectType
                && candidate.ExternalId == externalId,
            cancellationToken);
        return item is null ? null : MapResource(item);
    }

    public async Task<ProviderIdentityActionResult> ExecuteIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken)
    {
        EnsureAvailable(context, write: true);
        if (request.TargetObjectType != "azure.virtualMachine"
            || request.ActionCode is not (
                McopConstants.StartAzureVmActionCode
                or McopConstants.DeallocateAzureVmActionCode
                or McopConstants.RestartAzureVmActionCode))
        {
            throw new ProviderIdentityActionException(
                "azureOperationNotAllowlisted",
                "De Azureoperation accepteert uitsluitend de drie geregistreerde VM-actions.");
        }

        var resource = await database.MockProviderAzureResources.SingleOrDefaultAsync(
            item => item.TenantId == context.TenantId
                && item.ObjectType == "azure.virtualMachine"
                && item.ExternalId == request.TargetExternalId,
            cancellationToken)
            ?? throw new ProviderIdentityActionException("azureResourceNotFound", "De VM bestaat niet meer.");
        if (resource.Version != request.ExpectedProviderVersion)
        {
            throw new ProviderIdentityActionException(
                "providerVersionChanged",
                "De VM veranderde na de preview.");
        }

        var state = ReadState(resource);
        var expectedSubscription = StringParameter(request.Parameters, "subscriptionId");
        if (!string.Equals(state.SubscriptionId, expectedSubscription, StringComparison.OrdinalIgnoreCase)
            || !resource.ExternalId.StartsWith(
                $"/subscriptions/{expectedSubscription}/",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderIdentityActionException(
                "subscriptionMismatch",
                "De expliciete subscriptioncontext komt niet overeen met het resource-id.");
        }

        var desired = request.ActionCode switch
        {
            McopConstants.StartAzureVmActionCode => "running",
            McopConstants.DeallocateAzureVmActionCode => "deallocated",
            _ => "running"
        };
        if (request.ActionCode == McopConstants.RestartAzureVmActionCode
            && state.PowerState != "running")
        {
            throw new ProviderIdentityActionException(
                "vmNotRunning",
                "Een restart vereist een live running VM-state.");
        }

        var changed = request.ActionCode == McopConstants.RestartAzureVmActionCode
            || !string.Equals(state.PowerState, desired, StringComparison.Ordinal);
        if (changed)
        {
            state.PowerState = desired;
            state.ProvisioningState = "Succeeded";
            resource.Version++;
            resource.LastChangedAt = DateTimeOffset.UtcNow;
            resource.StateJson = JsonSerializer.Serialize(state, JsonOptions);
            await database.SaveChangesAsync(cancellationToken);
        }

        var refreshed = MapResource(resource);
        return new ProviderIdentityActionResult(
            changed ? "succeeded" : "noOp",
            refreshed,
            refreshed.Relationships ?? [],
            [$"mock-azure-{request.IdempotencyKey[..Math.Min(12, request.IdempotencyKey.Length)]}"],
            "succeeded",
            changed
                ? $"ARM-operation geaccepteerd; instance view valideert PowerState/{desired}."
                : $"PowerState/{desired} bestond al; er is geen providerwrite herhaald.");
    }

    private static ProviderInventoryObject MapResource(MockProviderAzureResource resource)
    {
        var state = ReadState(resource);
        var relations = new List<ProviderInventoryRelationship>();
        if (state.ObjectType == "azure.resourceGroup")
        {
            relations.Add(Relation(resource, state, state.SubscriptionResourceId, "azure.subscription", "IN_SUBSCRIPTION"));
        }
        else if (state.ObjectType is "azure.resource" or "azure.virtualMachine")
        {
            relations.Add(Relation(resource, state, state.ResourceGroupResourceId, "azure.resourceGroup", "IN_RESOURCE_GROUP"));
            relations.Add(Relation(resource, state, state.SubscriptionResourceId, "azure.subscription", "IN_SUBSCRIPTION"));
            relations.AddRange(state.DependencyResourceIds.Select(dependency =>
                Relation(resource, state, dependency, "azure.resource", "DEPENDS_ON")));
        }

        return new ProviderInventoryObject(
            resource.ExternalId,
            state.ObjectType,
            state.DisplayName,
            resource.ExternalId,
            state.ObjectType == "azure.virtualMachine" ? state.PowerState : state.ProvisioningState,
            "azureResourceManager",
            state.Environment == "production" ? "high" : state.Environment == "unknown" ? "medium" : "low",
            state.ProvisioningState.Equals("Succeeded", StringComparison.OrdinalIgnoreCase)
                ? "healthy"
                : "attention",
            true,
            state.Environment == "production",
            new Dictionary<string, object?>
            {
                ["subscriptionId"] = state.SubscriptionId,
                ["subscriptionDisplayName"] = state.SubscriptionDisplayName,
                ["resourceGroup"] = state.ResourceGroup,
                ["resourceType"] = state.ResourceType,
                ["location"] = state.Location,
                ["tags"] = state.Tags,
                ["provisioningState"] = state.ProvisioningState,
                ["powerState"] = state.PowerState,
                ["environment"] = state.Environment,
                ["criticality"] = state.Criticality,
                ["sku"] = state.Sku,
                ["kind"] = state.Kind,
                ["dependencyResourceIds"] = state.DependencyResourceIds,
                ["resourceGraphLagVisible"] = true
            },
            resource.Version,
            CollectionMethod: "mock-resource-graph-arm",
            Coverage: new Dictionary<string, string>
            {
                ["resourceGraph"] = "complete",
                ["tags"] = "complete",
                ["dependencies"] = "complete",
                ["vmPowerState"] = state.ObjectType == "azure.virtualMachine" ? "live" : "notApplicable"
            },
            Relationships: relations);
    }

    private static IReadOnlyList<ProviderInventoryObject> GovernanceFixtures(string scope)
    {
        var subscription = "11111111-1111-4111-8111-111111111111";
        return scope switch
        {
            McopConstants.AzureRbacInventoryScope =>
            [
                GovernanceObject(
                    $"/subscriptions/{subscription}/providers/Microsoft.Authorization/roleAssignments/ra-reader-001",
                    "azure.roleAssignment",
                    "Operations Readers",
                    "active",
                    "low",
                    "healthy",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["principalDisplayName"] = "Operations Readers",
                        ["principalType"] = "Group",
                        ["roleDefinitionName"] = "Reader",
                        ["scope"] = $"/subscriptions/{subscription}",
                        ["conditioned"] = false
                    }),
                GovernanceObject(
                    $"/subscriptions/{subscription}/providers/Microsoft.Authorization/roleAssignments/ra-owner-001",
                    "azure.roleAssignment",
                    "Platform Break Glass Owner",
                    "active",
                    "high",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["principalDisplayName"] = "Platform Break Glass Owner",
                        ["principalType"] = "Group",
                        ["roleDefinitionName"] = "Owner",
                        ["scope"] = $"/subscriptions/{subscription}",
                        ["conditioned"] = false
                    },
                    privileged: true)
            ],
            McopConstants.AzurePolicyInventoryScope =>
            [
                GovernanceObject(
                    $"/subscriptions/{subscription}/providers/Microsoft.Authorization/policyAssignments/require-tags",
                    "azure.policyAssignment",
                    "Require environment and owner tags",
                    "compliant",
                    "low",
                    "healthy",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["enforcementMode"] = "Default",
                        ["complianceState"] = "Compliant",
                        ["nonCompliantResources"] = 0,
                        ["scope"] = $"/subscriptions/{subscription}"
                    }),
                GovernanceObject(
                    $"/subscriptions/{subscription}/providers/Microsoft.Authorization/policyAssignments/restrict-public-ip",
                    "azure.policyAssignment",
                    "Restrict public IP creation",
                    "nonCompliant",
                    "high",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["enforcementMode"] = "Default",
                        ["complianceState"] = "NonCompliant",
                        ["nonCompliantResources"] = 1,
                        ["scope"] = $"/subscriptions/{subscription}"
                    })
            ],
            McopConstants.AzureLocksInventoryScope =>
            [
                GovernanceObject(
                    $"/subscriptions/{subscription}/resourceGroups/rg-prod-01/providers/Microsoft.Authorization/locks/prod-delete-lock",
                    "azure.resourceLock",
                    "prod-delete-lock",
                    "active",
                    "low",
                    "healthy",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["level"] = "CanNotDelete",
                        ["scope"] = $"/subscriptions/{subscription}/resourceGroups/rg-prod-01",
                        ["notesPresent"] = true
                    }),
                GovernanceObject(
                    $"derived:lock-gap:{subscription}:rg-shared-01",
                    "azure.resourceLock",
                    "rg-shared-01 lock coverage",
                    "missing",
                    "medium",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["level"] = "None",
                        ["scope"] = $"/subscriptions/{subscription}/resourceGroups/rg-shared-01",
                        ["recommendation"] = "Review lock requirement; no change is authorized."
                    })
            ],
            McopConstants.AzureNetworkExposureInventoryScope =>
            [
                GovernanceObject(
                    $"/subscriptions/{subscription}/resourceGroups/rg-prod-01/providers/Microsoft.Network/publicIPAddresses/pip-web-01",
                    "azure.networkExposure",
                    "pip-web-01",
                    "public",
                    "high",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["resourceType"] = "microsoft.network/publicipaddresses",
                        ["exposure"] = "public",
                        ["ipVersion"] = "IPv4",
                        ["attached"] = true,
                        ["inboundAccess"] = "internet"
                    }),
                GovernanceObject(
                    $"/subscriptions/{subscription}/resourceGroups/rg-prod-01/providers/Microsoft.Network/networkSecurityGroups/nsg-app-01",
                    "azure.networkExposure",
                    "nsg-app-01",
                    "restricted",
                    "low",
                    "healthy",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["resourceType"] = "microsoft.network/networksecuritygroups",
                        ["exposure"] = "restricted",
                        ["internetInboundRules"] = 0
                    })
            ],
            McopConstants.AzureAdvisorInventoryScope =>
            [
                GovernanceObject(
                    $"/subscriptions/{subscription}/providers/Microsoft.Advisor/recommendations/advisor-cost-001",
                    "azure.advisorRecommendation",
                    "Resize underutilized virtual machine",
                    "active",
                    "medium",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["category"] = "Cost",
                        ["impact"] = "Medium",
                        ["impactedField"] = "Microsoft.Compute/virtualMachines",
                        ["shortDescription"] = "Review VM size using measured utilization."
                    }),
                GovernanceObject(
                    $"/subscriptions/{subscription}/providers/Microsoft.Advisor/recommendations/advisor-ha-001",
                    "azure.advisorRecommendation",
                    "Enable backup for production virtual machine",
                    "active",
                    "high",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["category"] = "HighAvailability",
                        ["impact"] = "High",
                        ["impactedField"] = "Microsoft.Compute/virtualMachines",
                        ["shortDescription"] = "Production VM has no observed recovery point."
                    })
            ],
            McopConstants.AzureBackupInventoryScope =>
            [
                GovernanceObject(
                    $"/subscriptions/{subscription}/resourceGroups/rg-backup/providers/Microsoft.RecoveryServices/vaults/vault-nw/protectedItems/vm-prod-01",
                    "azure.backupProtection",
                    "vm-prod-01 backup",
                    "protected",
                    "low",
                    "healthy",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["protectionState"] = "Protected",
                        ["lastBackupStatus"] = "Completed",
                        ["lastRecoveryPointAgeHours"] = 8,
                        ["vaultName"] = "vault-nw"
                    }),
                GovernanceObject(
                    $"derived:backup-gap:{subscription}:vm-shared-02",
                    "azure.backupProtection",
                    "vm-shared-02 backup",
                    "unprotected",
                    "high",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["protectionState"] = "NotObserved",
                        ["lastBackupStatus"] = "Unknown",
                        ["recommendation"] = "Validate recovery requirements; no backup change is authorized."
                    })
            ],
            McopConstants.AzureHygieneInventoryScope =>
            [
                GovernanceObject(
                    $"/subscriptions/{subscription}/resourceGroups/rg-shared-01/providers/Microsoft.Compute/disks/disk-orphan-01",
                    "azure.hygieneCandidate",
                    "disk-orphan-01",
                    "candidate",
                    "medium",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["resourceType"] = "microsoft.compute/disks",
                        ["reason"] = "No managedBy relation observed",
                        ["evidenceAgeDays"] = 35,
                        ["automaticDeletionAllowed"] = false
                    }),
                GovernanceObject(
                    $"/subscriptions/{subscription}/resourceGroups/rg-dev-01/providers/Microsoft.Network/publicIPAddresses/pip-unused-01",
                    "azure.hygieneCandidate",
                    "pip-unused-01",
                    "candidate",
                    "low",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["resourceType"] = "microsoft.network/publicipaddresses",
                        ["reason"] = "No ipConfiguration observed",
                        ["evidenceAgeDays"] = 18,
                        ["automaticDeletionAllowed"] = false
                    })
            ],
            McopConstants.AzureBudgetsInventoryScope =>
            [
                GovernanceObject(
                    $"/subscriptions/{subscription}/providers/Microsoft.Consumption/budgets/production-monthly",
                    "azure.budget",
                    "production-monthly",
                    "onTrack",
                    "low",
                    "healthy",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["amount"] = 12000m,
                        ["currency"] = "EUR",
                        ["timeGrain"] = "Monthly",
                        ["currentSpend"] = 7200m,
                        ["forecastSpend"] = 9800m,
                        ["thresholdPercent"] = 80
                    }),
                GovernanceObject(
                    $"/subscriptions/{subscription}/providers/Microsoft.Consumption/budgets/shared-monthly",
                    "azure.budget",
                    "shared-monthly",
                    "forecastExceeded",
                    "high",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["amount"] = 3000m,
                        ["currency"] = "EUR",
                        ["timeGrain"] = "Monthly",
                        ["currentSpend"] = 2750m,
                        ["forecastSpend"] = 3450m,
                        ["thresholdPercent"] = 90
                    })
            ],
            McopConstants.AzureCostAllocationInventoryScope =>
            [
                GovernanceObject(
                    $"derived:cost-allocation:{subscription}:production",
                    "azure.costAllocation",
                    "Production workload",
                    "allocated",
                    "low",
                    "healthy",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["period"] = "currentMonth",
                        ["cost"] = 7200m,
                        ["currency"] = "EUR",
                        ["allocationKey"] = "environment:production",
                        ["allocationCoveragePercent"] = 100
                    }),
                GovernanceObject(
                    $"derived:cost-allocation:{subscription}:unallocated",
                    "azure.costAllocation",
                    "Unallocated resources",
                    "unallocated",
                    "medium",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["period"] = "currentMonth",
                        ["cost"] = 410m,
                        ["currency"] = "EUR",
                        ["allocationKey"] = "missing-cost-center",
                        ["allocationCoveragePercent"] = 0
                    })
            ],
            McopConstants.AzureOptimizationInventoryScope =>
            [
                GovernanceObject(
                    $"derived:optimization:{subscription}:vm-prod-01",
                    "azure.optimizationProposal",
                    "Review vm-prod-01 resize",
                    "proposal",
                    "medium",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["category"] = "rightSize",
                        ["evidenceSources"] = new[] { "Advisor", "CostManagement", "ResourceGraph" },
                        ["estimatedMonthlySavings"] = 240m,
                        ["currency"] = "EUR",
                        ["confidence"] = "medium",
                        ["authorizationState"] = "evidenceOnly",
                        ["automaticExecutionAllowed"] = false
                    }),
                GovernanceObject(
                    $"derived:optimization:{subscription}:unallocated",
                    "azure.optimizationProposal",
                    "Improve cost attribution coverage",
                    "proposal",
                    "low",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["category"] = "costAllocation",
                        ["evidenceSources"] = new[] { "CostManagement", "ResourceGraph" },
                        ["estimatedMonthlySavings"] = 0m,
                        ["currency"] = "EUR",
                        ["confidence"] = "high",
                        ["authorizationState"] = "evidenceOnly",
                        ["automaticExecutionAllowed"] = false
                    })
            ],
            _ => []
        };
    }

    private static ProviderInventoryObject GovernanceObject(
        string externalId,
        string objectType,
        string displayName,
        string status,
        string risk,
        string health,
        Dictionary<string, object?> properties,
        bool privileged = false) =>
        new(
            externalId,
            objectType,
            displayName,
            externalId,
            status,
            "azureResourceManager",
            risk,
            health,
            true,
            privileged,
            properties,
            StableVersion(externalId, status, properties),
            CollectionMethod: "mock-azure-governance",
            Coverage: new Dictionary<string, string>
            {
                ["provider"] = "complete",
                ["scope"] = "subscription",
                ["recommendation"] = objectType == "azure.optimizationProposal"
                    ? "evidenceOnly"
                    : "notApplicable"
            });

    private static IReadOnlyList<ProviderInventoryObject> SecurityOperationsFixtures(
        string scope)
    {
        const string subscription = "11111111-1111-4111-8111-111111111111";
        return scope switch
        {
            McopConstants.AzureServiceHealthInventoryScope =>
            [
                SecurityOperationsObject(
                    $"/subscriptions/{subscription}/providers/Microsoft.ResourceHealth/events/service-issue-001",
                    "service.azureHealth",
                    "Azure Storage availability degradation",
                    "active",
                    "high",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["service"] = "Azure Storage",
                        ["regions"] = new[] { "West Europe" },
                        ["eventType"] = "ServiceIssue",
                        ["status"] = "Active",
                        ["level"] = "Warning",
                        ["startTime"] = "2026-07-17T07:30:00Z",
                        ["lastUpdateTime"] = "2026-07-17T08:10:00Z",
                        ["sourceAuthority"] = "Azure Resource Health"
                    }),
                SecurityOperationsObject(
                    $"/subscriptions/{subscription}/providers/Microsoft.ResourceHealth/events/planned-maintenance-001",
                    "service.azureHealth",
                    "Azure SQL planned maintenance",
                    "scheduled",
                    "medium",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["service"] = "Azure SQL Database",
                        ["regions"] = new[] { "North Europe" },
                        ["eventType"] = "PlannedMaintenance",
                        ["status"] = "Scheduled",
                        ["level"] = "Informational",
                        ["startTime"] = "2026-07-19T01:00:00Z",
                        ["lastUpdateTime"] = "2026-07-17T06:00:00Z",
                        ["sourceAuthority"] = "Azure Resource Health"
                    })
            ],
            McopConstants.SentinelIncidentsInventoryScope =>
            [
                SecurityOperationsObject(
                    $"/subscriptions/{subscription}/resourceGroups/rg-sec/providers/Microsoft.OperationalInsights/workspaces/soc-we/providers/Microsoft.SecurityInsights/incidents/sentinel-001",
                    "security.sentinelIncident",
                    "Multiple risky sign-ins detected",
                    "active",
                    "high",
                    "attention",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["workspaceReference"] = "soc-we",
                        ["status"] = "Active",
                        ["severity"] = "High",
                        ["classification"] = "Undetermined",
                        ["createdTimeUtc"] = "2026-07-17T07:42:00Z",
                        ["lastModifiedTimeUtc"] = "2026-07-17T08:06:00Z",
                        ["tactics"] = new[] { "InitialAccess", "CredentialAccess" },
                        ["alertCount"] = 3,
                        ["bookmarkCount"] = 0,
                        ["sourceAuthority"] = "Microsoft Sentinel"
                    }),
                SecurityOperationsObject(
                    $"/subscriptions/{subscription}/resourceGroups/rg-sec/providers/Microsoft.OperationalInsights/workspaces/soc-we/providers/Microsoft.SecurityInsights/incidents/sentinel-002",
                    "security.sentinelIncident",
                    "Suspicious mailbox forwarding rule",
                    "closed",
                    "medium",
                    "healthy",
                    new()
                    {
                        ["subscriptionId"] = subscription,
                        ["workspaceReference"] = "soc-we",
                        ["status"] = "Closed",
                        ["severity"] = "Medium",
                        ["classification"] = "BenignPositive",
                        ["createdTimeUtc"] = "2026-07-16T10:15:00Z",
                        ["lastModifiedTimeUtc"] = "2026-07-16T13:40:00Z",
                        ["tactics"] = new[] { "Persistence" },
                        ["alertCount"] = 1,
                        ["bookmarkCount"] = 1,
                        ["sourceAuthority"] = "Microsoft Sentinel"
                    })
            ],
            _ => []
        };
    }

    private static ProviderInventoryObject SecurityOperationsObject(
        string externalId,
        string objectType,
        string displayName,
        string status,
        string risk,
        string health,
        Dictionary<string, object?> properties) =>
        new(
            externalId,
            objectType,
            displayName,
            externalId,
            status,
            objectType == "security.sentinelIncident"
                ? "microsoftSentinel"
                : "azureResourceHealth",
            risk,
            health,
            true,
            false,
            properties,
            StableVersion(externalId, status, properties),
            CollectionMethod: "mock-security-operations",
            Coverage: new Dictionary<string, string>
            {
                ["provider"] = "complete",
                ["details"] = "allowlistedProjection",
                ["sensitiveContent"] = "excluded"
            });

    private static long StableVersion(
        string externalId,
        string status,
        IReadOnlyDictionary<string, object?> properties)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(
                $"{externalId}\n{status}\n{JsonSerializer.Serialize(properties, JsonOptions)}"));
        return BitConverter.ToInt64(bytes, 0) & long.MaxValue;
    }

    private static ProviderInventoryRelationship Relation(
        MockProviderAzureResource source,
        MockAzureResourceState state,
        string targetExternalId,
        string targetObjectType,
        string relationshipType) =>
        new(
            source.ExternalId,
            state.ObjectType,
            targetExternalId,
            targetObjectType,
            relationshipType,
            "direct",
            "complete",
            null,
            new Dictionary<string, object?>());

    private static MockAzureResourceState ReadState(MockProviderAzureResource resource) =>
        JsonSerializer.Deserialize<MockAzureResourceState>(resource.StateJson, JsonOptions)
        ?? throw new InvalidOperationException("Mock Azure resourcestate is invalid.");

    private static void EnsureAvailable(ProviderAdapterContext context, bool write)
    {
        var scenario = CapabilityRefreshService.ParseObservedState(
            context.Connection.ConfigurationJson).Scenario;
        if (scenario == "azure-expired-token")
        {
            throw new ProviderIdentityActionException("tokenExpired", "De Azure-sessie is verlopen.");
        }

        if (scenario == "azure-unavailable")
        {
            throw new ProviderIdentityActionException(
                "providerUnavailable",
                "Azure Resource Manager is tijdelijk niet beschikbaar.",
                retryable: true,
                retryAfterSeconds: 1);
        }

        if (scenario == "azure-wrong-tenant")
        {
            throw new ProviderIdentityActionException("wrongTenant", "De Azure-tenant hoort bij een andere tenant.");
        }

        if (write && scenario == "azure-missing-permission")
        {
            throw new ProviderIdentityActionException(
                "missingPermission",
                "Effectieve Azure RBAC staat de VM-operation op deze scope niet toe.");
        }
    }

    private static int ParseContinuation(string? value)
    {
        if (value is null)
        {
            return 0;
        }

        return value.StartsWith("azure:", StringComparison.Ordinal)
            && int.TryParse(value["azure:".Length..], out var offset)
            && offset is >= 0 and <= 10_000
                ? offset
                : throw new ProviderIdentityActionException(
                    "continuationInvalid",
                    "De Resource Graph-continuation is ongeldig.");
    }

    private static string StringParameter(
        IReadOnlyDictionary<string, object?> values,
        string name) =>
        values.TryGetValue(name, out var value)
            ? value switch
            {
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
                _ => value?.ToString() ?? string.Empty
            }
            : string.Empty;

    private static ProviderInventoryPage Error(
        string code,
        string message,
        bool retryable = false,
        int? retryAfter = null) =>
        new(
            [],
            null,
            null,
            new NormalizedProviderError(
                code == "tokenExpired" ? "authentication" : "provider",
                code,
                message,
                retryable,
                retryAfter,
                McopConstants.AzureProviderCode,
                null),
            false,
            true);
}

public sealed class MockAzureResourceState
{
    public required string ObjectType { get; set; }
    public required string DisplayName { get; set; }
    public required string SubscriptionId { get; set; }
    public required string SubscriptionDisplayName { get; set; }
    public required string SubscriptionResourceId { get; set; }
    public required string ResourceGroup { get; set; }
    public required string ResourceGroupResourceId { get; set; }
    public required string ResourceType { get; set; }
    public required string Location { get; set; }
    public required Dictionary<string, string> Tags { get; set; }
    public required string ProvisioningState { get; set; }
    public required string PowerState { get; set; }
    public required string Environment { get; set; }
    public required string Criticality { get; set; }
    public string? Sku { get; set; }
    public string? Kind { get; set; }
    public required string[] DependencyResourceIds { get; set; }
}
