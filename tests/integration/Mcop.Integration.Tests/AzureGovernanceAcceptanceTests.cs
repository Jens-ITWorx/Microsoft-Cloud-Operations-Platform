using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class AzureGovernanceAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task FullSlice_PersistsTenReadFirstSectionsWithoutSecretsOrWriteAuthorization()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await ConnectAzureAsync(client, csrf);

        var started = await StartAsync(client, csrf, []);
        Assert.Equal(10, started.Runs.Select(item => item.Id).Distinct().Count());
        var snapshot = await WaitForAsync(
            client,
            value => value.Sections.Count == 10
                && value.Sections.All(section => section.Items.Count > 0)
                && value.Sections.SelectMany(section => section.Runs)
                    .All(run => run.Status is not ("queued" or "running" or "cancelRequested")));

        Assert.Equal("connected", snapshot.Provider.Status);
        Assert.All(snapshot.Sections, section => Assert.Equal("available", section.Availability));
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "rbac").Items,
            item => item.ObjectType == "azure.roleAssignment"
                && item.Properties.GetValueOrDefault("roleDefinitionName")?.ToString() == "Owner"
                && item.IsPrivileged);
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "network").Items,
            item => item.Status == "public" && item.Risk == "high");
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "backup").Items,
            item => item.Status == "unprotected" && item.Health == "attention");
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "cost").Items,
            item => item.Status == "unallocated");
        Assert.All(
            snapshot.Sections.Single(item => item.Code == "optimization").Items,
            item =>
            {
                Assert.Equal("evidenceOnly", item.Properties["authorizationState"]?.ToString());
                Assert.Equal("False", item.Properties["automaticExecutionAllowed"]?.ToString());
            });

        var serialized = JsonSerializer.Serialize(snapshot, JsonOptions);
        Assert.DoesNotContain("accessToken", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("clientSecret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("contactEmails", serialized, StringComparison.OrdinalIgnoreCase);

        using var serviceScope = factory.Services.CreateScope();
        var database = serviceScope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.Equal(
            10,
            await database.ManagedObjects.AsNoTracking()
                .Where(item => item.TenantId == McopConstants.MockTenantId
                    && item.ProviderCode == McopConstants.AzureProviderCode
                    && item.ObjectType.StartsWith("azure.")
                    && item.ObjectType != "azure.subscription"
                    && item.ObjectType != "azure.resourceGroup"
                    && item.ObjectType != "azure.resource"
                    && item.ObjectType != "azure.virtualMachine")
                .Select(item => item.ObjectType)
                .Distinct()
                .CountAsync());
        var audits = await database.AuditEvents.AsNoTracking()
            .Where(item => item.EventType == "AzureGovernanceInventoryStarted")
            .ToListAsync();
        Assert.Equal(10, audits.Count);
        Assert.All(audits, audit =>
        {
            Assert.DoesNotContain("token", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task PartialFailureAndProviderOutage_PreserveSectionLocalCachedReads()
    {
        using var partialFactory = new McopWebApplicationFactory("azure-partial-sync");
        using var partialClient = Client(partialFactory);
        var partialCsrf = await SessionAsync(partialClient);
        await ConnectAzureAsync(partialClient, partialCsrf);
        _ = await StartAsync(partialClient, partialCsrf, ["rbac"]);
        var partial = await WaitForAsync(
            partialClient,
            value => value.Sections.Single(item => item.Code == "rbac").Runs
                .Any(run => run.Status == "partiallySucceeded"));
        var rbac = partial.Sections.Single(item => item.Code == "rbac");
        Assert.Single(rbac.Items);
        Assert.Contains(
            rbac.Runs.SelectMany(run => run.Errors),
            error => error.Code == "partialPageFailure");

        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await ConnectAzureAsync(client, csrf);
        _ = await StartAsync(client, csrf, ["budgets", "cost"]);
        _ = await WaitForAsync(
            client,
            value => value.Sections.Where(item => item.Code is "budgets" or "cost")
                .All(section => section.Items.Count > 0
                    && section.Runs.All(run => run.Status == "succeeded")));
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var provider = await database.ProviderConnections.SingleAsync(item =>
                item.TenantId == McopConstants.MockTenantId
                && item.ProviderCode == McopConstants.AzureProviderCode);
            provider.Status = "unavailable";
            provider.UpdatedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<ICapabilityRefreshService>()
                .RefreshAsync(
                    McopConstants.MockTenantId,
                    McopConstants.MockActorId,
                    [McopConstants.CloudAdministratorRole],
                    "read-only",
                    CancellationToken.None);
        }

        var cached = await client.GetFromJsonAsync<AzureGovernanceSnapshotDto>(
            "/api/v1/azure/governance",
            JsonOptions);
        Assert.NotNull(cached);
        Assert.Equal("unavailable", cached.Provider.Status);
        Assert.All(
            cached.Sections.Where(item => item.Code is "budgets" or "cost"),
            section =>
            {
                Assert.Equal("readOnly", section.Availability);
                Assert.NotEmpty(section.Items);
            });
    }

    [Fact]
    public async Task TenantIsolationAndAuditorSyncBoundary_AreEnforcedServerSide()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        _ = await SessionAsync(client);
        var otherTenantId = Guid.NewGuid();
        var auditorId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        database.Tenants.Add(new Tenant
        {
            Id = otherTenantId,
            ExternalTenantId = "other-azure-tenant.example",
            DisplayName = "Other Azure Tenant",
            PrimaryDomain = "other-azure.example",
            Environment = "test",
            Mode = "read-only",
            Cloud = "public",
            CreatedAt = DateTimeOffset.UtcNow,
            ConcurrencyVersion = 1
        });
        database.ManagedObjects.Add(new ManagedObject
        {
            Id = Guid.NewGuid(),
            TenantId = otherTenantId,
            ProviderCode = McopConstants.AzureProviderCode,
            ExternalId = "cross-tenant-budget",
            ObjectType = "azure.budget",
            DisplayName = "MUST NOT LEAK",
            Status = "active",
            SourceOfAuthority = "azureCostManagement",
            AccountEnabled = true,
            PropertiesJson = "{}",
            ProviderVersion = 1,
            InventoryVersion = 1,
            CollectedAt = DateTimeOffset.UtcNow,
            FreshUntil = DateTimeOffset.UtcNow.AddMinutes(30)
        });
        database.PlatformUsers.Add(new PlatformUser
        {
            Id = auditorId,
            TenantId = McopConstants.MockTenantId,
            DisplayName = "Fictional Azure Auditor",
            Email = "azure-auditor@northwind.example",
            DirectoryExternalId = "mock-azure-auditor",
            RolesJson = JsonSerializer.Serialize(new[] { McopConstants.AuditorRole }, JsonOptions)
        });
        database.TenantAccessGrants.Add(TenantGrantTestData.Create(
            auditorId,
            ["azure"],
            ["read"]));
        await database.SaveChangesAsync();

        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<AzureGovernanceService>();
        using (actorScope.Push(new ActorContext(
                   auditorId,
                   "mock-azure-auditor",
                   "Fictional Azure Auditor",
                   "azure-auditor@northwind.example",
                   [McopConstants.AuditorRole])))
        {
            var readable = await service.GetSnapshotAsync(CancellationToken.None);
            Assert.DoesNotContain(
                readable.Sections.SelectMany(section => section.Items),
                item => item.DisplayName == "MUST NOT LEAK");
            var forbidden = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.StartSyncAsync(
                    new AzureGovernanceSyncRequestDto(["budgets"]),
                    "auditor-must-remain-read-only",
                    CancellationToken.None));
            Assert.Equal("authorization.readOnlyRole", forbidden.Code);
        }
    }

    [Fact]
    public async Task MissingGovernancePermission_IsExplainedAndFailsOnlyRequestedCollector()
    {
        using var factory = new McopWebApplicationFactory("azure-missing-permission");
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await ConnectAzureAsync(client, csrf);

        var before = await client.GetFromJsonAsync<AzureGovernanceSnapshotDto>(
            "/api/v1/azure/governance",
            JsonOptions);
        Assert.NotNull(before);
        var rbac = before.Sections.Single(item => item.Code == "rbac");
        Assert.Equal("unavailable", rbac.Availability);
        Assert.Equal("missingPermission", rbac.ReasonCode);
        Assert.Contains("roleAssignments/read", rbac.Explanation, StringComparison.Ordinal);

        _ = await StartAsync(client, csrf, ["rbac"]);
        var after = await WaitForAsync(
            client,
            value => value.Sections.Single(item => item.Code == "rbac").Runs
                .Any(run => run.Status == "failed"));
        Assert.Contains(
            after.Sections.Single(item => item.Code == "rbac").Runs.SelectMany(run => run.Errors),
            error => error.Code == "missingPermission");
        Assert.Empty(after.Sections.Single(item => item.Code == "policy").Runs);
    }

    private static async Task<string> SessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task ConnectAzureAsync(HttpClient client, string csrf)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/providers/azure/connect")
        {
            Content = JsonContent.Create(new
            {
                authMode = "delegated",
                requestedCapabilityGroups = new[] { "resource-read", "vm-operate" },
                returnUrl = "/settings/providers"
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        var flow = await response.Content.ReadFromJsonAsync<AuthFlowReferenceDto>(JsonOptions);
        using var callback = await client.GetAsync(new Uri(flow!.AuthorizationUrl).PathAndQuery);
        Assert.Equal(System.Net.HttpStatusCode.Redirect, callback.StatusCode);
    }

    private static HttpClient Client(McopWebApplicationFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

    private static async Task<IdentityGovernanceSyncBatchDto> StartAsync(
        HttpClient client,
        string csrf,
        IReadOnlyList<string> sections)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/azure/governance/sync")
        {
            Content = JsonContent.Create(new { sections })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<IdentityGovernanceSyncBatchDto>(
            JsonOptions))!;
    }

    private static async Task<AzureGovernanceSnapshotDto> WaitForAsync(
        HttpClient client,
        Func<AzureGovernanceSnapshotDto, bool> completed)
    {
        AzureGovernanceSnapshotDto? latest = null;
        for (var attempt = 0; attempt < 240; attempt++)
        {
            latest = await client.GetFromJsonAsync<AzureGovernanceSnapshotDto>(
                "/api/v1/azure/governance",
                JsonOptions);
            if (latest is not null && completed(latest))
            {
                return latest;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"Azure governance inventory werd niet terminal. Laatste status: {JsonSerializer.Serialize(latest, JsonOptions)}");
    }
}
