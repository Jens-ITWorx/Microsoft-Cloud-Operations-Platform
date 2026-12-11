using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Mcop.Application;
using Mcop.Domain;
using Mcop.Infrastructure;

namespace Mcop.ProviderContract.Tests;

public sealed class GraphRestProviderContractTests
{
    [Fact]
    public async Task Diagnose_ObservesOnlyDirectActiveRolesForTheDelegatedActor()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, """{"value":[{"id":"fictional-organization"}]}"""),
            _ => Json(HttpStatusCode.OK, """{"value":[{"id":"fictional-user"}]}"""),
            _ => Json(HttpStatusCode.OK, """{"id":"11111111-1111-4111-8111-111111111111"}"""),
            _ => Json(HttpStatusCode.OK, """
                {
                  "value": [
                    {"roleDefinitionId":"22222222-2222-4222-8222-222222222222"},
                    {"roleDefinitionId":"33333333-3333-4333-8333-333333333333"}
                  ]
                }
                """),
            _ => Json(HttpStatusCode.OK, """
                {
                  "value": [
                    {"id":"22222222-2222-4222-8222-222222222222","displayName":"User Administrator"},
                    {"id":"33333333-3333-4333-8333-333333333333","displayName":"Groups Administrator"},
                    {"id":"44444444-4444-4444-8444-444444444444","displayName":"Unassigned Role"}
                  ]
                }
                """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));
        var context = Context();
        context.Session!.GrantedScopesJson =
            """["Organization.Read.All","User.Read","User.Read.All","RoleManagement.Read.Directory"]""";

        var result = await adapter.DiagnoseAsync(context, CancellationToken.None);

        Assert.Equal("connected", result.Status);
        Assert.Equal(
            ["Groups Administrator", "User Administrator"],
            result.ObservedState.DirectoryRoles);
        Assert.Equal(
            ["RoleManagement.Read.Directory", "User.Read"],
            tokenProvider.RequestedScopes[1]);
        Assert.Equal("/v1.0/me", handler.RequestUris[2].AbsolutePath);
        Assert.Equal(
            "/v1.0/roleManagement/directory/roleAssignments",
            handler.RequestUris[3].AbsolutePath);
        Assert.Contains(
            "principalId eq '11111111-1111-4111-8111-111111111111'",
            Uri.UnescapeDataString(handler.RequestUris[3].Query),
            StringComparison.Ordinal);
        Assert.Equal(
            "/v1.0/roleManagement/directory/roleDefinitions",
            handler.RequestUris[4].AbsolutePath);
    }

    [Fact]
    public async Task Diagnose_ObservesEnabledTenantLicenseFamiliesFromSubscribedSkus()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, """{"value":[{"id":"fictional-organization"}]}"""),
            _ => Json(HttpStatusCode.OK, """{"value":[{"id":"fictional-user"}]}"""),
            _ => Json(HttpStatusCode.OK, """
                {
                  "value": [
                    {
                      "skuPartNumber": "FICTIONAL_COLLABORATION",
                      "capabilityStatus": "Enabled",
                      "servicePlans": [{"servicePlanName":"TEAMS1"}]
                    },
                    {
                      "skuPartNumber": "FICTIONAL_PREMIUM_IDENTITY",
                      "capabilityStatus": "Enabled",
                      "servicePlans": [
                        {"servicePlanName":"AAD_PREMIUM"},
                        {"servicePlanName":"AAD_PREMIUM_P2"}
                      ]
                    },
                    {
                      "skuPartNumber": "FICTIONAL_DEVICE_MANAGEMENT",
                      "capabilityStatus": "Enabled",
                      "servicePlans": [{"servicePlanName":"INTUNE_A"}]
                    },
                    {
                      "skuPartNumber": "FICTIONAL_DISABLED",
                      "capabilityStatus": "Suspended",
                      "servicePlans": [{"servicePlanName":"TEAMS1"}]
                    }
                  ]
                }
                """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));
        var context = Context();
        context.Session!.GrantedScopesJson =
            """["Organization.Read.All","User.Read.All","LicenseAssignment.Read.All"]""";

        var result = await adapter.DiagnoseAsync(context, CancellationToken.None);

        Assert.Equal("connected", result.Status);
        Assert.Equal(
            [
                "Microsoft 365",
                "Microsoft Entra ID P1",
                "Microsoft Entra ID P2",
                "Microsoft Intune"
            ],
            result.ObservedState.Licenses);
        Assert.Equal(
            ["Organization.Read.All", "User.Read.All"],
            tokenProvider.RequestedScopes[0]);
        Assert.Equal(
            ["LicenseAssignment.Read.All"],
            tokenProvider.RequestedScopes[1]);
        Assert.Equal("/v1.0/subscribedSkus", handler.RequestUris[2].AbsolutePath);
        Assert.Contains(
            "$select=skuPartNumber,capabilityStatus,servicePlans",
            Uri.UnescapeDataString(handler.RequestUris[2].Query),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diagnose_LicenseEvidenceFailureRemainsConnectedAndFailClosed()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, """{"value":[{"id":"fictional-organization"}]}"""),
            _ => Json(HttpStatusCode.OK, """{"value":[{"id":"fictional-user"}]}"""),
            _ => Json(
                HttpStatusCode.Forbidden,
                """{"error":{"code":"Authorization_RequestDenied","message":"Synthetic denial."}}"""));
        var adapter = Adapter(handler);
        var context = Context();
        context.Session!.GrantedScopesJson =
            """["Organization.Read.All","User.Read.All","LicenseAssignment.Read.All"]""";

        var result = await adapter.DiagnoseAsync(context, CancellationToken.None);

        Assert.Equal("connected", result.Status);
        Assert.Empty(result.ObservedState.Licenses);
        Assert.Contains(
            result.Diagnostics,
            item => item.Contains("fail-closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UserInventory_MapsNormalizedPageAndPreservesOpaqueNextLink()
    {
        const string nextLink = "https://graph.microsoft.com/v1.0/users/delta?$skiptoken=opaque-value";
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$"""
                {
                  "value": [{
                    "id": "fictional-user-1",
                    "displayName": "Fictional User",
                    "userPrincipalName": "fictional.user@example.invalid",
                    "accountEnabled": true,
                    "userType": "Member"
                  }],
                  "@odata.nextLink": "{{nextLink}}"
                }
                """),
            _ => Batch(
                (200, """{"id":"fictional-manager-1","@odata.type":"#microsoft.graph.user"}"""),
                (200, """
                    {
                      "value":[{"id":"fictional-group-1","@odata.type":"#microsoft.graph.group"}],
                      "@odata.nextLink":"https://graph.microsoft.com/v1.0/users/fictional-user-1/memberOf/microsoft.graph.group?$skiptoken=opaque"
                    }
                    """),
                (200, """{"value":[{"id":"fictional-group-2","@odata.type":"#microsoft.graph.group"}]}""")),
            _ => Json(HttpStatusCode.OK, """{"value":[{"id":"fictional-group-2","@odata.type":"#microsoft.graph.group"}]}"""));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("full", "users", null, null, 1),
            CancellationToken.None);

        Assert.Null(page.Error);
        Assert.Equal(nextLink, page.NextContinuation);
        Assert.Single(page.Items);
        Assert.Equal("fictional-user-1", page.Items[0].ExternalId);
        Assert.Equal("identity.user", page.Items[0].ObjectType);
        Assert.Equal("active", page.Items[0].Status);
        Assert.Equal("complete", page.Items[0].Coverage!["manager"]);
        Assert.Equal(4, page.Items[0].Relationships!.Count);
        Assert.Equal(["User.Read.All", "GroupMember.Read.All"], tokenProvider.RequestedScopes[0]);
        Assert.All(handler.RequestUris, uri => Assert.Equal("graph.microsoft.com", uri.Host));

        // Drie relatiecalls kosten samen één batch; alleen de opaque vervolgpagina
        // van directMembership vraagt nog een los request.
        Assert.Equal(3, handler.RequestUris.Count);
        Assert.Equal("/v1.0/$batch", handler.RequestUris[1].AbsolutePath);
        Assert.Equal(HttpMethod.Post, handler.Methods[1]);
        Assert.Contains("/users/fictional-user-1/manager", handler.RequestBodies[1], StringComparison.Ordinal);
        Assert.Contains("$top=999", handler.RequestBodies[1], StringComparison.Ordinal);
        Assert.Equal(
            "/v1.0/users/fictional-user-1/memberOf/microsoft.graph.group",
            handler.RequestUris[2].AbsolutePath);
    }

    [Fact]
    public async Task ThrottledBatchSubResponse_FallsBackToSingleRequestWithRetryAfter()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, """
                {
                  "value":[{
                    "id":"fictional-user-1",
                    "displayName":"Fictional User",
                    "userPrincipalName":"fictional.user@example.invalid",
                    "accountEnabled":true,
                    "userType":"Member"
                  }],
                  "@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/delta?$deltatoken=opaque"
                }
                """),
            _ => Batch(
                (200, """{"id":"fictional-manager-1","@odata.type":"#microsoft.graph.user"}"""),
                (429, """{"error":{"code":"TooManyRequests"}}"""),
                (200, """{"value":[{"id":"fictional-group-2","@odata.type":"#microsoft.graph.group"}]}""")),
            _ => Throttled(),
            _ => Json(HttpStatusCode.OK, """{"value":[{"id":"fictional-group-1","@odata.type":"#microsoft.graph.group"}]}"""));
        var adapter = Adapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("delta", "users", null, null, 1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var user = Assert.Single(page.Items);
        Assert.Equal("complete", user.Coverage!["manager"]);
        Assert.Equal("complete", user.Coverage["directMembership"]);
        Assert.Equal("complete", user.Coverage["transitiveMembership"]);
        Assert.Contains(
            user.Relationships!,
            item => item.TargetExternalId == "fictional-group-1" && item.ProjectionType == "direct");

        // De getrottelde subrequest is buiten de batch opnieuw gedaan, mét de
        // bounded Retry-After-retry van het losse pad.
        Assert.Equal(4, handler.RequestUris.Count);
        Assert.Equal("/v1.0/$batch", handler.RequestUris[1].AbsolutePath);
        Assert.Equal(
            "/v1.0/users/fictional-user-1/memberOf/microsoft.graph.group",
            handler.RequestUris[2].AbsolutePath);
        Assert.Equal(handler.RequestUris[2].AbsolutePath, handler.RequestUris[3].AbsolutePath);
    }

    [Fact]
    public async Task BatchTransportFailure_FallsBackToIndividualRelationshipRequests()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, """
                {
                  "value":[{
                    "id":"fictional-user-1",
                    "displayName":"Fictional User",
                    "userPrincipalName":"fictional.user@example.invalid",
                    "accountEnabled":true,
                    "userType":"Member"
                  }],
                  "@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/delta?$deltatoken=opaque"
                }
                """),
            _ => new HttpResponseMessage(HttpStatusCode.BadGateway),
            _ => Json(HttpStatusCode.OK, """{"id":"fictional-manager-1","@odata.type":"#microsoft.graph.user"}"""),
            _ => Json(HttpStatusCode.OK, """{"value":[{"id":"fictional-group-1","@odata.type":"#microsoft.graph.group"}]}"""),
            _ => Json(HttpStatusCode.OK, """{"value":[{"id":"fictional-group-1","@odata.type":"#microsoft.graph.group"}]}"""));
        var adapter = Adapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("delta", "users", null, null, 1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var user = Assert.Single(page.Items);
        Assert.Equal("complete", user.Coverage!["manager"]);
        Assert.Equal("complete", user.Coverage["directMembership"]);
        Assert.Equal("complete", user.Coverage["transitiveMembership"]);
        Assert.Equal(5, handler.RequestUris.Count);
        Assert.Equal("/v1.0/users/fictional-user-1/manager", handler.RequestUris[2].AbsolutePath);
    }

    [Fact]
    public async Task CursorOutsideGraphV1Origin_IsRejectedBeforeNetworkCall()
    {
        var handler = new QueueHandler(_ => throw new Xunit.Sdk.XunitException("HTTP mag niet worden aangeroepen."));
        var adapter = Adapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "delta",
                "users",
                "https://attacker.invalid/v1.0/users/delta?$skiptoken=opaque",
                null,
                1),
            CancellationToken.None);

        Assert.Equal("security", page.Error?.Category);
        Assert.Equal("inventory.cursorOriginInvalid", page.Error?.Code);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task GoneDeltaState_RequestsControlledFullSynchronization()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Gone);
        response.Headers.Add("request-id", "safe-request-reference");
        var handler = new QueueHandler(_ => response);
        var adapter = Adapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "delta",
                "users",
                "https://graph.microsoft.com/v1.0/users/delta?$deltatoken=expired",
                null,
                1),
            CancellationToken.None);

        Assert.True(page.CursorInvalid);
        Assert.Equal("syncStateNotFound", page.Error?.Code);
        Assert.Equal("safe-request-reference", page.Error?.TechnicalReference);
    }

    [Fact]
    public async Task TooManyRequests_HonorsBoundedRetryAndSucceedsOnThirdAttempt()
    {
        var handler = new QueueHandler(
            _ => Throttled(),
            _ => Throttled(),
            _ => Json(HttpStatusCode.OK, """{"value": [], "@odata.deltaLink": "https://graph.microsoft.com/v1.0/users/delta?$deltatoken=next"}"""));
        var adapter = Adapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("full", "users", null, null, 1),
            CancellationToken.None);

        Assert.Null(page.Error);
        Assert.True(page.Completed);
        Assert.Equal(3, handler.RequestUris.Count);
    }

    [Fact]
    public async Task GroupDelta_MapsTypeSourceAndExplicitPartialOwnerCoverage()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, """
                {
                  "value": [{
                    "id": "fictional-group-1",
                    "displayName": "Fictional Dynamic Group",
                    "mailEnabled": false,
                    "securityEnabled": true,
                    "groupTypes": [],
                    "membershipRule": "user.country -eq \"BE\"",
                    "onPremisesSyncEnabled": false
                  }],
                  "@odata.deltaLink": "https://graph.microsoft.com/v1.0/groups/delta?$deltatoken=opaque"
                }
                """),
            _ => Batch(
                (200, """{"value":[{"id":"fictional-owner-1","@odata.type":"#microsoft.graph.user"}]}"""),
                (200, """{"value":[{"id":"fictional-user-1","@odata.type":"#microsoft.graph.user"},{"id":"fictional-child-group","@odata.type":"#microsoft.graph.group"}]}"""),
                (200, """{"value":[{"id":"fictional-user-1","@odata.type":"#microsoft.graph.user"}]}""")));
        var adapter = Adapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("delta", "groups", null, null, 1),
            CancellationToken.None);

        var group = Assert.Single(page.Items);
        Assert.Equal("identity.group", group.ObjectType);
        Assert.Equal("cloud", group.SourceOfAuthority);
        Assert.Equal("partial", group.Coverage!["owners"]);
        Assert.Contains(group.Relationships!, item => item.RelationshipType == "OWNED_BY" && item.Coverage == "partial");
        Assert.Contains(group.Relationships!, item => item.RelationshipType == "HAS_MEMBER" && item.ProjectionType == "direct");
        Assert.Contains(group.Relationships!, item => item.RelationshipType == "HAS_MEMBER" && item.ProjectionType == "transitive");
        Assert.Equal("dynamic", group.Properties["membershipType"]);
    }

    [Fact]
    public async Task RelationshipPermissionFailure_PreservesObjectAndMarksCoveragePartial()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, """
                {
                  "value":[{
                    "id":"fictional-user-1",
                    "displayName":"Fictional User",
                    "userPrincipalName":"fictional.user@example.invalid",
                    "accountEnabled":true,
                    "userType":"Member"
                  }],
                  "@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/delta?$deltatoken=opaque"
                }
                """),
            _ => Batch(
                (403, """{"error":{"code":"Authorization_RequestDenied"}}"""),
                (403, """{"error":{"code":"Authorization_RequestDenied"}}"""),
                (403, """{"error":{"code":"Authorization_RequestDenied"}}""")));
        var adapter = Adapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("delta", "users", null, null, 1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var user = Assert.Single(page.Items);
        Assert.Empty(user.Relationships!);
        Assert.Equal("partial", user.Coverage!["manager"]);
        Assert.Equal("partial", user.Coverage["directMembership"]);
        Assert.Equal("partial", user.Coverage["transitiveMembership"]);
    }

    [Fact]
    public async Task RemoveMembership_AlwaysUsesRefSuffixAndLeastPrivilegedWriteScope()
    {
        var handler = new QueueHandler(
            request => new HttpResponseMessage(HttpStatusCode.NoContent),
            request => Json(HttpStatusCode.OK, """
                {
                  "id": "fictional-group-1",
                  "displayName": "Fictional Group",
                  "mailEnabled": false,
                  "securityEnabled": true,
                  "groupTypes": [],
                  "onPremisesSyncEnabled": false
                }
                """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var result = await adapter.ExecuteIdentityActionAsync(
            Context(),
            new ProviderIdentityActionRequest(
                McopConstants.RemoveGroupMemberActionCode,
                "fictional-group-1",
                "identity.group",
                new Dictionary<string, object?> { ["memberExternalId"] = "fictional-user-1" },
                1,
                "contract-idempotency-key"),
            CancellationToken.None);

        Assert.Equal(HttpMethod.Delete, handler.Methods[0]);
        Assert.EndsWith(
            "/v1.0/groups/fictional-group-1/members/fictional-user-1/$ref",
            handler.RequestUris[0].AbsolutePath,
            StringComparison.Ordinal);
        Assert.Equal(["GroupMember.ReadWrite.All"], tokenProvider.RequestedScopes[0]);
        Assert.Equal("succeeded", result.Status);
    }

    [Fact]
    public async Task ProfileUpdate_UsesFineGrainedUserReadUpdatePermission()
    {
        var handler = new QueueHandler(
            _ => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => Json(HttpStatusCode.OK, """
                {
                  "id": "fictional-user-1",
                  "displayName": "Fictional User",
                  "userPrincipalName": "fictional.user@example.invalid",
                  "accountEnabled": true,
                  "userType": "Member",
                  "onPremisesSyncEnabled": false,
                  "department": "Platform"
                }
                """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        await adapter.ExecuteIdentityActionAsync(
            Context(),
            new ProviderIdentityActionRequest(
                McopConstants.UpdateUserProfileActionCode,
                "fictional-user-1",
                "identity.user",
                new Dictionary<string, object?> { ["department"] = "Platform" },
                1,
                "contract-idempotency-key"),
            CancellationToken.None);

        Assert.Equal(HttpMethod.Patch, handler.Methods[0]);
        Assert.Equal(["User.ReadUpdate.All"], tokenProvider.RequestedScopes[0]);
        Assert.DoesNotContain("Directory.ReadWrite.All", tokenProvider.RequestedScopes.SelectMany(item => item));
    }

    [Fact]
    public async Task ManagerAssignment_UsesDedicatedRefContractAndUserReadWritePermission()
    {
        var handler = new QueueHandler(
            _ => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => Json(HttpStatusCode.OK, """{"id":"fictional-manager-1"}"""),
            _ => Json(HttpStatusCode.OK, """
                {
                  "id": "fictional-user-1",
                  "displayName": "Fictional User",
                  "userPrincipalName": "fictional.user@example.invalid",
                  "accountEnabled": true,
                  "userType": "Member",
                  "onPremisesSyncEnabled": false
                }
                """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var result = await adapter.ExecuteIdentityActionAsync(
            Context(),
            new ProviderIdentityActionRequest(
                McopConstants.UpdateUserProfileActionCode,
                "fictional-user-1",
                "identity.user",
                new Dictionary<string, object?> { ["managerExternalId"] = "fictional-manager-1" },
                1,
                "contract-idempotency-key"),
            CancellationToken.None);

        Assert.Equal(HttpMethod.Put, handler.Methods[0]);
        Assert.EndsWith("/v1.0/users/fictional-user-1/manager/$ref", handler.RequestUris[0].AbsolutePath, StringComparison.Ordinal);
        Assert.Contains("fictional-manager-1", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Equal(["User.ReadWrite.All"], tokenProvider.RequestedScopes[0]);
        Assert.Equal("succeeded", result.ValidationState);
    }

    [Fact]
    public async Task ManagerRemoval_UsesDedicatedDeleteRefContract()
    {
        var handler = new QueueHandler(
            _ => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => Json(HttpStatusCode.OK, """
                {
                  "id": "fictional-user-1",
                  "displayName": "Fictional User",
                  "userPrincipalName": "fictional.user@example.invalid",
                  "accountEnabled": true,
                  "userType": "Member",
                  "onPremisesSyncEnabled": false
                }
                """));
        var adapter = Adapter(handler);

        await adapter.ExecuteIdentityActionAsync(
            Context(),
            new ProviderIdentityActionRequest(
                McopConstants.UpdateUserProfileActionCode,
                "fictional-user-1",
                "identity.user",
                new Dictionary<string, object?> { ["managerExternalId"] = null },
                1,
                "contract-idempotency-key"),
            CancellationToken.None);

        Assert.Equal(HttpMethod.Delete, handler.Methods[0]);
        Assert.EndsWith("/v1.0/users/fictional-user-1/manager/$ref", handler.RequestUris[0].AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(string.Empty, handler.RequestBodies[0]);
    }

    [Fact]
    public async Task LicenseInventory_UsesStableV1SubscribedSkusAssignmentStatesAndLicenseDetails()
    {
        const string skuId = "11111111-1111-4111-8111-111111111111";
        const string planId = "22222222-2222-4222-8222-222222222222";
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, $$"""
                {
                  "value":[{
                    "id":"synthetic-subscription",
                    "skuId":"{{skuId}}",
                    "skuPartNumber":"FICTIONAL_E3",
                    "appliesTo":"User",
                    "capabilityStatus":"Enabled",
                    "consumedUnits":3,
                    "prepaidUnits":{"enabled":10,"warning":0,"suspended":0,"lockedOut":0},
                    "servicePlans":[{
                      "servicePlanId":"{{planId}}",
                      "servicePlanName":"FICTIONAL_EXCHANGE",
                      "provisioningStatus":"Success",
                      "appliesTo":"User"
                    }]
                  }]
                }
                """),
            _ => Json(HttpStatusCode.OK, $$"""
                {
                  "value":[{
                    "id":"fictional-user-1",
                    "displayName":"Fictional User",
                    "userPrincipalName":"fictional.user@example.invalid",
                    "accountEnabled":true,
                    "licenseAssignmentStates":[
                      {"skuId":"{{skuId}}","assignedByGroup":null,"disabledPlans":[],"state":"Active","error":null},
                      {"skuId":"{{skuId}}","assignedByGroup":"fictional-group-1","disabledPlans":[],"state":"ActiveWithError","error":"Dependency"}
                    ]
                  }]
                }
                """),
            _ => Json(HttpStatusCode.OK, $$"""
                {
                  "value":[{
                    "skuId":"{{skuId}}",
                    "skuPartNumber":"FICTIONAL_E3",
                    "servicePlans":[{
                      "servicePlanId":"{{planId}}",
                      "servicePlanName":"FICTIONAL_EXCHANGE",
                      "provisioningStatus":"Success",
                      "appliesTo":"User"
                    }]
                  }]
                }
                """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var page = await adapter.GetLicenseInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("full", McopConstants.LicenseInventoryScope, null, null, 1),
            CancellationToken.None);

        Assert.Null(page.Error);
        Assert.True(page.Completed);
        var sku = Assert.Single(page.Skus);
        Assert.Equal("FICTIONAL_E3", sku.SkuPartNumber);
        Assert.Equal(7, sku.EnabledUnits - sku.ConsumedUnits);
        Assert.Equal(2, page.Assignments.Count);
        Assert.Contains(page.Assignments, item => item.IsDirect);
        Assert.Contains(page.Assignments, item =>
            !item.IsDirect && item.AssignedByGroupExternalId == "fictional-group-1" && item.AssignmentError == "Dependency");
        Assert.Equal(["LicenseAssignment.Read.All", "User.Read.All"], tokenProvider.RequestedScopes.Single());
        Assert.All(handler.RequestUris, uri =>
        {
            Assert.Equal("graph.microsoft.com", uri.Host);
            Assert.StartsWith("/v1.0/", uri.AbsolutePath, StringComparison.Ordinal);
            Assert.DoesNotContain("/beta/", uri.AbsolutePath, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task AssignLicense_UsesAllowlistedPostWriteScopeAndLiveAssignmentValidation()
    {
        const string skuId = "11111111-1111-4111-8111-111111111111";
        var user = """
            {
              "id":"fictional-user-1",
              "displayName":"Fictional User",
              "userPrincipalName":"fictional.user@example.invalid",
              "accountEnabled":true,
              "userType":"Member",
              "usageLocation":"BE",
              "onPremisesSyncEnabled":false
            }
            """;
        var skus = $$"""
            {
              "value":[{
                "id":"synthetic-subscription",
                "skuId":"{{skuId}}",
                "skuPartNumber":"FICTIONAL_E3",
                "appliesTo":"User",
                "capabilityStatus":"Enabled",
                "consumedUnits":1,
                "prepaidUnits":{"enabled":10,"warning":0,"suspended":0,"lockedOut":0},
                "servicePlans":[]
              }]
            }
            """;
        var before = $$"""
            {
              "id":"fictional-user-1",
              "displayName":"Fictional User",
              "userPrincipalName":"fictional.user@example.invalid",
              "accountEnabled":true,
              "licenseAssignmentStates":[]
            }
            """;
        var after = $$"""
            {
              "id":"fictional-user-1",
              "displayName":"Fictional User",
              "userPrincipalName":"fictional.user@example.invalid",
              "accountEnabled":true,
              "licenseAssignmentStates":[
                {"skuId":"{{skuId}}","assignedByGroup":null,"disabledPlans":[],"state":"Active","error":null}
              ]
            }
            """;
        var details = $$"""
            {"value":[{"skuId":"{{skuId}}","skuPartNumber":"FICTIONAL_E3","servicePlans":[]}]}
            """;
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, user),
            _ => Json(HttpStatusCode.OK, skus),
            _ => Json(HttpStatusCode.OK, before),
            _ => Json(HttpStatusCode.OK, """{"value":[]}"""),
            _ =>
            {
                var response = Json(HttpStatusCode.OK, user);
                response.Headers.Add("request-id", "safe-license-request");
                return response;
            },
            _ => Json(HttpStatusCode.OK, user),
            _ => Json(HttpStatusCode.OK, skus),
            _ => Json(HttpStatusCode.OK, after),
            _ => Json(HttpStatusCode.OK, details));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var result = await adapter.ExecuteIdentityActionAsync(
            Context(),
            new ProviderIdentityActionRequest(
                McopConstants.AssignLicenseActionCode,
                "fictional-user-1",
                "identity.user",
                new Dictionary<string, object?>
                {
                    ["skuId"] = skuId,
                    ["disabledPlanIds"] = Array.Empty<string>()
                },
                1,
                "contract-license-idempotency-key"),
            CancellationToken.None);

        Assert.Equal(HttpMethod.Post, handler.Methods[4]);
        Assert.EndsWith(
            "/v1.0/users/fictional-user-1/assignLicense",
            handler.RequestUris[4].AbsolutePath,
            StringComparison.Ordinal);
        Assert.Contains("\"addLicenses\"", handler.RequestBodies[4], StringComparison.Ordinal);
        Assert.Contains(skuId, handler.RequestBodies[4], StringComparison.Ordinal);
        Assert.Contains(
            tokenProvider.RequestedScopes,
            scopes => scopes.SequenceEqual(["LicenseAssignment.ReadWrite.All"]));
        Assert.Equal("succeeded", result.ValidationState);
        Assert.NotNull(result.Licensing);
        Assert.Contains(result.Licensing.Assignments, item => item.IsDirect && item.ExternalSkuId == skuId);
    }

    [Fact]
    public async Task LicenseDelta_IsRejectedBeforeNetworkBecauseAssignmentStateIsNotTracked()
    {
        var handler = new QueueHandler(_ => throw new Xunit.Sdk.XunitException("HTTP mag niet worden aangeroepen."));
        var adapter = Adapter(handler);

        var page = await adapter.GetLicenseInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("delta", McopConstants.LicenseInventoryScope, null, null, 1),
            CancellationToken.None);

        Assert.Equal("licenseDeltaUnsupported", page.Error?.Code);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task GovernanceCollectors_UseExactV1RoutesPermissionsAndNormalizedTypes()
    {
        var contracts = new[]
        {
            (
                McopConstants.DirectoryRoleDefinitionsInventoryScope,
                "/v1.0/roleManagement/directory/roleDefinitions",
                "RoleManagement.Read.Directory",
                "identity.directoryRole",
                """{"value":[{"id":"fictional-role","displayName":"Fictional Role","isBuiltIn":true,"isEnabled":true}]}"""),
            (
                McopConstants.DirectoryRoleAssignmentsInventoryScope,
                "/v1.0/roleManagement/directory/roleAssignmentScheduleInstances",
                "RoleAssignmentSchedule.Read.Directory",
                "identity.roleAssignment",
                """{"value":[{"id":"fictional-assignment","principalId":"fictional-principal","roleDefinitionId":"fictional-role","directoryScopeId":"/"}]}"""),
            (
                McopConstants.DirectoryRoleEligibilitiesInventoryScope,
                "/v1.0/roleManagement/directory/roleEligibilityScheduleInstances",
                "RoleEligibilitySchedule.Read.Directory",
                "identity.roleEligibility",
                """{"value":[{"id":"fictional-eligibility","principalId":"fictional-principal","roleDefinitionId":"fictional-role","directoryScopeId":"/"}]}"""),
            (
                McopConstants.AuthenticationMethodsInventoryScope,
                "/v1.0/reports/authenticationMethods/userRegistrationDetails",
                "AuditLog.Read.All",
                "identity.authenticationRegistration",
                """{"value":[{"id":"fictional-user","userDisplayName":"Fictional Admin","userPrincipalName":"fictional@example.invalid","isAdmin":true,"isMfaCapable":false,"isMfaRegistered":false}]}"""),
            (
                McopConstants.GuestsInventoryScope,
                "/v1.0/users",
                "User.Read.All",
                "identity.guest",
                """{"value":[{"id":"fictional-guest","displayName":"Fictional Guest","userType":"Guest","accountEnabled":true,"externalUserState":"Accepted"}]}"""),
            (
                McopConstants.ConditionalAccessInventoryScope,
                "/v1.0/identity/conditionalAccess/policies",
                "Policy.Read.All",
                "identity.conditionalAccessPolicy",
                """{"value":[{"id":"fictional-policy","displayName":"Fictional Policy","state":"enabled","conditions":{},"grantControls":{}}]}"""),
            (
                McopConstants.AccessReviewsInventoryScope,
                "/v1.0/identityGovernance/accessReviews/definitions",
                "AccessReview.Read.All",
                "identity.accessReview",
                """{"value":[{"id":"fictional-review","displayName":"Fictional Review","status":"InProgress","scope":{},"settings":{}}]}"""),
            (
                McopConstants.ServicePrincipalsInventoryScope,
                "/v1.0/servicePrincipals",
                "Application.Read.All",
                "identity.servicePrincipal",
                """{"value":[{"id":"fictional-sp","appId":"fictional-app-id","displayName":"Fictional Enterprise App","servicePrincipalType":"Application","accountEnabled":true,"appRoleAssignments":[]}]}"""),
            (
                McopConstants.ConsentGrantsInventoryScope,
                "/v1.0/oauth2PermissionGrants",
                "Directory.Read.All",
                "identity.delegatedConsentGrant",
                """{"value":[{"id":"fictional-grant","clientId":"fictional-sp","consentType":"AllPrincipals","resourceId":"fictional-resource","scope":"User.Read"}]}""")
        };

        foreach (var contract in contracts)
        {
            var handler = new QueueHandler(_ => Json(HttpStatusCode.OK, contract.Item5));
            var tokenProvider = new SyntheticTokenProvider();
            var adapter = new GraphRestProviderAdapter(
                tokenProvider,
                new SingleClientFactory(new HttpClient(handler)));

            var page = await adapter.GetInventoryPageAsync(
                Context(),
                new ProviderInventoryRequest("full", contract.Item1, null, null, 1),
                CancellationToken.None);

            Assert.Null(page.Error);
            Assert.True(page.Completed);
            Assert.Equal(contract.Item4, Assert.Single(page.Items).ObjectType);
            Assert.Equal(contract.Item2, Assert.Single(handler.RequestUris).AbsolutePath);
            Assert.Equal([contract.Item3], Assert.Single(tokenProvider.RequestedScopes));
            if (contract.Item1 == McopConstants.ConsentGrantsInventoryScope)
            {
                Assert.Empty(Assert.Single(handler.RequestUris).Query);
                Assert.DoesNotContain(
                    "expiryTime",
                    System.Text.Json.JsonSerializer.Serialize(page.Items),
                    StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task RetentionLabels_UsesOnlyTheOfficialV1ListContract()
    {
        var handler = new QueueHandler(_ => Json(HttpStatusCode.OK, """
            {
              "value":[{
                "id":"fictional-retention-label",
                "displayName":"Fictional retention",
                "behaviorDuringRetentionPeriod":"retain",
                "actionAfterRetentionPeriod":"none",
                "retentionTrigger":"dateCreated",
                "retentionDuration":{"days":30},
                "defaultRecordBehavior":"startUnlocked"
              }]
            }
            """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.PurviewRetentionInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        Assert.Equal("security.purviewRetentionLabel", Assert.Single(page.Items).ObjectType);
        var request = Assert.Single(handler.RequestUris);
        Assert.Equal("/v1.0/security/labels/retentionLabels", request.AbsolutePath);
        Assert.Empty(request.Query);
        Assert.Equal(["RecordsManagement.Read.All"], Assert.Single(tokenProvider.RequestedScopes));
    }

    [Theory]
    [InlineData(
        "AadPremiumLicenseRequired",
        "licensing",
        "De vereiste Microsoft Entra-licentie ontbreekt voor deze providercollectie.")]
    [InlineData(
        "Authentication_RequestFromNonPremiumTenantOrB2CTenant",
        "licensing",
        "De vereiste Microsoft Entra-licentie ontbreekt voor deze providercollectie.")]
    [InlineData(
        "Unauthorized",
        "authorization",
        "De vereiste Microsoftrol, providerpermission of workloadtoegang ontbreekt.")]
    public async Task GraphWorkloadErrors_AreClassifiedWithoutClaimingTokenExpiry(
        string graphCode,
        string category,
        string safeMessage)
    {
        var handler = new QueueHandler(_ => Json(
            graphCode == "Unauthorized"
                ? HttpStatusCode.Unauthorized
                : HttpStatusCode.Forbidden,
            System.Text.Json.JsonSerializer.Serialize(
                new { error = new { code = graphCode } })));
        var adapter = Adapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                graphCode == "Unauthorized"
                    ? McopConstants.DefenderIncidentsInventoryScope
                    : McopConstants.AuthenticationMethodsInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Equal(graphCode, page.Error?.Code);
        Assert.Equal(category, page.Error?.Category);
        Assert.Equal(safeMessage, page.Error?.SafeMessage);
    }

    [Fact]
    public async Task ApplicationCredentialInventory_CollectsLifecycleMetadataButNeverSecretText()
    {
        var handler = new QueueHandler(_ => Json(HttpStatusCode.OK, """
            {
              "value":[{
                "id":"fictional-application",
                "appId":"fictional-client-id",
                "displayName":"Fictional Application",
                "signInAudience":"AzureADMyOrg",
                "passwordCredentials":[{
                  "keyId":"fictional-password-key",
                  "displayName":"Deployment password",
                  "startDateTime":"2026-01-01T00:00:00Z",
                  "endDateTime":"2026-08-01T00:00:00Z",
                  "hint":"abc",
                  "secretText":"must-never-cross-provider-boundary"
                }],
                "keyCredentials":[{
                  "keyId":"fictional-certificate-key",
                  "displayName":"Deployment certificate",
                  "startDateTime":"2026-01-01T00:00:00Z",
                  "endDateTime":"2027-01-01T00:00:00Z",
                  "customKeyIdentifier":"not-required-for-lifecycle"
                }]
              }]
            }
            """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.ApplicationsInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        Assert.Equal(3, page.Items.Count);
        Assert.Single(page.Items, item => item.ObjectType == "identity.application");
        var credentials = page.Items.Where(item => item.ObjectType == "identity.applicationCredential").ToArray();
        Assert.Equal(2, credentials.Length);
        Assert.All(credentials, credential =>
        {
            Assert.Equal("notCollected", credential.Coverage!["secretMaterial"]);
            Assert.DoesNotContain("secret", credential.Properties.Keys, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(
                "must-never-cross-provider-boundary",
                System.Text.Json.JsonSerializer.Serialize(credential),
                StringComparison.Ordinal);
        });
        Assert.Equal(["Application.Read.All"], Assert.Single(tokenProvider.RequestedScopes));
    }

    [Fact]
    public async Task ServicePrincipalInventory_NormalizesApplicationConsentSeparately()
    {
        var handler = new QueueHandler(_ => Json(HttpStatusCode.OK, """
            {
              "value":[{
                "id":"fictional-service-principal",
                "appId":"fictional-app-id",
                "displayName":"Fictional Enterprise Application",
                "servicePrincipalType":"Application",
                "accountEnabled":true,
                "appRoleAssignments":[{
                  "id":"fictional-app-role-grant",
                  "principalId":"fictional-service-principal",
                  "resourceId":"fictional-graph-principal",
                  "appRoleId":"fictional-directory-read-role",
                  "createdDateTime":"2026-01-01T00:00:00Z"
                }]
              }]
            }
            """));
        var adapter = Adapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.ServicePrincipalsInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        Assert.Single(page.Items, item => item.ObjectType == "identity.servicePrincipal");
        var grant = Assert.Single(
            page.Items,
            item => item.ObjectType == "identity.applicationConsentGrant");
        Assert.True(grant.IsPrivileged);
        Assert.Equal("application", grant.Properties["grantType"]);
        Assert.Equal("fictional-service-principal", grant.Properties["clientId"]);
    }

    [Fact]
    public async Task GovernancePagingOutsideGraphOriginAndDeltaMode_AreRejectedBeforeNetwork()
    {
        var handler = new QueueHandler(_ => throw new Xunit.Sdk.XunitException("HTTP mag niet worden aangeroepen."));
        var adapter = Adapter(handler);

        var paging = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.ConditionalAccessInventoryScope,
                null,
                "https://attacker.invalid/v1.0/identity/conditionalAccess/policies",
                1),
            CancellationToken.None);
        var delta = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "delta",
                McopConstants.AccessReviewsInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Equal("inventory.cursorOriginInvalid", paging.Error?.Code);
        Assert.Equal("inventory.deltaUnsupported", delta.Error?.Code);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task TeamsCollector_UsesGroupAndTeamV1ContractsWithoutContent()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, """
                {
                  "value":[{
                    "id":"fictional-team-1",
                    "displayName":"Fictional Operations",
                    "mail":"fictional-operations@example.invalid",
                    "visibility":"Private",
                    "classification":"Internal",
                    "resourceProvisioningOptions":["Team"]
                  }]
                }
                """),
            _ => Json(HttpStatusCode.OK, """
                {
                  "id":"fictional-team-1",
                  "displayName":"Fictional Operations",
                  "visibility":"private",
                  "isArchived":false,
                  "webUrl":"https://teams.microsoft.com/l/team/fictional-team-1",
                  "memberSettings":{"allowCreateUpdateChannels":true},
                  "guestSettings":{"allowCreateUpdateChannels":false},
                  "messagingSettings":{"allowUserEditMessages":true},
                  "funSettings":{"allowGiphy":false},
                  "discoverySettings":{"showInTeamsSearchAndSuggestions":true}
                }
                """),
            _ => Json(HttpStatusCode.OK, """
                {
                  "id":"fictional-site-1",
                  "displayName":"Fictional Operations",
                  "name":"fictional-operations",
                  "webUrl":"https://fictional.sharepoint.com/sites/operations"
                }
                """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.TeamsInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        Assert.True(page.Completed);
        var team = Assert.Single(page.Items, item => item.ObjectType == "collaboration.team");
        var settings = Assert.Single(page.Items, item => item.ObjectType == "collaboration.teamPolicy");
        Assert.Equal(false, team.Properties["contentRetrieved"]);
        Assert.Equal("fictional-site-1", team.Properties["sharePointSiteId"]);
        Assert.Equal("perTeamSettings", settings.Properties["projectionType"]);
        Assert.Equal("unsupported", settings.Properties["tenantPolicyCoverage"]);
        Assert.Equal(
            ["Group.Read.All", "Team.ReadBasic.All", "Sites.Read.All"],
            Assert.Single(tokenProvider.RequestedScopes));
        Assert.All(handler.RequestUris, uri =>
        {
            Assert.Equal("graph.microsoft.com", uri.Host);
            Assert.StartsWith("/v1.0/", uri.AbsolutePath, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task ChannelsCollector_UsesAllMembersAndNeverInfersSharedMembership()
    {
        var handler = new QueueHandler(
            _ => Json(HttpStatusCode.OK, """
                {"value":[{"id":"fictional-team-1","displayName":"Fictional Team","resourceProvisioningOptions":["Team"]}]}
                """),
            _ => Json(HttpStatusCode.OK, """
                {"value":[{"id":"fictional-shared-channel","displayName":"Shared Delivery","membershipType":"shared","email":"shared@example.invalid"}]}
                """),
            _ => Json(HttpStatusCode.OK, """
                {"value":[{"id":"fictional-membership-1","displayName":"Fictional Partner","userId":"fictional-partner","roles":[],"tenantId":"fictional-partner-tenant"}]}
                """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.ChannelsInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var channel = Assert.Single(page.Items, item => item.ObjectType == "collaboration.channel");
        var member = Assert.Single(page.Items, item => item.ObjectType == "collaboration.channelMembership");
        Assert.Equal("shared", channel.Properties["membershipType"]?.ToString());
        Assert.Equal("channelEndpoint", member.Properties["membershipSource"]?.ToString());
        Assert.Equal("fictional-partner-tenant", member.Properties["tenantId"]?.ToString());
        Assert.EndsWith(
            "/v1.0/teams/fictional-team-1/channels/fictional-shared-channel/allMembers",
            handler.RequestUris[2].AbsolutePath,
            StringComparison.Ordinal);
        Assert.Equal(
            ["Group.Read.All", "Channel.ReadBasic.All", "ChannelMember.Read.All"],
            Assert.Single(tokenProvider.RequestedScopes));
    }

    [Fact]
    public async Task UsageReportRedirect_DropsBearerAndNormalizesOneDriveWithoutFileContent()
    {
        var handler = new QueueHandler(
            _ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Found);
                response.Headers.Location = new Uri("https://reports.office.com/download/preauthenticated-value");
                return response;
            },
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    Report Refresh Date,Site URL,Owner Display Name,Owner Principal Name,Is Deleted,Last Activity Date,File Count,Active File Count,Storage Used (Byte),Storage Allocated (Byte),Report Period
                    2026-07-18,https://example.invalid/personal/user,Fictional User,fictional.user@example.invalid,False,2026-07-17,42,7,1024,2048,7
                    """,
                    Encoding.UTF8,
                    "text/csv")
            });
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.OneDriveInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var account = Assert.Single(page.Items);
        Assert.Equal("collaboration.oneDriveAccount", account.ObjectType);
        Assert.Equal(false, account.Properties["contentRetrieved"]);
        Assert.Equal("Bearer", handler.AuthorizationSchemes[0]);
        Assert.Null(handler.AuthorizationSchemes[1]);
        Assert.DoesNotContain(
            "preauthenticated-value",
            System.Text.Json.JsonSerializer.Serialize(account),
            StringComparison.Ordinal);
        Assert.Equal(["Reports.Read.All"], Assert.Single(tokenProvider.RequestedScopes));
    }

    [Fact]
    public async Task UsageReportRedirectOutsideMicrosoftAllowlist_IsRejectedWithoutCredentialForwarding()
    {
        var handler = new QueueHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://attacker.invalid/report");
            return response;
        });
        var adapter = Adapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.SharePointInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Equal("report.redirectOriginInvalid", page.Error?.Code);
        Assert.Single(handler.RequestUris);
        Assert.Equal("Bearer", Assert.Single(handler.AuthorizationSchemes));
    }

    [Fact]
    public async Task UsageReportBodyThatDoesNotComplete_ReturnsBoundedRetryableTimeout()
    {
        var handler = new QueueHandler(
            _ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Found);
                response.Headers.Location = new Uri("https://reports.office.com/download/bounded-test");
                return response;
            },
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new HangingHttpContent()
            });
        var adapter = new GraphRestProviderAdapter(
            new SyntheticTokenProvider(),
            new SingleClientFactory(new HttpClient(handler)),
            TimeSpan.FromMilliseconds(50));

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.OneDriveInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Equal("report.downloadTimeout", page.Error?.Code);
        Assert.True(page.Error?.Retryable);
        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Null(handler.AuthorizationSchemes[1]);
    }

    [Fact]
    public async Task UsageReportDuplicateObjectRows_AreNormalizedBeforePersistence()
    {
        var handler = new QueueHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                Report Refresh Date,Site Id,Site URL,Site Name,Last Activity Date,File Count,Storage Used (Byte),Storage Allocated (Byte),Report Period
                2026-07-17,fictional-site-1,https://example.invalid/sites/fictional,Fictional Site,2026-07-16,10,1024,4096,7
                2026-07-18,fictional-site-1,https://example.invalid/sites/fictional,Fictional Site,2026-07-17,20,2048,4096,7
                """,
                Encoding.UTF8,
                "text/csv")
        });
        var adapter = Adapter(handler);

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.SharePointInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var site = Assert.Single(page.Items);
        Assert.Equal("fictional-site-1", site.ExternalId);
        Assert.Equal(20L, site.Properties["fileCount"]);
    }

    [Theory]
    [InlineData("devices-managed", "device.managed", "DeviceManagementManagedDevices.Read.All", "/v1.0/deviceManagement/managedDevices")]
    [InlineData("devices-directory", "device.directory", "Device.Read.All", "/v1.0/devices")]
    [InlineData("devices-autopilot", "device.autopilotIdentity", "DeviceManagementServiceConfig.Read.All", "/v1.0/deviceManagement/windowsAutopilotDeviceIdentities")]
    [InlineData("devices-compliance", "device.compliancePolicy", "DeviceManagementConfiguration.Read.All", "/v1.0/deviceManagement/deviceCompliancePolicies")]
    [InlineData("devices-configurations", "device.configurationProfile", "DeviceManagementConfiguration.Read.All", "/v1.0/deviceManagement/deviceConfigurations")]
    [InlineData("devices-applications", "device.application", "DeviceManagementApps.Read.All", "/v1.0/deviceAppManagement/mobileApps")]
    public async Task DeviceInventory_UsesExactStableContractAndNormalizedType(
        string scope,
        string objectType,
        string permission,
        string expectedPath)
    {
        var payload = scope switch
        {
            "devices-managed" => """
                {"value":[{"id":"fictional-managed-1","deviceName":"DEVICE-01","managementState":"managed","lastSyncDateTime":"2026-07-17T12:00:00Z","operatingSystem":"Windows","osVersion":"11","complianceState":"compliant","serialNumber":"FICTIONAL-SERIAL","isEncrypted":true}]}
                """,
            "devices-directory" => """
                {"value":[{"id":"fictional-directory-1","deviceId":"fictional-device-id","displayName":"DEVICE-01","accountEnabled":true,"operatingSystem":"Windows","isCompliant":true,"isManaged":true}]}
                """,
            "devices-autopilot" => """
                {"value":[{"id":"fictional-autopilot-1","displayName":"DEVICE-01","serialNumber":"FICTIONAL-SERIAL","groupTag":"Corporate","enrollmentState":"enrolled","managedDeviceId":"fictional-managed-1"}]}
                """,
            "devices-compliance" => """
                {"value":[{"id":"fictional-compliance-1","displayName":"Baseline compliance","description":"Fictional","lastModifiedDateTime":"2026-07-17T12:00:00Z","version":2}]}
                """,
            "devices-configurations" => """
                {"value":[{"id":"fictional-configuration-1","displayName":"Security baseline","description":"Fictional","lastModifiedDateTime":"2026-07-17T12:00:00Z","version":3}]}
                """,
            _ => """
                {"value":[{"id":"fictional-app-1","displayName":"Support App","publisher":"Fictional Publisher","publishingState":"published","lastModifiedDateTime":"2026-07-17T12:00:00Z"}]}
                """
        };
        var handler = new QueueHandler(_ => Json(HttpStatusCode.OK, payload));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("full", scope, null, null, 1),
            CancellationToken.None);

        Assert.Null(page.Error);
        Assert.True(page.Completed);
        var item = Assert.Single(page.Items);
        Assert.Equal(objectType, item.ObjectType);
        Assert.Equal(permission, Assert.Single(Assert.Single(tokenProvider.RequestedScopes)));
        Assert.Equal(expectedPath, Assert.Single(handler.RequestUris).AbsolutePath);
        var serialized = System.Text.Json.JsonSerializer.Serialize(item);
        Assert.DoesNotContain("\"recoveryKeyValue\":", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"hardwareIdentifier\":", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"productKey\":", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"largeIcon\":", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeviceDeltaAndForeignContinuation_AreRejectedBeforeNetwork()
    {
        var handler = new QueueHandler(_ => throw new Xunit.Sdk.XunitException("HTTP mag niet worden aangeroepen."));
        var adapter = Adapter(handler);

        var delta = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("delta", McopConstants.ManagedDevicesInventoryScope, null, null, 1),
            CancellationToken.None);
        var foreign = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("full", McopConstants.ManagedDevicesInventoryScope, null, "https://attacker.invalid/v1.0/deviceManagement/managedDevices", 1),
            CancellationToken.None);

        Assert.Equal("inventory.deltaUnsupported", delta.Error?.Code);
        Assert.Equal("inventory.cursorOriginInvalid", foreign.Error?.Code);
        Assert.Empty(handler.RequestUris);
    }

    [Theory]
    [InlineData("ACT-DEVICE-001", "syncDevice")]
    [InlineData("ACT-DEVICE-002", "rebootNow")]
    public async Task DeviceRemoteAction_UsesTypedV1EndpointAndRemainsPendingExternal(
        string actionCode,
        string actionPath)
    {
        var accepted = new HttpResponseMessage(HttpStatusCode.NoContent);
        accepted.Headers.Add("request-id", $"fictional-{actionPath}-request");
        var handler = new QueueHandler(
            request =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Null(request.Content);
                return accepted;
            },
            _ => Json(HttpStatusCode.OK, """
                {"id":"fictional-managed-1","deviceName":"DEVICE-01","managementState":"managed","lastSyncDateTime":"2026-07-17T12:00:00Z","operatingSystem":"Windows","osVersion":"11","complianceState":"compliant","serialNumber":"FICTIONAL-SERIAL","isEncrypted":true}
                """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var result = await adapter.ExecuteIdentityActionAsync(
            Context(),
            new ProviderIdentityActionRequest(
                actionCode,
                "fictional-managed-1",
                "device.managed",
                new Dictionary<string, object?> { ["reason"] = "Fictional approved request" },
                1,
                "fictional-idempotency-key"),
            CancellationToken.None);

        Assert.Equal("accepted", result.Status);
        Assert.Equal("pendingExternal", result.ValidationState);
        Assert.Equal($"fictional-{actionPath}-request", Assert.Single(result.ProviderRequestIds));
        Assert.Equal(
            $"/v1.0/deviceManagement/managedDevices/fictional-managed-1/{actionPath}",
            handler.RequestUris[0].AbsolutePath);
        Assert.Equal(
            ["DeviceManagementManagedDevices.PrivilegedOperations.All"],
            tokenProvider.RequestedScopes[0]);
        Assert.Equal(
            ["DeviceManagementManagedDevices.Read.All"],
            tokenProvider.RequestedScopes[1]);
    }

    [Fact]
    public async Task SecurityOperationsMetadata_UsesExactPermissionsAndExcludesSensitiveContent()
    {
        var handler = new QueueHandler(_ => Json(HttpStatusCode.OK, """
            {
              "value":[{
                "id":"fictional-defender-incident-1",
                "displayName":"Fictional suspicious token activity",
                "status":"active",
                "severity":"high",
                "classification":"unknown",
                "determination":"unknown",
                "createdDateTime":"2026-07-18T04:00:00Z",
                "lastUpdateDateTime":"2026-07-18T05:00:00Z",
                "assignedTo":"operator@example.invalid",
                "incidentWebUrl":"https://security.microsoft.com/incidents/1",
                "comments":[{"comment":"MUST NOT MAP"}],
                "alerts":[{"description":"MUST NOT MAP"}]
              }]
            }
            """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.DefenderIncidentsInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        var incident = Assert.Single(page.Items);
        Assert.Equal("security.defenderIncident", incident.ObjectType);
        Assert.Equal("high", incident.Risk);
        Assert.Equal(["SecurityIncident.Read.All"], Assert.Single(tokenProvider.RequestedScopes));
        var serialized = System.Text.Json.JsonSerializer.Serialize(incident.Properties);
        Assert.DoesNotContain("assignedTo", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("incidentWebUrl", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("comments", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MUST NOT MAP", serialized, StringComparison.Ordinal);
        Assert.Equal(
            "/v1.0/security/incidents",
            handler.RequestUris[0].AbsolutePath);
    }

    [Fact]
    public async Task M365ServiceHealth_MapsOverviewAndIssueWithoutVendorPosts()
    {
        var handler = new QueueHandler(_ => Json(HttpStatusCode.OK, """
            {
              "value":[{
                "id":"Microsoft 365 suite",
                "service":"Microsoft 365 suite",
                "status":"serviceDegradation",
                "issues":[{
                  "id":"MO999999",
                  "title":"Fictional service degradation",
                  "status":"serviceDegradation",
                  "classification":"Incident",
                  "service":"Microsoft 365 suite",
                  "feature":"Authentication",
                  "isResolved":false,
                  "startDateTime":"2026-07-18T04:00:00Z",
                  "lastModifiedDateTime":"2026-07-18T05:00:00Z",
                  "posts":[{"description":"MUST NOT MAP"}]
                }]
              }]
            }
            """));
        var tokenProvider = new SyntheticTokenProvider();
        var adapter = new GraphRestProviderAdapter(
            tokenProvider,
            new SingleClientFactory(new HttpClient(handler)));

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest(
                "full",
                McopConstants.M365ServiceHealthInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(page.Error);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal(["ServiceHealth.Read.All"], Assert.Single(tokenProvider.RequestedScopes));
        Assert.All(page.Items, item =>
        {
            Assert.Equal("service.m365Health", item.ObjectType);
            Assert.Equal("notCollected", item.Coverage!["vendorPosts"]);
            Assert.DoesNotContain(
                "MUST NOT MAP",
                System.Text.Json.JsonSerializer.Serialize(item.Properties),
                StringComparison.Ordinal);
        });
        Assert.Equal(
            "/v1.0/admin/serviceAnnouncement/healthOverviews",
            handler.RequestUris[0].AbsolutePath);
        Assert.Contains(
            "$expand=issues",
            Uri.UnescapeDataString(handler.RequestUris[0].Query),
            StringComparison.Ordinal);
    }

    private static GraphRestProviderAdapter Adapter(QueueHandler handler) =>
        new(new SyntheticTokenProvider(), new SingleClientFactory(new HttpClient(handler)));

    private static ProviderAdapterContext Context()
    {
        var connection = new ProviderConnection
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            ProviderCode = "graph",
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
                AccountSubject = "synthetic-account",
                ResourceAudience = McopConstants.GraphAudience,
                GrantedScopesJson = "[\"User.Read.All\"]",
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

    /// <summary>
    /// Bouwt een Graph <c>$batch</c>-antwoord. De relatieverrijking stuurt per
    /// inventorypagina één batchrequest; de subresponses staan in aanvraagvolgorde
    /// en dragen hun eigen status en body.
    /// </summary>
    private static HttpResponseMessage Batch(params (int Status, string? Body)[] responses) =>
        Json(
            HttpStatusCode.OK,
            $$"""
            {"responses":[{{string.Join(
                ",",
                responses.Select((item, index) =>
                    $$"""{"id":"{{index}}","status":{{item.Status}}{{(item.Body is null
                        ? string.Empty
                        : $",\"body\":{item.Body}")}}}"""))}}]}
            """);

    private static HttpResponseMessage Throttled()
    {
        var response = Json(HttpStatusCode.TooManyRequests, """{"error":{"code":"TooManyRequests"}}""");
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1));
        return response;
    }

    private sealed class SyntheticTokenProvider : IGraphTokenProvider
    {
        public List<IReadOnlyList<string>> RequestedScopes { get; } = [];

        public Task<string> AcquireAccessTokenAsync(
            ProviderAdapterContext context,
            IReadOnlyList<string> scopes,
            CancellationToken cancellationToken)
        {
            RequestedScopes.Add(scopes.ToArray());
            return Task.FromResult("synthetic-token-for-contract-test");
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class HangingHttpContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context) =>
            throw new NotSupportedException();

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new HangingReadStream());

        protected override Task<Stream> CreateContentReadStreamAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new HangingReadStream());

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        private sealed class HangingReadStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) =>
                throw new NotSupportedException();

            public override async Task<int> ReadAsync(
                byte[] buffer,
                int offset,
                int count,
                CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }

            public override async ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }

            public override long Seek(long offset, SeekOrigin origin) =>
                throw new NotSupportedException();

            public override void SetLength(long value) =>
                throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) =>
                throw new NotSupportedException();
        }
    }

    private sealed class QueueHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> remaining = new(responses);

        public List<Uri> RequestUris { get; } = [];
        public List<HttpMethod> Methods { get; } = [];
        public List<string> RequestBodies { get; } = [];
        public List<string?> AuthorizationSchemes { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = request.RequestUri ?? throw new Xunit.Sdk.XunitException("Request URI ontbreekt.");
            if (uri.Host.Equals("graph.microsoft.com", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            }
            else
            {
                Assert.Null(request.Headers.Authorization);
            }
            RequestUris.Add(uri);
            AuthorizationSchemes.Add(request.Headers.Authorization?.Scheme);
            Methods.Add(request.Method);
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
            if (!remaining.TryDequeue(out var response))
            {
                throw new Xunit.Sdk.XunitException("De adapter overschreed de verwachte retrybound.");
            }

            return Task.FromResult(response(request));
        }
    }
}
