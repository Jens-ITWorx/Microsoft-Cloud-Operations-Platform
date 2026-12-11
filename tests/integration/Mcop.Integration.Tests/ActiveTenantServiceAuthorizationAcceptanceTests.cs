using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class ActiveTenantServiceAuthorizationAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] ReadEndpoints =
    [
        "/api/v1/azure/governance",
        "/api/v1/security/governance",
        "/api/v1/collaboration",
        "/api/v1/devices",
        "/api/v1/security/operations",
        "/api/v1/configuration/recovery",
        "/api/v1/intelligence",
        "/api/v1/operations/platform"
    ];

    [Fact]
    public async Task AllEightServices_UseTheActiveSessionTenantAfterTenantSwitch()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        IReadOnlyDictionary<string, Guid> customerMarkers;

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            customerMarkers = await SeedCustomerMarkersAsync(database);
        }

        using (var request = Post(
                   "/api/v1/tenancy/switch",
                   csrf,
                   new TenantSwitchRequestDto(McopConstants.MockCustomerTenantId)))
        using (var response = await client.SendAsync(request))
        {
            response.EnsureSuccessStatusCode();
        }

        foreach (var endpoint in ReadEndpoints)
        {
            using var response = await client.GetAsync(endpoint);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains(
                customerMarkers[endpoint].ToString("D"),
                body,
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("expired")]
    public async Task AllEightServices_DenyRevokedOrExpiredActiveTenantGrant(string condition)
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        _ = await SessionAsync(client);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var grant = await CurrentGrantAsync(database);
            if (condition == "revoked")
            {
                grant.Status = "revoked";
            }
            else
            {
                grant.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            }
            grant.UpdatedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
        }

        foreach (var endpoint in ReadEndpoints)
        {
            await AssertProblemAsync(
                await client.GetAsync(endpoint),
                "tenancy.activeContextDenied");
        }
    }

    [Theory]
    [InlineData("domain", "tenancy.domainScopeRequired")]
    [InlineData("action", "tenancy.actionScopeRequired")]
    [InlineData("resource", "tenancy.resourceScopeRequired")]
    public async Task AllEightServices_DenyInsufficientGrantScopesOnReadsAndMutations(
        string scopeKind,
        string readCode)
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var grant = await CurrentGrantAsync(database);
            switch (scopeKind)
            {
                case "domain":
                    grant.DomainScopesJson = """["unrelated"]""";
                    break;
                case "action":
                    grant.ActionScopesJson = """["compare"]""";
                    break;
                case "resource":
                    grant.ResourceScopesJson = """["resource-group:fictional-limited"]""";
                    break;
                default:
                    throw new InvalidOperationException($"Unknown scope kind '{scopeKind}'.");
            }
            grant.UpdatedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
        }

        foreach (var endpoint in ReadEndpoints)
        {
            await AssertProblemAsync(await client.GetAsync(endpoint), readCode);
        }

        if (scopeKind == "action")
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var grant = await CurrentGrantAsync(database);
            grant.ActionScopesJson = """["read"]""";
            grant.UpdatedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
        }

        foreach (var mutation in MutationEndpoints())
        {
            using var request = Post(mutation.Url, csrf, mutation.Body);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            var code = problem.GetProperty("code").GetString();
            if (scopeKind == "action" && mutation.RequiresExecute)
            {
                Assert.Equal("tenancy.executeScopeRequired", code);
            }
            else
            {
                Assert.Equal(readCode, code);
            }
        }
    }

    [Fact]
    public async Task OperationsPlatform_FiltersTargetAndLifecycleMetadataWithoutObjectDomainScope()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        _ = await SessionAsync(client);
        var scheduleId = Guid.NewGuid();
        var policyId = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var targetId = await database.ManagedObjects
                .Where(item => item.TenantId == McopConstants.MockTenantId
                    && item.ObjectType == "identity.user"
                    && item.DeletedAt == null)
                .Select(item => item.Id)
                .FirstAsync();
            var now = DateTimeOffset.UtcNow;
            database.OperationalSchedules.Add(new OperationalSchedule
            {
                Id = scheduleId,
                TenantId = McopConstants.MockTenantId,
                CreatedBy = McopConstants.MockActorId,
                Name = "Fictional identity target schedule marker",
                ScheduleType = "action",
                TargetCode = McopConstants.DisableUserActionCode,
                TargetVersion = 1,
                TargetId = targetId,
                InputJson = "{}",
                TimingKind = "once",
                RunAt = now.AddDays(1),
                TimeZone = "UTC",
                RequiresApproval = true,
                IntentHash = new string('d', 64),
                Status = "active",
                Enabled = true,
                NextRunAt = now.AddDays(1),
                RowVersion = 1,
                CreatedAt = now,
                UpdatedAt = now
            });
            database.LifecyclePolicies.Add(new LifecyclePolicy
            {
                Id = policyId,
                TenantId = McopConstants.MockTenantId,
                CreatedBy = McopConstants.MockActorId,
                Name = "Fictional identity lifecycle marker",
                Scope = "identity.users",
                InactiveDays = 90,
                RepeatEveryMinutes = 1440,
                Enabled = true,
                NextRunAt = now.AddDays(1),
                RowVersion = 1,
                CreatedAt = now,
                UpdatedAt = now
            });
            var grant = await CurrentGrantAsync(database);
            grant.DomainScopesJson = """["configuration"]""";
            grant.ActionScopesJson = """["read"]""";
            grant.ResourceScopesJson = """["tenant"]""";
            grant.UpdatedAt = now;
            await database.SaveChangesAsync();
        }

        using (var denied = await client.GetAsync("/api/v1/operations/platform"))
        {
            denied.EnsureSuccessStatusCode();
            var body = await denied.Content.ReadAsStringAsync();
            Assert.DoesNotContain(scheduleId.ToString("D"), body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(policyId.ToString("D"), body, StringComparison.OrdinalIgnoreCase);
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var grant = await CurrentGrantAsync(database);
            grant.DomainScopesJson = """["configuration","identity"]""";
            grant.UpdatedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
        }

        using var allowed = await client.GetAsync("/api/v1/operations/platform");
        allowed.EnsureSuccessStatusCode();
        var allowedBody = await allowed.Content.ReadAsStringAsync();
        Assert.Contains(scheduleId.ToString("D"), allowedBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(policyId.ToString("D"), allowedBody, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<MutationEndpoint> MutationEndpoints() =>
    [
        new(
            "/api/v1/azure/governance/sync",
            new AzureGovernanceSyncRequestDto([]),
            true),
        new(
            "/api/v1/security/governance/sync",
            new IdentityGovernanceSyncRequestDto([]),
            true),
        new(
            "/api/v1/collaboration/sync",
            new CollaborationSyncRequestDto([]),
            true),
        new(
            "/api/v1/devices/sync",
            new DeviceSyncRequestDto([]),
            true),
        new(
            "/api/v1/security/incidents",
            new SecurityIncidentCreateDto(
                "Fictional scope test incident",
                "low",
                "Fictional scope enforcement test incident only.",
                "manual",
                null,
                [],
                []),
            true),
        new(
            "/api/v1/configuration/snapshots",
            new ConfigurationSnapshotCaptureRequestDto("identity-access", "current", null),
            true),
        new(
            "/api/v1/intelligence/summaries",
            new IntelligenceSummaryRequestDto("operations", 7),
            true),
        new(
            "/api/v1/operations/notifications",
            new NotificationCreateDto(
                "OPS_MANUAL_NOTICE_V1",
                "scope-test",
                Guid.NewGuid(),
                "info",
                new Dictionary<string, string> { ["message"] = "Fictional scope test." }),
            true)
    ];

    private static async Task<IReadOnlyDictionary<string, Guid>> SeedCustomerMarkersAsync(
        McopDbContext database)
    {
        var grant = await database.TenantAccessGrants.SingleAsync(item =>
            item.ActorId == McopConstants.MockActorId
            && item.TenantId == McopConstants.MockCustomerTenantId);
        grant.Status = "active";
        grant.DomainScopesJson = """["tenant"]""";
        grant.ActionScopesJson = """["read","compare","plan","execute"]""";
        grant.ResourceScopesJson = """["tenant"]""";
        grant.CustomerApprovedAt = DateTimeOffset.UtcNow.AddDays(-1);
        grant.ExpiresAt = DateTimeOffset.UtcNow.AddDays(30);
        grant.UpdatedAt = DateTimeOffset.UtcNow;

        await UpsertCapabilityAsync(
            database,
            McopConstants.SecurityIncidentReadCapability);
        await UpsertCapabilityAsync(
            database,
            McopConstants.SecurityEvidenceReadCapability);
        await UpsertCapabilityAsync(
            database,
            McopConstants.ConfigurationReadCapability);

        var now = DateTimeOffset.UtcNow;
        var markers = new Dictionary<string, Guid>(StringComparer.Ordinal);
        AddManagedObject(
            database,
            markers,
            "/api/v1/azure/governance",
            McopConstants.AzureProviderCode,
            "azure.roleAssignment",
            now);
        AddManagedObject(
            database,
            markers,
            "/api/v1/security/governance",
            McopConstants.GraphProviderCode,
            "identity.directoryRole",
            now);
        AddManagedObject(
            database,
            markers,
            "/api/v1/collaboration",
            McopConstants.GraphProviderCode,
            "collaboration.team",
            now);
        AddManagedObject(
            database,
            markers,
            "/api/v1/devices",
            McopConstants.GraphProviderCode,
            "device.managed",
            now);

        var securityId = Guid.NewGuid();
        markers["/api/v1/security/operations"] = securityId;
        database.SecurityIncidents.Add(new SecurityIncident
        {
            Id = securityId,
            TenantId = McopConstants.MockCustomerTenantId,
            CreatedBy = McopConstants.MockActorId,
            Code = $"INC-{securityId:N}"[..21].ToUpperInvariant(),
            Title = "Fictional customer marker incident",
            Severity = "low",
            Status = "new",
            SourceType = "manual",
            Summary = "Fictional tenant-switch acceptance marker.",
            AffectedObjectsJson = "[]",
            ProviderReferencesJson = "[]",
            CorrelationId = $"customer-marker-{securityId:N}",
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        });

        var snapshotId = Guid.NewGuid();
        markers["/api/v1/configuration/recovery"] = snapshotId;
        database.ConfigurationSnapshots.Add(new ConfigurationSnapshot
        {
            Id = snapshotId,
            TenantId = McopConstants.MockCustomerTenantId,
            CapturedBy = McopConstants.MockActorId,
            ProfileCode = "identity-access",
            ProviderCode = McopConstants.GraphProviderCode,
            SchemaVersion = "mcop.configurationSnapshot.v1",
            SourceMode = "inventory",
            Status = "available",
            EncryptedPayload = [1],
            KeyId = "integration-customer-marker",
            ContentHash = new string('a', 64),
            ContentSize = 1,
            ItemCount = 1,
            RestoreSupport = "unavailable",
            ProviderState = "connected",
            CorrelationId = $"customer-marker-{snapshotId:N}",
            CapturedAt = now,
            FreshUntil = now.AddHours(1),
            RetainUntil = now.AddDays(1)
        });

        var intelligenceId = Guid.NewGuid();
        markers["/api/v1/intelligence"] = intelligenceId;
        database.IntelligenceRuns.Add(new IntelligenceRun
        {
            Id = intelligenceId,
            TenantId = McopConstants.MockCustomerTenantId,
            ActorId = McopConstants.MockActorId,
            Kind = "summary",
            SchemaVersion = "mcop.intelligenceRun.v1",
            EngineMode = "localDeterministic",
            Status = "succeeded",
            InputHash = new string('b', 64),
            IntentJson = "{}",
            OutputJson = """{"searchPlan":null,"sections":[],"evidenceGaps":[],"proposals":[]}""",
            GroundingJson = "[]",
            Classification = "internal",
            Uncertainty = "low",
            ContentHash = new string('c', 64),
            SourceCount = 0,
            CorrelationId = $"customer-marker-{intelligenceId:N}",
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = now,
            RetainUntil = now.AddDays(1)
        });

        var windowId = Guid.NewGuid();
        markers["/api/v1/operations/platform"] = windowId;
        database.MaintenanceWindows.Add(new MaintenanceWindow
        {
            Id = windowId,
            TenantId = McopConstants.MockCustomerTenantId,
            CreatedBy = McopConstants.MockActorId,
            Name = "Fictional customer marker window",
            StartsAt = now.AddHours(1),
            EndsAt = now.AddHours(2),
            TimeZone = "UTC",
            AppliesToJson = """["health-scan"]""",
            Reason = "Fictional tenant-switch acceptance marker.",
            Status = "active",
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        });

        await database.SaveChangesAsync();
        return markers;
    }

    private static void AddManagedObject(
        McopDbContext database,
        IDictionary<string, Guid> markers,
        string endpoint,
        string providerCode,
        string objectType,
        DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        markers[endpoint] = id;
        database.ManagedObjects.Add(new ManagedObject
        {
            Id = id,
            TenantId = McopConstants.MockCustomerTenantId,
            ProviderCode = providerCode,
            ExternalId = $"customer-marker-{id:N}",
            ObjectType = objectType,
            DisplayName = $"Fictional customer marker {objectType}",
            CanonicalName = $"customer-marker-{id:N}",
            Status = "active",
            SourceOfAuthority = providerCode,
            AccountEnabled = true,
            PropertiesJson = "{}",
            ProviderVersion = 1,
            InventoryVersion = 1,
            CollectionMethod = "integrationTest",
            CoverageJson = "{}",
            CollectedAt = now,
            FreshUntil = now.AddHours(1)
        });
    }

    private static async Task UpsertCapabilityAsync(
        McopDbContext database,
        string code)
    {
        var capability = await database.Capabilities.SingleOrDefaultAsync(item =>
            item.TenantId == McopConstants.MockCustomerTenantId
            && item.ActorId == McopConstants.MockActorId
            && item.Code == code);
        if (capability is null)
        {
            capability = new CapabilityEvidence
            {
                Id = Guid.NewGuid(),
                TenantId = McopConstants.MockCustomerTenantId,
                ActorId = McopConstants.MockActorId,
                Code = code,
                Provider = McopConstants.MockProviderCode,
                Availability = "available",
                RequiredConditionsJson = "[]",
                ObservedConditionsJson = "[]",
                CheckedAt = DateTimeOffset.UtcNow,
                ValidUntil = DateTimeOffset.UtcNow.AddHours(1)
            };
            database.Capabilities.Add(capability);
            return;
        }

        capability.Availability = "available";
        capability.ReasonCode = null;
        capability.Explanation = "Fictional customer capability for tenant-switch acceptance.";
        capability.CheckedAt = DateTimeOffset.UtcNow;
        capability.ValidUntil = DateTimeOffset.UtcNow.AddHours(1);
    }

    private static async Task<string> SessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static HttpRequestMessage Post(string url, string csrf, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        return request;
    }

    private static Task<TenantAccessGrant> CurrentGrantAsync(McopDbContext database) =>
        database.TenantAccessGrants.SingleAsync(item =>
            item.ActorId == McopConstants.MockActorId
            && item.TenantId == McopConstants.MockTenantId);

    private static async Task AssertProblemAsync(
        HttpResponseMessage response,
        string code)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal(code, problem.GetProperty("code").GetString());
        }
    }

    private sealed record MutationEndpoint(string Url, object Body, bool RequiresExecute);
}
