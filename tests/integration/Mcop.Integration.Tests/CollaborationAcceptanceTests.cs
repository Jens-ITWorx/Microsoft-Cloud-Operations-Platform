using System.Net;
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

public sealed class CollaborationAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task FullReadFirstSlice_PersistsEveryProviderSectionWithoutContentOrSecrets()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await ConnectExchangeAsync(client, csrf);

        var started = await StartAsync(client, csrf, []);
        Assert.Equal(6, started.Runs.Select(item => item.Id).Distinct().Count());
        Assert.Empty(started.BlockedScopes);
        var snapshot = await WaitForAsync(
            client,
            value => value.Sections.Count == 10
                && value.Sections.All(section => section.Items.Count > 0)
                && value.Sections.SelectMany(section => section.Runs)
                    .All(run => run.Status is not ("queued" or "running" or "cancelRequested")));

        Assert.All(snapshot.Providers, provider => Assert.Equal("connected", provider.Status));
        Assert.All(snapshot.Sections, section => Assert.Equal("available", section.Availability));
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "teams").Items,
            item => item.ObjectType == "collaboration.team"
                && item.Properties.GetValueOrDefault("groupId") is not null
                && item.Properties.GetValueOrDefault("sharePointSiteId") is not null
                && item.Properties.GetValueOrDefault("sharePointSiteUrl") is not null
                && item.Properties.GetValueOrDefault("sharePointLinkCoverage")?.ToString() == "complete");
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "channels").Items,
            item => item.ObjectType == "collaboration.channelMembership"
                && item.Properties.GetValueOrDefault("membershipSource")?.ToString() == "channelEndpoint"
                && item.Properties.GetValueOrDefault("crossTenant") is not null);
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "policies").Items,
            item => item.Properties.GetValueOrDefault("tenantPolicyCoverage")?.ToString() == "unsupported");
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "dnsHealth").Items,
            item => item.Risk == "high"
                && item.Properties.GetValueOrDefault("coverage")?.ToString() == "complete");
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "certificateHealth").Items,
            item => item.Properties.GetValueOrDefault("daysRemaining")?.ToString() == "8");

        var serialized = JsonSerializer.Serialize(snapshot, JsonOptions);
        Assert.DoesNotContain("accessToken", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"messageBody\":", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"fileContent\":", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"privateKeyPem\":", serialized, StringComparison.OrdinalIgnoreCase);

        using var serviceScope = factory.Services.CreateScope();
        var database = serviceScope.ServiceProvider.GetRequiredService<McopDbContext>();
        var persistedTypes = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == McopConstants.MockTenantId
                && (item.ObjectType.StartsWith("collaboration.")
                    || item.ObjectType.StartsWith("exchange.accepted")
                    || item.ObjectType.StartsWith("exchange.transport")
                    || item.ObjectType.StartsWith("exchange.inbound")
                    || item.ObjectType.StartsWith("exchange.outbound")
                    || item.ObjectType.StartsWith("exchange.dkim")
                    || item.ObjectType.StartsWith("exchange.emailAuthentication")))
            .Select(item => item.ObjectType)
            .Distinct()
            .ToListAsync();
        Assert.Equal(14, persistedTypes.Count);
        var audits = await database.AuditEvents.AsNoTracking()
            .Where(item => item.EventType == "CollaborationInventoryStarted")
            .ToListAsync();
        Assert.Equal(6, audits.Count);
        Assert.All(audits, audit =>
        {
            Assert.DoesNotContain("token", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task UnconfiguredExchange_BlocksOnlyItsScopesWhileGraphCompletes()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);

        var started = await StartAsync(client, csrf, []);
        Assert.Equal(4, started.Runs.Select(item => item.Id).Distinct().Count());
        Assert.Equal(2, started.BlockedScopes.Count);
        Assert.All(started.BlockedScopes, item =>
        {
            Assert.Equal(McopConstants.ExchangeProviderCode, item.ProviderCode);
            Assert.Equal("providerNotReady", item.ReasonCode);
        });
        var snapshot = await WaitForAsync(
            client,
            value => value.Sections
                .Where(section => section.ProviderCode == McopConstants.GraphProviderCode)
                .All(section => section.Items.Count > 0
                    && section.Runs.All(run => run.Status == "succeeded")));
        Assert.All(
            snapshot.Sections.Where(item => item.ProviderCode == McopConstants.GraphProviderCode),
            section => Assert.Equal("available", section.Availability));
        Assert.All(
            snapshot.Sections.Where(item => item.ProviderCode == McopConstants.ExchangeProviderCode),
            section => Assert.Equal("unavailable", section.Availability));
    }

    [Fact]
    public async Task GraphOutage_PreservesCachedGraphReadsAndIndependentExchangeAvailability()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await ConnectExchangeAsync(client, csrf);
        _ = await StartAsync(client, csrf, ["teams", "mailflow"]);
        _ = await WaitForAsync(
            client,
            value => value.Sections
                .Where(section => section.Code is "teams" or "mailflow")
                .All(section => section.Items.Count > 0
                    && section.Runs.All(run => run.Status == "succeeded")));

        using (var serviceScope = factory.Services.CreateScope())
        {
            var database = serviceScope.ServiceProvider.GetRequiredService<McopDbContext>();
            var graph = await database.ProviderConnections.SingleAsync(item =>
                item.TenantId == McopConstants.MockTenantId
                && item.ProviderCode == McopConstants.GraphProviderCode);
            graph.Status = "unavailable";
            graph.UpdatedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
            var refresh = serviceScope.ServiceProvider.GetRequiredService<ICapabilityRefreshService>();
            await refresh.RefreshAsync(
                McopConstants.MockTenantId,
                McopConstants.MockActorId,
                [McopConstants.CloudAdministratorRole],
                "read-only",
                CancellationToken.None);
        }

        var cached = await client.GetFromJsonAsync<CollaborationSnapshotDto>(
            "/api/v1/collaboration",
            JsonOptions);
        Assert.Equal(
            "readOnly",
            cached!.Sections.Single(item => item.Code == "teams").Availability);
        Assert.NotEmpty(cached.Sections.Single(item => item.Code == "teams").Items);
        Assert.Equal(
            "available",
            cached.Sections.Single(item => item.Code == "mailflow").Availability);
        Assert.NotEmpty(cached.Sections.Single(item => item.Code == "mailflow").Items);
        Assert.Equal(
            "connected",
            cached.Providers.Single(item => item.Code == McopConstants.ExchangeProviderCode).Status);
    }

    [Fact]
    public async Task ExchangePartialFailure_PreservesFirstPageAndRunEvidence()
    {
        using var factory = new McopWebApplicationFactory("exchange-partial-sync");
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await ConnectExchangeAsync(client, csrf);
        _ = await StartAsync(client, csrf, ["acceptedDomains"]);
        var snapshot = await WaitForAsync(
            client,
            value => value.Sections.Single(item => item.Code == "acceptedDomains")
                .Runs.Any(run => run.Status == "partiallySucceeded"));
        var section = snapshot.Sections.Single(item => item.Code == "acceptedDomains");
        Assert.Equal(2, section.TotalItems);
        Assert.Contains(
            section.Runs.First(item => item.Status == "partiallySucceeded").Errors,
            error => error.Code == "partialPageFailure");
    }

    [Fact]
    public async Task TenantIsolationAndAuditorReadOnly_AreEnforcedServerSide()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        _ = await SessionAsync(client);
        var otherTenantId = Guid.NewGuid();
        var auditorId = Guid.NewGuid();
        using var serviceScope = factory.Services.CreateScope();
        var database = serviceScope.ServiceProvider.GetRequiredService<McopDbContext>();
        database.Tenants.Add(new Tenant
        {
            Id = otherTenantId,
            ExternalTenantId = "other-collaboration-tenant.example",
            DisplayName = "Other Collaboration Tenant",
            PrimaryDomain = "other-collaboration.example",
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
            ExternalId = "cross-tenant-team",
            ObjectType = "collaboration.team",
            DisplayName = "MUST NOT LEAK",
            Status = "active",
            SourceOfAuthority = "cloud",
            AccountEnabled = true,
            IsPrivileged = false,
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
            DisplayName = "Fictional Collaboration Auditor",
            Email = "collaboration-auditor@northwind.example",
            DirectoryExternalId = "mock-collaboration-auditor",
            RolesJson = JsonSerializer.Serialize(new[] { McopConstants.AuditorRole }, JsonOptions)
        });
        database.TenantAccessGrants.Add(TenantGrantTestData.Create(
            auditorId,
            ["collaboration"],
            ["read"]));
        await database.SaveChangesAsync();

        var actorScope = serviceScope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = serviceScope.ServiceProvider.GetRequiredService<CollaborationService>();
        using (actorScope.Push(new ActorContext(
                   auditorId,
                   "mock-collaboration-auditor",
                   "Fictional Collaboration Auditor",
                   "collaboration-auditor@northwind.example",
                   [McopConstants.AuditorRole])))
        {
            var readable = await service.GetSnapshotAsync(CancellationToken.None);
            Assert.DoesNotContain(
                readable.Sections.SelectMany(section => section.Items),
                item => item.DisplayName == "MUST NOT LEAK");
            var forbidden = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.StartSyncAsync(
                    new CollaborationSyncRequestDto(["teams"]),
                    "auditor-must-remain-read-only",
                    CancellationToken.None));
            Assert.Equal("authorization.readOnlyRole", forbidden.Code);
        }
    }

    private static HttpClient Client(McopWebApplicationFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

    private static async Task<string> SessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task ConnectExchangeAsync(HttpClient client, string csrf)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/providers/exchange/connect")
        {
            Content = JsonContent.Create(new
            {
                authMode = "delegated",
                requestedCapabilityGroups = new[] { "mailbox-read", "collaboration-read" },
                returnUrl = "/collaboration"
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var flow = await response.Content.ReadFromJsonAsync<AuthFlowReferenceDto>(JsonOptions);
        using var callback = await client.GetAsync(new Uri(flow!.AuthorizationUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
    }

    private static async Task<CollaborationSyncBatchDto> StartAsync(
        HttpClient client,
        string csrf,
        IReadOnlyList<string> sections)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/collaboration/sync")
        {
            Content = JsonContent.Create(new { sections })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CollaborationSyncBatchDto>(JsonOptions))!;
    }

    private static async Task<CollaborationSnapshotDto> WaitForAsync(
        HttpClient client,
        Func<CollaborationSnapshotDto, bool> completed)
    {
        CollaborationSnapshotDto? latest = null;
        for (var attempt = 0; attempt < 300; attempt++)
        {
            latest = await client.GetFromJsonAsync<CollaborationSnapshotDto>(
                "/api/v1/collaboration",
                JsonOptions);
            if (latest is not null && completed(latest))
            {
                return latest;
            }
            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"Collaboration inventory werd niet terminal. Laatste status: {JsonSerializer.Serialize(latest, JsonOptions)}");
    }
}
