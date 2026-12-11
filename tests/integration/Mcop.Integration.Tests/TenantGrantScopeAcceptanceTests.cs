using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class TenantGrantScopeAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task OperationsReads_UseTheSessionTenantInsteadOfTheActorsHomeTenant()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        var homeEvent = $"ScopeHome{Guid.NewGuid():N}";
        var customerEvent = $"ScopeCustomer{Guid.NewGuid():N}";

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            database.AuditEvents.AddRange(
                await AuditAsync(database, McopConstants.MockTenantId, homeEvent),
                await AuditAsync(database, McopConstants.MockCustomerTenantId, customerEvent));
            await database.SaveChangesAsync();
        }

        using (var request = Post(
                   "/api/v1/tenancy/switch",
                   csrf,
                   new TenantSwitchRequestDto(McopConstants.MockCustomerTenantId)))
        using (var switched = await client.SendAsync(request))
        {
            switched.EnsureSuccessStatusCode();
        }

        var audit = await client.GetFromJsonAsync<AuditEventCollectionDto>(
            "/api/v1/audit/events?pageSize=200",
            JsonOptions);
        Assert.NotNull(audit);
        Assert.Contains(audit.Items, item => item.EventType == customerEvent);
        Assert.DoesNotContain(audit.Items, item => item.EventType == homeEvent);
    }

    [Fact]
    public async Task DomainScope_FiltersSearchAndDeniesIdentityAndProviderReads()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        _ = await SessionAsync(client);
        Guid identityObjectId;

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            identityObjectId = await database.ManagedObjects
                .Where(item => item.TenantId == McopConstants.MockTenantId
                    && item.ObjectType == "identity.user")
                .Select(item => item.Id)
                .FirstAsync();
            var grant = await CurrentGrantAsync(database);
            grant.DomainScopesJson = """["security"]""";
            grant.UpdatedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
        }

        var search = await client.GetFromJsonAsync<ObjectCollectionDto>(
            "/api/v1/search?q=Mila&pageSize=200",
            JsonOptions);
        Assert.NotNull(search);
        Assert.DoesNotContain(search.Items, item => item.ObjectType.StartsWith("identity.", StringComparison.Ordinal));

        await AssertProblemAsync(
            await client.GetAsync("/api/v1/users?pageSize=10"),
            HttpStatusCode.Forbidden,
            "tenancy.domainScopeRequired");
        await AssertProblemAsync(
            await client.GetAsync($"/api/v1/objects/{identityObjectId:D}"),
            HttpStatusCode.NotFound,
            "object.notFound");
        await AssertProblemAsync(
            await client.GetAsync($"/api/v1/providers/{McopConstants.AzureProviderCode}"),
            HttpStatusCode.NotFound,
            "provider.notFound");

        using var allowedSecurityRead = await client.GetAsync("/api/v1/audit/events?pageSize=10");
        allowedSecurityRead.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task ResourceScope_DeniesReadsSearchesAndWritesAcrossServices()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var grant = await CurrentGrantAsync(database);
            grant.ResourceScopesJson = """["resource-group:fictional-limited"]""";
            grant.UpdatedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
        }

        var search = await client.GetFromJsonAsync<ObjectCollectionDto>(
            "/api/v1/search?q=Mila&pageSize=200",
            JsonOptions);
        Assert.NotNull(search);
        Assert.Empty(search.Items);

        await AssertProblemAsync(
            await client.GetAsync("/api/v1/users?pageSize=10"),
            HttpStatusCode.Forbidden,
            "tenancy.resourceScopeRequired");
        await AssertProblemAsync(
            await client.GetAsync("/api/v1/audit/events?pageSize=10"),
            HttpStatusCode.Forbidden,
            "tenancy.resourceScopeRequired");

        using var modeRequest = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
        {
            Content = JsonContent.Create(new { mode = "planning", reason = "Scope enforcement test" })
        };
        modeRequest.Headers.Add("X-CSRF-Token", csrf);
        await AssertProblemAsync(
            await client.SendAsync(modeRequest),
            HttpStatusCode.Forbidden,
            "tenancy.resourceScopeRequired");
    }

    [Fact]
    public async Task MalformedGrantScopes_FailClosedBeforeSessionDataIsReturned()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        _ = await SessionAsync(client);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var grant = await CurrentGrantAsync(database);
            grant.DomainScopesJson = """{"identity":true}""";
            grant.UpdatedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
        }

        await AssertProblemAsync(
            await client.GetAsync("/api/v1/session"),
            HttpStatusCode.Forbidden,
            "tenancy.grantScopesInvalid");
    }

    [Fact]
    public async Task RevokedPlatformSession_DoesNotFallBackToTheActorsHomeTenant()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        _ = await SessionAsync(client);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var session = await database.PlatformSessions.SingleAsync(
                item => item.Id == McopConstants.MockPlatformSessionId);
            session.RevokedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
        }

        await AssertProblemAsync(
            await client.GetAsync("/api/v1/session"),
            HttpStatusCode.Unauthorized,
            "session.notFound");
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

    private static async Task<AuditEvent> AuditAsync(
        McopDbContext database,
        Guid tenantId,
        string eventType)
    {
        const string payload = "{}";
        // De auditsequence wordt door de opslaglaag toegekend: PostgreSQL uit een
        // databasesequence, SQLite uit de contexthook. Een fixture die zelf een
        // waarde kiest botst met die toekenning en is bovendien geen pad dat in
        // productie bestaat.
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = McopConstants.MockActorId,
            OccurredAt = DateTimeOffset.UtcNow,
            EventType = eventType,
            TargetType = "scope.test",
            TargetId = Guid.NewGuid().ToString("D"),
            CorrelationId = $"scope-{Guid.NewGuid():N}",
            Classification = "internal",
            Summary = "Fictional active-tenant scope evidence.",
            PayloadJson = payload,
            PayloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))
                .ToLowerInvariant()
        };
    }

    private static async Task AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code)
    {
        using (response)
        {
            Assert.Equal(status, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal(code, problem.GetProperty("code").GetString());
        }
    }
}
