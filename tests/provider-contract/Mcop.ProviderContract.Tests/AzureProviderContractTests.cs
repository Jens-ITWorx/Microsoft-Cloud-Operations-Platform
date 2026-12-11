using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Mcop.ProviderContract.Tests;

public sealed class AzureProviderContractTests
{
    private const string SubscriptionId = "11111111-1111-4111-8111-111111111111";
    private const string VmId = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rg-prod-01/providers/microsoft.compute/virtualmachines/vm-prod-01";

    [Fact]
    public async Task MockInventory_IsPagedNormalizedAndContainsExplicitScopeRelationships()
    {
        await using var fixture = await AzureFixture.CreateAsync();
        var first = await fixture.Adapter.GetInventoryPageAsync(
            fixture.Context,
            new ProviderInventoryRequest("full", "resources", null, null, 1),
            CancellationToken.None);

        Assert.Null(first.Error);
        Assert.Equal(25, first.Items.Count);
        Assert.False(first.Completed);
        Assert.Equal("azure:25", first.NextContinuation);
        Assert.All(first.Items, item =>
        {
            Assert.StartsWith("azure.", item.ObjectType, StringComparison.Ordinal);
            Assert.Equal("mock-resource-graph-arm", item.CollectionMethod);
            Assert.Contains("subscriptionId", item.Properties.Keys);
            Assert.Contains("environment", item.Properties.Keys);
        });

        var cursor = first.NextContinuation;
        var all = first.Items.ToList();
        while (cursor is not null)
        {
            var page = await fixture.Adapter.GetInventoryPageAsync(
                fixture.Context,
                new ProviderInventoryRequest("full", "resources", null, cursor, 1),
                CancellationToken.None);
            all.AddRange(page.Items);
            cursor = page.NextContinuation;
        }

        Assert.Equal(90, all.Count);
        var vm = all.Single(item => item.DisplayName == "vm-prod-01");
        Assert.Equal("azure.virtualMachine", vm.ObjectType);
        Assert.Contains(vm.Relationships!, item => item.RelationshipType == "IN_RESOURCE_GROUP");
        Assert.Contains(vm.Relationships!, item => item.RelationshipType == "DEPENDS_ON");
    }

    [Fact]
    public async Task MockVmActions_AreAllowlistedVersionedIdempotentAndSubscriptionBound()
    {
        await using var fixture = await AzureFixture.CreateAsync();
        var vm = await fixture.Adapter.RefreshObjectAsync(
            fixture.Context,
            VmId,
            "azure.virtualMachine",
            CancellationToken.None);
        Assert.NotNull(vm);

        var deallocate = new ProviderIdentityActionRequest(
            McopConstants.DeallocateAzureVmActionCode,
            VmId,
            "azure.virtualMachine",
            new Dictionary<string, object?>
            {
                ["subscriptionId"] = SubscriptionId,
                ["reason"] = "Azure providercontract"
            },
            vm.ProviderVersion,
            "azure-contract-deallocate-0001");
        var result = await fixture.Adapter.ExecuteIdentityActionAsync(
            fixture.Context,
            deallocate,
            CancellationToken.None);
        Assert.Equal("succeeded", result.Status);
        Assert.Equal("deallocated", result.Target.Properties["powerState"]);
        Assert.NotEmpty(result.ProviderRequestIds);

        var noOp = await fixture.Adapter.ExecuteIdentityActionAsync(
            fixture.Context,
            deallocate with { ExpectedProviderVersion = result.Target.ProviderVersion },
            CancellationToken.None);
        Assert.Equal("noOp", noOp.Status);

        var mismatch = await Assert.ThrowsAsync<ProviderIdentityActionException>(() =>
            fixture.Adapter.ExecuteIdentityActionAsync(
                fixture.Context,
                deallocate with
                {
                    ExpectedProviderVersion = noOp.Target.ProviderVersion,
                    Parameters = new Dictionary<string, object?>
                    {
                        ["subscriptionId"] = "22222222-2222-4222-8222-222222222222",
                        ["reason"] = "Verkeerde scope"
                    }
                },
                CancellationToken.None));
        Assert.Equal("subscriptionMismatch", mismatch.Code);
    }

    [Theory]
    [InlineData("azure-expired-token", "tokenExpired", false)]
    [InlineData("azure-wrong-tenant", "wrongTenant", false)]
    [InlineData("azure-unavailable", "providerUnavailable", true)]
    public async Task NegativeProviderStates_AreNormalizedWithoutSecretMaterial(
        string scenario,
        string expectedCode,
        bool retryable)
    {
        await using var fixture = await AzureFixture.CreateAsync(scenario);
        var page = await fixture.Adapter.GetInventoryPageAsync(
            fixture.Context,
            new ProviderInventoryRequest("full", "resources", null, null, 1),
            CancellationToken.None);
        Assert.Equal(expectedCode, page.Error?.Code);
        Assert.Equal(retryable, page.Error?.Retryable);
        Assert.DoesNotContain("token", page.Error?.SafeMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ResourceGraphDiscovery_UsesOnlyManagementOriginAndOpaqueContinuation()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$"""
                {"value":[{"subscriptionId":"{{SubscriptionId}}","displayName":"Northwind Production","state":"Enabled"}]}
                """),
            request =>
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert.Contains(SubscriptionId, body, StringComparison.Ordinal);
                Assert.Contains("ResourceContainers", body, StringComparison.Ordinal);
                Assert.DoesNotContain("synthetic-azure-token", body, StringComparison.Ordinal);
                return Json(HttpStatusCode.OK, $$"""
                    {
                      "data":[{
                        "id":"{{VmId}}",
                        "name":"vm-prod-01",
                        "type":"microsoft.compute/virtualmachines",
                        "subscriptionId":"{{SubscriptionId}}",
                        "resourceGroup":"rg-prod-01",
                        "location":"westeurope",
                        "tags":{"environment":"production"},
                        "properties":{"provisioningState":"Succeeded"}
                      }],
                      "$skipToken":"opaque-arg-state"
                    }
                    """);
            });
        var adapter = LiveAdapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("full", "resources", null, null, 1),
            CancellationToken.None);

        Assert.Null(page.Error);
        Assert.Equal(2, page.Items.Count);
        Assert.StartsWith("arg:", page.NextContinuation, StringComparison.Ordinal);
        Assert.DoesNotContain("opaque-arg-state", page.NextContinuation!, StringComparison.Ordinal);
        Assert.All(handler.RequestUris, uri => Assert.Equal("management.azure.com", uri.Host));
        Assert.Equal(HttpMethod.Get, handler.Methods[0]);
        Assert.Equal(HttpMethod.Post, handler.Methods[1]);
        Assert.Contains("api-version=2024-04-01", handler.RequestUris[1].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiagnoseWithoutVisibleSubscriptions_DoesNotClaimReaderCapability()
    {
        var handler = new QueueHandler(_ => Json(HttpStatusCode.OK, """{"value":[]}"""));

        var result = await LiveAdapter(handler).DiagnoseAsync(
            Context(),
            CancellationToken.None);

        Assert.Equal("connected", result.Status);
        Assert.Empty(result.ObservedState.GrantedPermissions);
        Assert.False(result.ObservedState.LiveWritesEnabled);
        Assert.Contains(
            "0 subscription(s) zichtbaar",
            Assert.Single(result.Diagnostics),
            StringComparison.Ordinal);
        Assert.Single(handler.RequestUris);
    }

    [Fact]
    public async Task DiagnoseClaimsReaderOnlyAfterEffectiveResourceGraphReadIsObserved()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$"""
                {"value":[{"subscriptionId":"{{SubscriptionId}}","displayName":"Fictional Subscription","state":"Enabled"}]}
                """),
            _ => Json(HttpStatusCode.OK, """
                {
                  "value":[{
                    "actions":["Microsoft.ResourceGraph/resources/read"],
                    "notActions":[]
                  }]
                }
                """));

        var result = await LiveAdapter(handler).DiagnoseAsync(
            Context(),
            CancellationToken.None);

        Assert.Equal("connected", result.Status);
        Assert.Contains(
            "Microsoft.ResourceGraph/resources/read",
            result.ObservedState.GrantedPermissions);
        Assert.Contains(
            "Azure.RBAC.Reader",
            result.ObservedState.GrantedPermissions);
        Assert.False(result.ObservedState.LiveWritesEnabled);
        Assert.Equal(2, handler.RequestUris.Count);
    }

    [Fact]
    public async Task GovernanceResourceGraph_UsesFixedQueryAndAllowlistedProjection()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$"""
                {"value":[{"subscriptionId":"{{SubscriptionId}}","displayName":"Northwind Production","state":"Enabled"}]}
                """),
            request =>
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert.Contains("AuthorizationResources", body, StringComparison.Ordinal);
                Assert.Contains("roleassignments", body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("synthetic-azure-token", body, StringComparison.Ordinal);
                return Json(HttpStatusCode.OK, $$"""
                    {
                      "data":[{
                        "id":"/subscriptions/{{SubscriptionId}}/providers/Microsoft.Authorization/roleAssignments/assignment-1",
                        "name":"assignment-1",
                        "type":"microsoft.authorization/roleassignments",
                        "subscriptionId":"{{SubscriptionId}}",
                        "properties":{
                          "principalId":"22222222-2222-4222-8222-222222222222",
                          "principalType":"Group",
                          "scope":"/subscriptions/{{SubscriptionId}}",
                          "roleDefinitionId":"/subscriptions/{{SubscriptionId}}/providers/Microsoft.Authorization/roleDefinitions/reader"
                        },
                        "roleDefinitionName":"Owner"
                      }]
                    }
                    """);
            });
        var page = await LiveAdapter(handler).GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.AzureRbacInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var assignment = Assert.Single(page.Items);
        Assert.Equal("azure.roleAssignment", assignment.ObjectType);
        Assert.Equal("Group", assignment.Properties["principalType"]);
        Assert.Equal("Owner", assignment.Properties["roleDefinitionName"]);
        Assert.True(assignment.IsPrivileged);
        Assert.Equal("azure-resource-graph", assignment.CollectionMethod);
        Assert.All(handler.RequestUris, uri => Assert.Equal("management.azure.com", uri.Host));
    }

    [Fact]
    public async Task PolicyResourceGraph_JoinsComplianceWithoutProviderPayloadLeakage()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$"""
                {"value":[{"subscriptionId":"{{SubscriptionId}}","displayName":"Northwind Production","state":"Enabled"}]}
                """),
            request =>
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert.Contains("PolicyResources", body, StringComparison.Ordinal);
                Assert.Contains("countif", body, StringComparison.Ordinal);
                Assert.Contains("nonCompliantResources", body, StringComparison.Ordinal);
                return Json(HttpStatusCode.OK, $$"""
                    {
                      "data":[{
                        "id":"/subscriptions/{{SubscriptionId}}/providers/Microsoft.Authorization/policyAssignments/require-tags",
                        "name":"require-tags",
                        "type":"microsoft.authorization/policyassignments",
                        "subscriptionId":"{{SubscriptionId}}",
                        "properties":{
                          "policyDefinitionId":"/providers/Microsoft.Authorization/policyDefinitions/definition-1",
                          "scope":"/subscriptions/{{SubscriptionId}}",
                          "enforcementMode":"Default"
                        },
                        "complianceState":"NonCompliant",
                        "nonCompliantResources":3,
                        "evaluatedResources":12
                      }]
                    }
                    """);
            });
        var page = await LiveAdapter(handler).GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.AzurePolicyInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var policy = Assert.Single(page.Items);
        Assert.Equal("azure.policyAssignment", policy.ObjectType);
        Assert.Equal("NonCompliant", policy.Status);
        Assert.Equal("high", policy.Risk);
        Assert.Equal(3L, policy.Properties["nonCompliantResources"]);
        Assert.DoesNotContain("rawResponse", JsonSerializer.Serialize(policy.Properties), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BudgetsAndCostQueries_UseCurrentStableApiVersionsWithoutNotificationTargets()
    {
        var budgetHandler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$$"""
                {"value":[{"subscriptionId":"{{{SubscriptionId}}}","displayName":"Northwind Production","state":"Enabled"}]}
                """),
            _ => Json(HttpStatusCode.OK, $$$"""
                {"value":[{
                  "id":"/subscriptions/{{{SubscriptionId}}}/providers/Microsoft.Consumption/budgets/monthly",
                  "name":"monthly",
                  "properties":{
                    "amount":1000,
                    "timeGrain":"Monthly",
                    "currentSpend":{"amount":600,"unit":"EUR"},
                    "forecastSpend":{"amount":850,"unit":"EUR"},
                    "notifications":{"Actual_GreaterThan_80_Percent":{"enabled":true,"contactEmails":["not-returned@example.invalid"]}}
                  }
                }]}
                """));
        var budgetPage = await LiveAdapter(budgetHandler).GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.AzureBudgetsInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);
        Assert.Null(budgetPage.Error);
        var budget = Assert.Single(budgetPage.Items);
        Assert.Equal("azure.budget", budget.ObjectType);
        Assert.Equal(1, budget.Properties["notificationCount"]);
        Assert.DoesNotContain("contactEmails", JsonSerializer.Serialize(budget.Properties), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("api-version=2024-08-01", budgetHandler.RequestUris[1].Query, StringComparison.Ordinal);

        var costHandler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$"""
                {"value":[{"subscriptionId":"{{SubscriptionId}}","displayName":"Northwind Production","state":"Enabled"}]}
                """),
            request =>
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert.Contains("\"type\":\"ActualCost\"", body, StringComparison.Ordinal);
                Assert.Contains("ResourceGroupName", body, StringComparison.Ordinal);
                return Json(HttpStatusCode.OK, """
                    {
                      "properties":{
                        "columns":[
                          {"name":"Cost","type":"Number"},
                          {"name":"ResourceGroupName","type":"String"},
                          {"name":"Currency","type":"String"}
                        ],
                        "rows":[[125.5,"rg-prod-01","EUR"]]
                      }
                    }
                    """);
            });
        var costPage = await LiveAdapter(costHandler).GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.AzureCostAllocationInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);
        Assert.Null(costPage.Error);
        var allocation = Assert.Single(costPage.Items);
        Assert.Equal("azure.costAllocation", allocation.ObjectType);
        Assert.Equal("rg-prod-01", allocation.DisplayName);
        Assert.Contains("api-version=2025-03-01", costHandler.RequestUris[1].Query, StringComparison.Ordinal);

        var noContentHandler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$"""
                {"value":[{"subscriptionId":"{{SubscriptionId}}","displayName":"Northwind Production","state":"Enabled"}]}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var empty = await LiveAdapter(noContentHandler).GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.AzureCostAllocationInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);
        Assert.Null(empty.Error);
        Assert.Empty(empty.Items);
        Assert.True(empty.Completed);
    }

    [Fact]
    public async Task Locks_UseStableArmContractAndExcludeNoteContent()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$$"""
                {"value":[{"subscriptionId":"{{{SubscriptionId}}}","displayName":"Northwind Production","state":"Enabled"}]}
                """),
            _ => Json(HttpStatusCode.OK, $$$"""
                {"value":[{
                  "id":"/subscriptions/{{{SubscriptionId}}}/resourceGroups/rg-prod-01/providers/Microsoft.Authorization/locks/prod-lock",
                  "name":"prod-lock",
                  "properties":{"level":"CanNotDelete","notes":"provider note must not cross the boundary"}
                }]}
                """));
        var page = await LiveAdapter(handler).GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.AzureLocksInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var item = Assert.Single(page.Items);
        Assert.Equal("azure.resourceLock", item.ObjectType);
        Assert.Equal("CanNotDelete", item.Properties["level"]);
        Assert.Equal(true, item.Properties["notesPresent"]);
        Assert.DoesNotContain("provider note", JsonSerializer.Serialize(item.Properties), StringComparison.Ordinal);
        Assert.Contains("api-version=2016-09-01", handler.RequestUris[1].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MockGovernanceInventory_CoversEverySectionAndKeepsProposalsEvidenceOnly()
    {
        await using var fixture = await AzureFixture.CreateAsync();
        var all = new List<ProviderInventoryObject>();
        foreach (var scope in McopConstants.AzureGovernanceInventoryScopes)
        {
            var page = await fixture.Adapter.GetInventoryPageAsync(
                fixture.Context,
                new ProviderInventoryRequest("full", scope, null, null, 1),
                CancellationToken.None);
            Assert.Null(page.Error);
            Assert.True(page.Completed);
            Assert.NotEmpty(page.Items);
            all.AddRange(page.Items);
        }

        Assert.Equal(10, all.Select(item => item.ObjectType).Distinct().Count());
        Assert.All(
            all.Where(item => item.ObjectType == "azure.optimizationProposal"),
            item =>
            {
                Assert.Equal("evidenceOnly", item.Properties["authorizationState"]);
                Assert.Equal(false, item.Properties["automaticExecutionAllowed"]);
            });
        var serialized = JsonSerializer.Serialize(all);
        Assert.DoesNotContain("accessToken", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("clientSecret", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ArmAction_PollsAllowlistedLocationAndValidatesLiveInstanceView()
    {
        var handler = new QueueHandler(
            _ => Accepted("https://management.azure.com/providers/Microsoft.Compute/locations/westeurope/operations/operation-1?api-version=2025-04-01"),
            _ => Json(HttpStatusCode.OK, """{"status":"Succeeded"}"""),
            _ => Json(HttpStatusCode.OK, $$"""
                {
                  "id":"{{VmId}}",
                  "name":"vm-prod-01",
                  "type":"Microsoft.Compute/virtualMachines",
                  "location":"westeurope",
                  "tags":{"environment":"production","criticality":"critical"},
                  "properties":{"provisioningState":"Succeeded"}
                }
                """),
            _ => Json(HttpStatusCode.OK, """{"statuses":[{"code":"PowerState/running","displayStatus":"VM running"}]}"""));
        var adapter = LiveAdapter(handler);
        var result = await adapter.ExecuteIdentityActionAsync(
            Context(),
            new ProviderIdentityActionRequest(
                McopConstants.RestartAzureVmActionCode,
                VmId,
                "azure.virtualMachine",
                new Dictionary<string, object?>
                {
                    ["subscriptionId"] = SubscriptionId,
                    ["reason"] = "Azure REST providercontract"
                },
                1,
                "azure-rest-contract-0001"),
            CancellationToken.None);

        Assert.Equal("succeeded", result.Status);
        Assert.Equal("running", result.Target.Properties["powerState"]);
        Assert.Equal("arm-live-instance-view", result.Target.CollectionMethod);
        Assert.Equal(
            [
                HttpMethod.Post,
                HttpMethod.Get,
                HttpMethod.Get,
                HttpMethod.Get
            ],
            handler.Methods);
        Assert.EndsWith(
            "/restart?api-version=2025-04-01",
            handler.RequestUris[0].PathAndQuery,
            StringComparison.Ordinal);
        Assert.EndsWith(
            "/instanceView?api-version=2025-04-01",
            handler.RequestUris[3].PathAndQuery,
            StringComparison.Ordinal);
        Assert.All(handler.RequestUris, uri => Assert.Equal("management.azure.com", uri.Host));
    }

    [Fact]
    public async Task ArmAction_RejectsCrossOriginLongRunningStatusBeforePolling()
    {
        var handler = new QueueHandler(_ => Accepted("https://attacker.invalid/operations/steal"));
        var adapter = LiveAdapter(handler);
        var error = await Assert.ThrowsAsync<ProviderIdentityActionException>(() =>
            adapter.ExecuteIdentityActionAsync(
                Context(),
                new ProviderIdentityActionRequest(
                    McopConstants.StartAzureVmActionCode,
                    VmId,
                    "azure.virtualMachine",
                    new Dictionary<string, object?>
                    {
                        ["subscriptionId"] = SubscriptionId,
                        ["reason"] = "Origin negative contract"
                    },
                    1,
                    "azure-origin-contract-0001"),
                CancellationToken.None));

        Assert.Equal("providerOriginRejected", error.Code);
        Assert.Single(handler.RequestUris);
    }

    [Fact]
    public async Task ArmAction_AcceptedPostStopsAtDeadlineWithoutRepeatingMutation()
    {
        var handler = new QueueHandler(
            _ =>
            {
                var response = Accepted(
                    "https://management.azure.com/providers/Microsoft.Compute/locations/westeurope/operations/operation-deadline?api-version=2025-04-01");
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
                return response;
            },
            _ => Json(HttpStatusCode.OK, $$"""
                {
                  "id":"{{VmId}}",
                  "name":"vm-prod-01",
                  "type":"Microsoft.Compute/virtualMachines",
                  "location":"westeurope",
                  "tags":{"environment":"production","criticality":"critical"},
                  "properties":{"provisioningState":"Updating"}
                }
                """),
            _ => Json(
                HttpStatusCode.OK,
                """{"statuses":[{"code":"PowerState/deallocated","displayStatus":"VM deallocated"}]}"""));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MCOP_AZURE_LRO_TIMEOUT_SECONDS"] = "1"
            })
            .Build();

        var result = await LiveAdapter(handler, configuration).ExecuteIdentityActionAsync(
            Context(),
            new ProviderIdentityActionRequest(
                McopConstants.StartAzureVmActionCode,
                VmId,
                "azure.virtualMachine",
                new Dictionary<string, object?>
                {
                    ["subscriptionId"] = SubscriptionId,
                    ["reason"] = "Azure deadline contract"
                },
                1,
                "azure-deadline-contract-0001"),
            CancellationToken.None);

        Assert.Equal("accepted", result.Status);
        Assert.Equal("pendingExternal", result.ValidationState);
        Assert.Equal(
            [HttpMethod.Post, HttpMethod.Get, HttpMethod.Get],
            handler.Methods);
        Assert.Single(handler.Methods, method => method == HttpMethod.Post);
        Assert.EndsWith(
            "/start?api-version=2025-04-01",
            handler.RequestUris[0].PathAndQuery,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResourceHealth_UsesCurrentEventsApiAndAllowlistedProjection()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$"""
                {"value":[{"subscriptionId":"{{SubscriptionId}}","displayName":"Northwind Production","state":"Enabled"}]}
                """),
            _ => Json(HttpStatusCode.OK, $$"""
                {
                  "value":[{
                    "id":"/subscriptions/{{SubscriptionId}}/providers/Microsoft.ResourceHealth/events/event-1",
                    "name":"event-1",
                    "properties":{
                      "title":"Fictional Azure Storage degradation",
                      "status":"Active",
                      "level":"Warning",
                      "eventType":"ServiceIssue",
                      "eventSubType":"Downtime",
                      "impactStartTime":"2026-07-18T04:00:00Z",
                      "lastUpdateTime":"2026-07-18T05:00:00Z",
                      "description":"MUST NOT MAP",
                      "impact":{
                        "impactedServices":[{"impactedService":"Azure Storage"}],
                        "impactedRegions":[{"impactedRegion":"West Europe"}]
                      }
                    }
                  }]
                }
                """));

        var page = await LiveAdapter(handler).GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.AzureServiceHealthInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var health = Assert.Single(page.Items);
        Assert.Equal("service.azureHealth", health.ObjectType);
        Assert.Equal("Azure Storage", health.Properties["service"]);
        Assert.Equal("high", health.Risk);
        Assert.DoesNotContain(
            "MUST NOT MAP",
            JsonSerializer.Serialize(health.Properties),
            StringComparison.Ordinal);
        Assert.EndsWith(
            "providers/Microsoft.ResourceHealth/events?api-version=2025-05-01",
            handler.RequestUris[1].PathAndQuery,
            StringComparison.Ordinal);
        Assert.All(handler.RequestUris, uri => Assert.Equal("management.azure.com", uri.Host));
    }

    [Fact]
    public async Task Sentinel_DiscoversWorkspacesAndExcludesCommentsEntitiesAndQueries()
    {
        var workspaceId =
            $"/subscriptions/{SubscriptionId}/resourceGroups/rg-sec/providers/Microsoft.OperationalInsights/workspaces/soc-we";
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$"""
                {"value":[{"subscriptionId":"{{SubscriptionId}}","displayName":"Northwind Production","state":"Enabled"}]}
                """),
            request =>
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert.Contains(
                    "microsoft.operationalinsights/workspaces",
                    body,
                    StringComparison.OrdinalIgnoreCase);
                return Json(HttpStatusCode.OK, $$"""
                    {
                      "data":[{
                        "id":"{{workspaceId}}",
                        "name":"soc-we",
                        "resourceGroup":"rg-sec",
                        "subscriptionId":"{{SubscriptionId}}"
                      }]
                    }
                    """);
            },
            _ => Json(HttpStatusCode.OK, $$"""
                {
                  "value":[{
                    "id":"{{workspaceId}}/providers/Microsoft.SecurityInsights/incidents/incident-1",
                    "name":"incident-1",
                    "properties":{
                      "title":"Fictional risky sign-ins",
                      "status":"Active",
                      "severity":"High",
                      "classification":"Undetermined",
                      "createdTimeUtc":"2026-07-18T04:00:00Z",
                      "lastModifiedTimeUtc":"2026-07-18T05:00:00Z",
                      "additionalData":{
                        "alertsCount":3,
                        "bookmarksCount":1,
                        "tactics":["InitialAccess"]
                      },
                      "comments":[{"message":"MUST NOT MAP"}],
                      "relatedAnalyticRuleIds":["MUST NOT MAP"],
                      "owner":{"email":"MUST NOT MAP"}
                    }
                  }]
                }
                """));

        var page = await LiveAdapter(handler).GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.SentinelIncidentsInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var incident = Assert.Single(page.Items);
        Assert.Equal("security.sentinelIncident", incident.ObjectType);
        Assert.Equal(3L, incident.Properties["alertCount"]);
        Assert.Equal("soc-we", incident.Properties["workspaceReference"]);
        var serialized = JsonSerializer.Serialize(incident.Properties);
        Assert.DoesNotContain("MUST NOT MAP", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("comments", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("owner", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(
            "providers/Microsoft.SecurityInsights/incidents?api-version=2025-06-01&$top=100",
            handler.RequestUris[2].PathAndQuery,
            StringComparison.Ordinal);
        Assert.All(handler.RequestUris, uri => Assert.Equal("management.azure.com", uri.Host));
    }

    private static AzureRestProviderAdapter LiveAdapter(
        QueueHandler handler,
        IConfiguration? configuration = null) =>
        new(
            new SingleClientFactory(new HttpClient(handler)),
            new SyntheticAzureTokenProvider(),
            configuration);

    private static ProviderAdapterContext Context()
    {
        var connection = new ProviderConnection
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            ProviderCode = McopConstants.AzureProviderCode,
            AuthMode = "delegated",
            Status = "connected",
            ConfigurationJson = "{}",
            HealthJson = "{}",
            ModuleOrApiVersionsJson = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var actorId = Guid.NewGuid();
        return new ProviderAdapterContext(
            connection.TenantId,
            actorId,
            Guid.NewGuid().ToString("D"),
            connection,
            new ProviderSessionRecord
            {
                Id = Guid.NewGuid(),
                ProviderConnectionId = connection.Id,
                ActorId = actorId,
                AccountSubject = "synthetic-azure-account",
                ResourceAudience = McopConstants.AzureAudience,
                GrantedScopesJson = "[\"https://management.azure.com/user_impersonation\"]",
                ObservedRolesJson = "[]",
                Status = "active",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage Accepted(string location)
    {
        var response = Json(HttpStatusCode.Accepted, "{}");
        response.Headers.Location = new Uri(location);
        response.Headers.Add("x-ms-request-id", "safe-contract-request-id");
        return response;
    }

    private sealed class SyntheticAzureTokenProvider : IAzureTokenProvider
    {
        public Task<string> AcquireAccessTokenAsync(
            ProviderAdapterContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult("synthetic-azure-token");
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class QueueHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> remaining = new(responses);

        public List<Uri> RequestUris { get; } = [];
        public List<HttpMethod> Methods { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("synthetic-azure-token", request.Headers.Authorization?.Parameter);
            RequestUris.Add(request.RequestUri ?? throw new Xunit.Sdk.XunitException("Request URI ontbreekt."));
            Methods.Add(request.Method);
            if (!remaining.TryDequeue(out var response))
            {
                throw new Xunit.Sdk.XunitException("De Azureadapter overschreed de verwachte requestbound.");
            }

            return Task.FromResult(response(request));
        }
    }

    private sealed class AzureFixture : IAsyncDisposable
    {
        private readonly SqliteConnection connection;
        private readonly McopDbContext database;

        private AzureFixture(
            SqliteConnection connection,
            McopDbContext database,
            MockAzureProviderAdapter adapter,
            ProviderAdapterContext context)
        {
            this.connection = connection;
            this.database = database;
            Adapter = adapter;
            Context = context;
        }

        public MockAzureProviderAdapter Adapter { get; }
        public ProviderAdapterContext Context { get; }

        public static async Task<AzureFixture> CreateAsync(string scenario = "healthy")
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<McopDbContext>()
                .UseSqlite(connection)
                .Options;
            var database = new McopDbContext(options);
            await database.Database.EnsureCreatedAsync();
            await MockTenantSeeder.SeedAsync(database, scenario, CancellationToken.None);
            var provider = await database.ProviderConnections.SingleAsync(item =>
                item.TenantId == McopConstants.MockTenantId
                && item.ProviderCode == McopConstants.AzureProviderCode);
            var state = MockTenantSeederAzureState.ForScenario(scenario);
            provider.Status = scenario switch
            {
                "azure-expired-token" => "reauthenticationRequired",
                "azure-unavailable" or "azure-wrong-tenant" => "unavailable",
                "azure-throttling" => "degraded",
                _ => "connected"
            };
            provider.ConfigurationJson = JsonSerializer.Serialize(
                state with { Scenario = scenario },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await database.SaveChangesAsync();
            return new AzureFixture(
                connection,
                database,
                new MockAzureProviderAdapter(database),
                new ProviderAdapterContext(
                    McopConstants.MockTenantId,
                    McopConstants.MockActorId,
                    "northwind-cloud-lab.example",
                    provider,
                    null));
        }

        public async ValueTask DisposeAsync()
        {
            await database.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
