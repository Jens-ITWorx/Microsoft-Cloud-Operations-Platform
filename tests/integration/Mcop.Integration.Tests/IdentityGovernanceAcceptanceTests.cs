using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class IdentityGovernanceAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task FullReadFirstSlice_PersistsEverySectionAndNeverPersistsSecretMaterial()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);

        var started = await StartAsync(client, csrf, []);
        Assert.Equal(10, started.Runs.Select(item => item.Id).Distinct().Count());
        var snapshot = await WaitForAsync(
            client,
            value => value.Sections.Count == 9
                && value.Sections.All(section => section.Items.Count > 0)
                && value.Sections.SelectMany(section => section.Runs)
                    .All(run => run.Status is not ("queued" or "running" or "cancelRequested")));

        Assert.Equal("connected", snapshot.ProviderStatus);
        Assert.All(snapshot.Sections, section => Assert.Equal("available", section.Availability));
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "authentication").Items,
            item => item.Risk == "high" && item.IsPrivileged);
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "conditionalAccess").Items,
            item => item.DisplayName.Contains("phishing-resistant", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "credentials").Items,
            item => item.Properties.GetValueOrDefault("lifecycleState")?.ToString() == "expiring");
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "consents").Items,
            item => item.Properties.ContainsKey("scopes"));

        var serialized = JsonSerializer.Serialize(snapshot, JsonOptions);
        Assert.DoesNotContain("secretText", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("accessToken", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", serialized, StringComparison.OrdinalIgnoreCase);

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var persisted = await database.ManagedObjects
            .Where(item => item.TenantId == McopConstants.MockTenantId
                && item.ObjectType.StartsWith("identity."))
            .ToListAsync();
        var governanceTypes = snapshot.Sections
            .SelectMany(section => section.Items)
            .Select(item => item.ObjectType)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.All(governanceTypes, type => Assert.Contains(persisted, item => item.ObjectType == type));
        Assert.All(
            await database.AuditEvents
                .Where(item => item.EventType == "IdentityGovernanceInventoryStarted")
                .ToListAsync(),
            audit =>
            {
                Assert.DoesNotContain("accessToken", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("refreshToken", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("secretText", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
            });
    }

    [Fact]
    public async Task ProviderOutage_PreservesCachedReadsAndOtherProviderState()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        _ = await StartAsync(client, csrf, ["roles", "applications"]);
        _ = await WaitForAsync(
            client,
            value => value.Sections
                .Where(section => section.Code is "roles" or "applications")
                .All(section => section.Items.Count > 0
                    && section.Runs.All(run => run.Status == "succeeded")));

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var graph = await database.ProviderConnections.SingleAsync(item =>
                item.TenantId == McopConstants.MockTenantId
                && item.ProviderCode == McopConstants.GraphProviderCode);
            graph.Status = "unavailable";
            graph.UpdatedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
            var refresh = scope.ServiceProvider.GetRequiredService<ICapabilityRefreshService>();
            await refresh.RefreshAsync(
                McopConstants.MockTenantId,
                McopConstants.MockActorId,
                [McopConstants.CloudAdministratorRole],
                "read-only",
                CancellationToken.None);
        }

        var cached = await client.GetFromJsonAsync<IdentityGovernanceSnapshotDto>(
            "/api/v1/security/governance",
            JsonOptions);
        Assert.Equal("unavailable", cached!.ProviderStatus);
        Assert.Equal(
            "readOnly",
            cached.Sections.Single(item => item.Code == "roles").Availability);
        Assert.NotEmpty(cached.Sections.Single(item => item.Code == "roles").Items);

        var providers = await client.GetFromJsonAsync<ProviderHealthDto[]>("/api/v1/providers", JsonOptions);
        var providerItems = Assert.IsType<ProviderHealthDto[]>(providers);
        Assert.Equal("connected", providerItems.Single(item => item.Provider == McopConstants.MockProviderCode).Status);
        Assert.Equal("notConfigured", providerItems.Single(item => item.Provider == McopConstants.ExchangeProviderCode).Status);
    }

    [Fact]
    public async Task PartialPageFailure_KeepsValidObjectsAndRecordsRetryableRunHistory()
    {
        using var factory = new McopWebApplicationFactory("partial-sync");
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        _ = await StartAsync(client, csrf, ["authentication"]);
        var snapshot = await WaitForAsync(
            client,
            value => value.Sections.Single(item => item.Code == "authentication")
                .Runs.Any(run => run.Status == "partiallySucceeded"));
        var section = snapshot.Sections.Single(item => item.Code == "authentication");
        var partial = section.Runs.First(item => item.Status == "partiallySucceeded");
        Assert.Single(section.Items);
        Assert.Contains(partial.Errors, error => error.Code == "partialPageFailure");

        using var retry = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/sync-runs/{partial.Id:D}/retry");
        retry.Headers.Add("X-CSRF-Token", csrf);
        using var retryResponse = await client.SendAsync(retry);
        Assert.Equal(HttpStatusCode.Accepted, retryResponse.StatusCode);
        var reference = await retryResponse.Content.ReadFromJsonAsync<OperationReferenceDto>(JsonOptions);
        var retried = await WaitForAsync(
            client,
            value => value.Sections.Single(item => item.Code == "authentication")
                .Runs.Any(run => run.Id == reference!.Id && run.Status == "partiallySucceeded"));
        Assert.Contains(
            retried.Sections.Single(item => item.Code == "authentication").Runs,
            run => run.Id == reference!.Id);
    }

    [Fact]
    public async Task TenantIsolationAndAuditorReadOnly_AreEnforcedServerSide()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        _ = await SessionAsync(client);
        var otherTenantId = Guid.NewGuid();
        var auditorId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            database.Tenants.Add(new Tenant
            {
                Id = otherTenantId,
                ExternalTenantId = "other-tenant.example",
                DisplayName = "Other Tenant",
                PrimaryDomain = "other.example",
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
                ProviderCode = McopConstants.GraphProviderCode,
                ExternalId = "cross-tenant-role",
                ObjectType = "identity.directoryRole",
                DisplayName = "MUST NOT LEAK",
                Status = "active",
                SourceOfAuthority = "cloud",
                AccountEnabled = true,
                IsPrivileged = true,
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
                DisplayName = "Fictional Auditor",
                Email = "auditor@northwind.example",
                DirectoryExternalId = "mock-auditor",
                RolesJson = JsonSerializer.Serialize(new[] { McopConstants.AuditorRole }, JsonOptions)
            });
            database.TenantAccessGrants.Add(TenantGrantTestData.Create(
                auditorId,
                ["identity"],
                ["read"]));
            await database.SaveChangesAsync();

            var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
            var service = scope.ServiceProvider.GetRequiredService<IdentityGovernanceService>();
            using (actorScope.Push(new ActorContext(
                       auditorId,
                       "mock-auditor",
                       "Fictional Auditor",
                       "auditor@northwind.example",
                       [McopConstants.AuditorRole])))
            {
                var readable = await service.GetSnapshotAsync(CancellationToken.None);
                Assert.DoesNotContain(
                    readable.Sections.SelectMany(section => section.Items),
                    item => item.DisplayName == "MUST NOT LEAK");
                var forbidden = await Assert.ThrowsAsync<McopProblemException>(() =>
                    service.StartSyncAsync(
                        new IdentityGovernanceSyncRequestDto(["roles"]),
                        "auditor-must-remain-read-only",
                        CancellationToken.None));
                Assert.Equal("authorization.readOnlyRole", forbidden.Code);
            }
        }
    }

    [Fact]
    public async Task MissingPermission_ExplainsEveryBlockedCollectorWithoutFallbackIdentity()
    {
        using var factory = new McopWebApplicationFactory("missing-permission");
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        var snapshot = await client.GetFromJsonAsync<IdentityGovernanceSnapshotDto>(
            "/api/v1/security/governance",
            JsonOptions);
        Assert.All(snapshot!.Sections, section =>
        {
            Assert.Equal("unavailable", section.Availability);
            Assert.Equal("missingPermission", section.ReasonCode);
        });

        _ = await StartAsync(client, csrf, ["conditionalAccess"]);
        var failed = await WaitForAsync(
            client,
            value => value.Sections.Single(item => item.Code == "conditionalAccess")
                .Runs.Any(run => run.Status == "failed"));
        var run = failed.Sections.Single(item => item.Code == "conditionalAccess")
            .Runs.First(item => item.Status == "failed");
        Assert.Contains(run.Errors, error =>
            error.Code == "missingPermission"
            && error.SafeMessage.Contains("Policy.Read.All", StringComparison.Ordinal));
    }

    private static async Task<string> SessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task<IdentityGovernanceSyncBatchDto> StartAsync(
        HttpClient client,
        string csrf,
        IReadOnlyList<string> sections)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/security/governance/sync")
        {
            Content = JsonContent.Create(new { sections })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<IdentityGovernanceSyncBatchDto>(JsonOptions))!;
    }

    private static async Task<IdentityGovernanceSnapshotDto> WaitForAsync(
        HttpClient client,
        Func<IdentityGovernanceSnapshotDto, bool> completed)
    {
        IdentityGovernanceSnapshotDto? latest = null;
        for (var attempt = 0; attempt < 240; attempt++)
        {
            latest = await client.GetFromJsonAsync<IdentityGovernanceSnapshotDto>(
                "/api/v1/security/governance",
                JsonOptions);
            if (latest is not null && completed(latest))
            {
                return latest;
            }
            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"Governance inventory werd niet terminal. Laatste status: {JsonSerializer.Serialize(latest, JsonOptions)}");
    }
}
