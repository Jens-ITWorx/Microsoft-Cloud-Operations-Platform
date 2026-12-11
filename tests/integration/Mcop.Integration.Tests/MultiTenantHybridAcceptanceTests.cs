using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class MultiTenantHybridAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task TenantSwitcher_UsesPersistentGrantAndIsolatesDuplicateExternalIds()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);

        var northwind = await client.GetFromJsonAsync<ObjectCollectionDto>(
            "/api/v1/search?q=mock-user-001",
            JsonOptions);
        var northwindUser = Assert.Single(northwind!.Items);
        Assert.Equal("Mila Jansen", northwindUser.DisplayName);
        Assert.Contains("northwind.example", northwindUser.CanonicalName, StringComparison.Ordinal);

        var overview = await client.GetFromJsonAsync<TenancyOverviewDto>(
            "/api/v1/tenancy",
            JsonOptions);
        Assert.NotNull(overview);
        Assert.Equal(McopConstants.MockTenantId, overview.ActiveTenantId);
        Assert.Equal(2, overview.Tenants.Count);
        Assert.All(overview.Tenants, tenant => Assert.Contains(
            tenant.Environment,
            new[] { "development", "test", "acceptance", "sandbox", "production" }));
        Assert.Contains(overview.Tenants, item =>
            item.TenantId == McopConstants.MockCustomerTenantId
            && item.Environment == "sandbox"
            && item.DelegationModel == "gdap"
            && item.ActionScopes.SequenceEqual(["read", "compare"]));
        Assert.Contains(overview.DelegatedRelationships, item =>
            item.TenantId == McopConstants.MockCustomerTenantId
            && item.Model == "gdap"
            && item.Status == "active");
        Assert.Contains(overview.SovereignClouds, item =>
            item.Cloud == "usGovernment"
            && !item.CrossCloudTokenReuseAllowed);
        Assert.NotNull(overview.HybridDirectory);
        Assert.NotEmpty(overview.WorkerAssignments);

        var switched = await PostAsync<TenantSwitchResultDto>(
            client,
            csrf,
            "/api/v1/tenancy/switch",
            new TenantSwitchRequestDto(McopConstants.MockCustomerTenantId));
        Assert.Equal(McopConstants.MockTenantId, switched.PreviousTenantId);
        Assert.Equal(McopConstants.MockCustomerTenantId, switched.ActiveTenantId);
        Assert.True(switched.TenantContextVersion > overview.TenantContextVersion);

        var customerSession = await client.GetFromJsonAsync<SessionContextDto>(
            "/api/v1/session",
            JsonOptions);
        Assert.Equal(McopConstants.MockCustomerTenantId, customerSession!.Context.TenantId);
        Assert.Equal("usGovernment", customerSession.Context.Cloud);
        Assert.Equal("read-only", customerSession.Context.Mode);
        Assert.Contains(customerSession.Capabilities, item =>
            item.Code == McopConstants.ConfigurationBaselineManageCapability
            && item.Availability == "unavailable"
            && item.ReasonCode == "tenantScopeDenied");

        using (var changeMode = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
               {
                   Content = JsonContent.Create(new
                   {
                       mode = "change",
                       reason = "Platformrol mag klantgrant niet omzeilen"
                   })
               })
        {
            changeMode.Headers.Add("X-CSRF-Token", csrf);
            using var denied = await client.SendAsync(changeMode);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var problem = await denied.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal("tenancy.executeScopeRequired", problem.GetProperty("code").GetString());
        }

        var customer = await client.GetFromJsonAsync<ObjectCollectionDto>(
            "/api/v1/search?q=mock-user-001",
            JsonOptions);
        var customerUser = Assert.Single(customer!.Items);
        Assert.Equal("Mila Jansen", customerUser.DisplayName);
        Assert.Equal("mock-user-001", customerUser.ExternalId);
        Assert.Contains("fabrikam.example", customerUser.CanonicalName, StringComparison.Ordinal);
        Assert.NotEqual(northwindUser.Id, customerUser.Id);

        using (var oldObject = await client.GetAsync($"/api/v1/objects/{northwindUser.Id:D}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, oldObject.StatusCode);
        }

        var customerOverview = await client.GetFromJsonAsync<TenancyOverviewDto>(
            "/api/v1/tenancy",
            JsonOptions);
        Assert.Equal(McopConstants.MockCustomerTenantId, customerOverview!.HybridDirectory!.TenantId);
        Assert.Contains(customerOverview.HybridDirectory.Objects, item =>
            item.ObjectType == "hybrid.computer"
            && item.DisplayName == "FAB-LT-001");
        Assert.Contains(customerOverview.SovereignClouds, item =>
            item.Cloud == "usGovernment" && item.Current);

        var comparison = await PostAsync<TenantComparisonDto>(
            client,
            csrf,
            "/api/v1/tenancy/comparison",
            new TenantComparisonRequestDto(
                [McopConstants.MockTenantId, McopConstants.MockCustomerTenantId]));
        Assert.Equal("aggregate-only", comparison.Scope);
        Assert.Equal(2, comparison.Tenants.Count);
        Assert.All(comparison.Tenants, item => Assert.True(item.ManagedObjectCount > 0));
        Assert.DoesNotContain(
            "Mila Jansen",
            JsonSerializer.Serialize(comparison, JsonOptions),
            StringComparison.Ordinal);

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var customerGrant = await database.TenantAccessGrants.SingleAsync(
            item => item.ActorId == McopConstants.MockActorId
                && item.TenantId == McopConstants.MockCustomerTenantId);
        customerGrant.ActionScopesJson = JsonSerializer.Serialize(new[] { "read" }, JsonOptions);
        await database.SaveChangesAsync();
        using (var comparisonWithoutScope = Request(
               "/api/v1/tenancy/comparison",
               csrf,
               new TenantComparisonRequestDto(
                   [McopConstants.MockTenantId, McopConstants.MockCustomerTenantId])))
        using (var denied = await client.SendAsync(comparisonWithoutScope))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var problem = await denied.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal("tenancy.comparisonAccessDenied", problem.GetProperty("code").GetString());
        }

        var audit = await database.AuditEvents.AsNoTracking().SingleAsync(
            item => item.EventType == "tenant.context.switched");
        Assert.Equal(McopConstants.MockCustomerTenantId, audit.TenantId);
        Assert.DoesNotContain("token", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RevokedOrUnknownGrant_IsIndistinguishablyDeniedAndContextDoesNotChange()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var grant = await database.TenantAccessGrants.SingleAsync(
                item => item.ActorId == McopConstants.MockActorId
                    && item.TenantId == McopConstants.MockCustomerTenantId);
            grant.Status = "revoked";
            await database.SaveChangesAsync();
        }

        using var revokedRequest = Request(
            "/api/v1/tenancy/switch",
            csrf,
            new TenantSwitchRequestDto(McopConstants.MockCustomerTenantId));
        using var revoked = await client.SendAsync(revokedRequest);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        var revokedProblem = await revoked.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("tenancy.accessDenied", revokedProblem.GetProperty("code").GetString());

        using var unknownRequest = Request(
            "/api/v1/tenancy/switch",
            csrf,
            new TenantSwitchRequestDto(Guid.NewGuid()));
        using var unknown = await client.SendAsync(unknownRequest);
        Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
        var unknownProblem = await unknown.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(
            revokedProblem.GetProperty("code").GetString(),
            unknownProblem.GetProperty("code").GetString());
        Assert.Equal(
            revokedProblem.GetProperty("detail").GetString(),
            unknownProblem.GetProperty("detail").GetString());

        var session = await client.GetFromJsonAsync<SessionContextDto>("/api/v1/session", JsonOptions);
        Assert.Equal(McopConstants.MockTenantId, session!.Context.TenantId);
    }

    [Fact]
    public async Task WorkerClaim_RequiresServerOwnedTenantAssignment()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var worker = new SignedWorkerClient(
            client,
            McopWebApplicationFactory.WorkerSecret,
            $"tenant-bound-worker-{Guid.NewGuid():N}");
        await worker.RegisterAsync();

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            database.Jobs.Add(Job(McopConstants.MockCustomerTenantId, "customer-job"));
            await database.SaveChangesAsync();
        }

        Assert.Null(await worker.ClaimAsync());

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            database.Jobs.Add(Job(McopConstants.MockTenantId, "northwind-job"));
            await database.SaveChangesAsync();
        }

        var northwindClaim = await worker.ClaimAsync();
        Assert.NotNull(northwindClaim);
        Assert.Equal(McopConstants.MockTenantId, northwindClaim.TenantContext.TenantId);
    }

    [Fact]
    public async Task HybridProvider_FullInventoryRemainsReadOnlyAndTenantScoped()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        var operation = await PostAsync<OperationReferenceDto>(
            client,
            csrf,
            "/api/v1/sync-runs",
            new SyncRunRequestDto(
                McopConstants.HybridAdProviderCode,
                "full",
                McopConstants.HybridDirectoryInventoryScope));
        var run = await WaitForRunAsync(client, operation.Id);
        Assert.Equal("succeeded", run.Status);
        Assert.Empty(run.Errors);

        var capabilities = await client.GetFromJsonAsync<CapabilityDto[]>(
            "/api/v1/capabilities",
            JsonOptions);
        Assert.NotNull(capabilities);
        var hybrid = capabilities.Single(item =>
            item.Code == McopConstants.HybridDirectoryReadCapability);
        Assert.Equal("available", hybrid.Availability);
        Assert.DoesNotContain(capabilities, item =>
            item.Provider == McopConstants.HybridAdProviderCode
            && item.Code.Contains("write", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string> SessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task<T> PostAsync<T>(
        HttpClient client,
        string csrf,
        string url,
        object body)
    {
        using var request = Request(url, csrf, body);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(JsonOptions))!;
    }

    private static HttpRequestMessage Request(string url, string csrf, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        return request;
    }

    private static Job Job(Guid tenantId, string suffix) =>
        new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActionRunId = Guid.NewGuid(),
            JobType = "typedOperation",
            Status = "queued",
            Provider = McopConstants.MockProviderCode,
            OperationCode = McopConstants.MockDisableUserOperationCode,
            OperationVersion = McopConstants.MockDisableUserOperationVersion,
            ParametersJson = "{}",
            IdempotencyKey = $"isolation-{suffix}-{Guid.NewGuid():N}",
            ProgressJson = "{}",
            CorrelationId = $"isolation-{suffix}",
            CreatedAt = DateTimeOffset.UtcNow
        };

    private static async Task<SyncRunDto> WaitForRunAsync(HttpClient client, Guid runId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var run = await client.GetFromJsonAsync<SyncRunDto>(
                $"/api/v1/sync-runs/{runId:D}",
                JsonOptions);
            if (run!.Status is "succeeded" or "partiallySucceeded" or "failed" or "cancelled")
            {
                return run;
            }
            await Task.Delay(50);
        }
        throw new TimeoutException("Hybrid inventoryrun werd niet terminal.");
    }
}
