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

public sealed class TenantProfileAdministrationAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task PlatformAdministrator_UpdatesActiveProfileWithAuditAndOptimisticConcurrency()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        var overview = await client.GetFromJsonAsync<TenancyOverviewDto>(
            "/api/v1/tenancy",
            JsonOptions);
        var active = Assert.Single(overview!.Tenants, item => item.Active);

        using (var request = PutRequest(
                   csrf,
                   new TenantProfileUpdateDto(
                       "ITWorx.tech Operations",
                       "production",
                       active.ProfileVersion,
                       "Promoveer het gecontroleerde tenantprofiel naar productie.")))
        using (var response = await client.SendAsync(request))
        {
            response.EnsureSuccessStatusCode();
            var updated = await response.Content.ReadFromJsonAsync<TenantContextDto>(JsonOptions);
            Assert.Equal("ITWorx.tech Operations", updated!.DisplayName);
            Assert.Equal("production", updated.Environment);
            Assert.Equal(active.TenantId, updated.TenantId);
            Assert.Equal(active.PrimaryDomain, updated.PrimaryDomain);
            Assert.Equal(active.Cloud, updated.Cloud);
        }

        var refreshed = await client.GetFromJsonAsync<TenancyOverviewDto>(
            "/api/v1/tenancy",
            JsonOptions);
        var refreshedActive = Assert.Single(refreshed!.Tenants, item => item.Active);
        Assert.Equal(active.ProfileVersion + 1, refreshedActive.ProfileVersion);
        Assert.Equal("ITWorx.tech Operations", refreshedActive.DisplayName);
        Assert.Equal("production", refreshedActive.Environment);

        using (var staleRequest = PutRequest(
                   csrf,
                   new TenantProfileUpdateDto(
                       "Stale overwrite",
                       "test",
                       active.ProfileVersion,
                       "Deze verouderde versie mag nooit overschrijven.")))
        using (var stale = await client.SendAsync(staleRequest))
        {
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            var problem = await stale.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal("tenancy.profileChanged", problem.GetProperty("code").GetString());
        }

        using (var invalidRequest = PutRequest(
                   csrf,
                   new TenantProfileUpdateDto(
                       "Invalid environment",
                       "pre-production",
                       refreshedActive.ProfileVersion,
                       "Deze omgeving bestaat niet in het contract.")))
        using (var invalid = await client.SendAsync(invalidRequest))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            var problem = await invalid.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal("tenancy.environmentInvalid", problem.GetProperty("code").GetString());
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var tenant = await database.Tenants.AsNoTracking().SingleAsync(item => item.Id == active.TenantId);
        Assert.Equal("ITWorx.tech Operations", tenant.DisplayName);
        Assert.Equal("production", tenant.Environment);
        Assert.Equal(active.ProfileVersion + 1, tenant.ConcurrencyVersion);
        var audit = await database.AuditEvents.AsNoTracking().SingleAsync(
            item => item.EventType == "tenant.profile.updated");
        Assert.Equal(active.TenantId, audit.TenantId);
        Assert.Equal(McopConstants.MockActorId, audit.ActorId);
        Assert.Equal("administrative", audit.Classification);
        Assert.Contains("ITWorx.tech Operations", audit.PayloadJson, StringComparison.Ordinal);
        Assert.Contains("production", audit.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("password", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProfileUpdate_RevalidatesPlatformRoleAndExecuteGrantServerSide()
    {
        using var factory = new McopWebApplicationFactory();
        _ = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = services.GetRequiredService<McopDbContext>();
        var actorScope = services.GetRequiredService<IActorContextScope>();
        var service = services.GetRequiredService<TenancyHybridService>();
        var tenant = await database.Tenants.AsNoTracking().SingleAsync(
            item => item.Id == McopConstants.MockTenantId);
        var request = new TenantProfileUpdateDto(
            "Unauthorized update",
            "production",
            tenant.ConcurrencyVersion,
            "Autorisatie moet opnieuw server-side worden gecontroleerd.");

        using (actorScope.Push(Actor([McopConstants.CloudAdministratorRole])))
        {
            var denied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.UpdateProfileAsync(request, "profile-role-denied", CancellationToken.None));
            Assert.Equal(403, denied.Status);
            Assert.Equal("authorization.platformAdministratorRequired", denied.Code);
        }

        var grant = await database.TenantAccessGrants.SingleAsync(
            item => item.ActorId == McopConstants.MockActorId
                && item.TenantId == McopConstants.MockTenantId);
        grant.ActionScopesJson = JsonSerializer.Serialize(
            new[] { "read", "compare", "plan" },
            JsonOptions);
        await database.SaveChangesAsync();

        using (actorScope.Push(Actor([McopConstants.PlatformAdministratorRole])))
        {
            var denied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.UpdateProfileAsync(request, "profile-scope-denied", CancellationToken.None));
            Assert.Equal(403, denied.Status);
            Assert.Equal("tenancy.executeScopeRequired", denied.Code);
        }

        var unchanged = await database.Tenants.AsNoTracking().SingleAsync(
            item => item.Id == McopConstants.MockTenantId);
        Assert.NotEqual("Unauthorized update", unchanged.DisplayName);
        Assert.DoesNotContain(
            await database.AuditEvents.AsNoTracking().ToListAsync(),
            item => item.EventType == "tenant.profile.updated");
    }

    [Fact]
    public async Task GuestDemo_ProfileUpdateIsDeniedAndLeavesDemoDataUnchanged()
    {
        using var factory = new McopWebApplicationFactory(
            "healthy",
            autoBootstrapMock: false,
            profile: "live",
            configurationOverrides: new Dictionary<string, string?>
            {
                ["MCOP_ENABLE_DEMO"] = "true"
            });
        using var client = factory.CreateClient(
            new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost")
            });
        using (var login = await client.PostAsync("/api/v1/auth/demo/login", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
        }

        var csrf = await SessionAsync(client);
        var overview = await client.GetFromJsonAsync<TenancyOverviewDto>(
            "/api/v1/tenancy",
            JsonOptions);
        var active = Assert.Single(overview!.Tenants, item => item.Active);
        using var request = PutRequest(
            csrf,
            new TenantProfileUpdateDto(
                "Demo became production",
                "production",
                active.ProfileVersion,
                "Een demo mag dit profiel nooit kunnen wijzigen."));
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("demo.readOnly", problem.GetProperty("code").GetString());

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var unchanged = await database.Tenants.AsNoTracking().SingleAsync(item => item.Id == active.TenantId);
        Assert.Equal(active.DisplayName, unchanged.DisplayName);
        Assert.Equal(active.Environment, unchanged.Environment);
        Assert.Equal(active.ProfileVersion, unchanged.ConcurrencyVersion);
        Assert.DoesNotContain(
            await database.AuditEvents.AsNoTracking().ToListAsync(),
            item => item.EventType == "tenant.profile.updated");
    }

    private static ActorContext Actor(IReadOnlyList<string> roles) =>
        new(
            McopConstants.MockActorId,
            McopConstants.MockActorDirectoryExternalId,
            "Alex Admin",
            "alex.admin@northwind.example",
            roles,
            McopConstants.MockPlatformSessionId,
            "mock");

    private static async Task<string> SessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static HttpRequestMessage PutRequest(
        string csrf,
        TenantProfileUpdateDto body)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenancy/profile")
        {
            Content = JsonContent.Create(body, options: JsonOptions)
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        return request;
    }
}
