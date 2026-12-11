using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class IntelligenceAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SearchPlanAndRun_AreReviewedGroundedPersistentAndPromptSafe()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        var targetId = await SeedUserAsync(factory);

        var overview = await client.GetFromJsonAsync<IntelligenceOverviewDto>(
            "/api/v1/intelligence",
            JsonOptions);
        Assert.NotNull(overview);
        Assert.Equal("localDeterministic", overview.EngineMode);
        Assert.Equal("available", overview.EngineStatus);
        Assert.False(overview.ExternalModelConfigured);
        Assert.Equal(4, overview.Capabilities.Count);
        Assert.All(overview.Capabilities, item => Assert.Equal("available", item.Availability));

        const string query = "Zoek de gebruiker 'Intelligence Test User' voor analyse";
        var plan = await PostAsync<IntelligenceSearchPlanDto>(
            client,
            csrf,
            "/api/v1/intelligence/search/plan",
            new { query });
        Assert.Equal("objects", plan.IntentCode);
        Assert.Equal(["identity.user"], plan.ObjectTypes);
        Assert.True(plan.RequiresReview);
        Assert.Equal(64, plan.Fingerprint.Length);

        using (var unreviewed = Request(
                   "/api/v1/intelligence/search/runs",
                   csrf,
                   new
                   {
                       query,
                       planFingerprint = plan.Fingerprint,
                       reviewAccepted = false
                   }))
        using (var response = await client.SendAsync(unreviewed))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }

        var run = await PostAsync<IntelligenceRunDto>(
            client,
            csrf,
            "/api/v1/intelligence/search/runs",
            new
            {
                query,
                planFingerprint = plan.Fingerprint,
                reviewAccepted = true
            },
            HttpStatusCode.Created);
        Assert.Equal("search", run.Kind);
        Assert.Equal("succeeded", run.Status);
        Assert.Equal("localDeterministic", run.EngineMode);
        Assert.Equal(1, run.SourceCount);
        Assert.Equal("low", run.Uncertainty);
        Assert.Contains(run.Sources, item => item.Reference == $"object:{targetId:D}");
        Assert.Contains(run.Sections.SelectMany(item => item.Facts), item =>
            item.Route == $"/people/users/{targetId:D}");
        Assert.All(run.Proposals, item => Assert.False(item.ExecutesAutomatically));
        Assert.Equal(64, run.ContentHash.Length);

        var persisted = await client.GetFromJsonAsync<IntelligenceRunDto>(
            $"/api/v1/intelligence/runs/{run.Id:D}",
            JsonOptions);
        Assert.Equal(run.ContentHash, persisted!.ContentHash);
        Assert.Equal(
            JsonSerializer.Serialize(run.Sections, JsonOptions),
            JsonSerializer.Serialize(persisted.Sections, JsonOptions));

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var stored = await database.IntelligenceRuns.SingleAsync(item => item.Id == run.Id);
        Assert.DoesNotContain(query, stored.IntentJson, StringComparison.Ordinal);
        Assert.DoesNotContain(query, stored.OutputJson, StringComparison.Ordinal);
        var audit = await database.AuditEvents.AsNoTracking().SingleAsync(
            item => item.TargetType == "intelligence.run" && item.TargetId == run.Id.ToString("D"));
        Assert.DoesNotContain(query, audit.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("Intelligence Test User", audit.PayloadJson, StringComparison.Ordinal);
        stored.Uncertainty = "high";
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync());
    }

    [Theory]
    [InlineData("access_token=fictional-token", "intelligence.sensitiveInputRejected")]
    [InlineData("client_secret: fictional-secret", "intelligence.sensitiveInputRejected")]
    public async Task NaturalLanguageBoundary_RejectsSensitiveMaterial(
        string query,
        string expectedCode)
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);

        using var request = Request(
            "/api/v1/intelligence/search/plan",
            csrf,
            new { query });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(expectedCode, problem.GetProperty("code").GetString());

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.Empty(await database.IntelligenceRuns.ToListAsync());
        Assert.DoesNotContain(
            await database.AuditEvents.AsNoTracking().ToListAsync(),
            item => item.PayloadJson.Contains("fictional-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SummariesDiagnosticsAndReports_ExposeGroundingGapsAndNonExecutingProposals()
    {
        using var factory = new McopWebApplicationFactory("provider-unavailable");
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        var targetId = await SeedUserAsync(factory, fresh: false);

        var summary = await PostAsync<IntelligenceRunDto>(
            client,
            csrf,
            "/api/v1/intelligence/summaries",
            new { sourceType = "operations", windowDays = 30 },
            HttpStatusCode.Created);
        Assert.Equal("summary", summary.Kind);
        Assert.NotEmpty(summary.Sections);
        Assert.All(summary.Proposals, item => Assert.False(item.ExecutesAutomatically));

        var diagnostic = await PostAsync<IntelligenceRunDto>(
            client,
            csrf,
            "/api/v1/intelligence/diagnostics",
            new { scenarioCode = "sign-in", targetObjectId = targetId },
            HttpStatusCode.Created);
        Assert.Equal("diagnostic", diagnostic.Kind);
        Assert.Equal("medium", diagnostic.Uncertainty);
        Assert.Contains(diagnostic.EvidenceGaps, item =>
            item.Contains("stale", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(diagnostic.Sections.SelectMany(item => item.Facts), item =>
            item.Label == "graph provider" && item.Severity == "high");
        Assert.All(diagnostic.Proposals, item =>
        {
            Assert.False(item.ExecutesAutomatically);
            Assert.Null(item.ActionCode);
            Assert.Null(item.WorkflowCode);
        });

        var report = await PostAsync<IntelligenceRunDto>(
            client,
            csrf,
            "/api/v1/intelligence/reports",
            new
            {
                templateCode = "security-risk-brief",
                audience = "security",
                windowDays = 30
            },
            HttpStatusCode.Created);
        Assert.Equal("report", report.Kind);
        Assert.Equal("restricted", report.Classification);
        Assert.NotEmpty(report.Sections);
        Assert.All(report.Proposals, item => Assert.False(item.ExecutesAutomatically));

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.Equal(3, await database.IntelligenceRuns.CountAsync());
        Assert.All(
            await database.IntelligenceRuns.AsNoTracking().ToListAsync(),
            item =>
            {
                Assert.Equal(McopConstants.MockTenantId, item.TenantId);
                Assert.Equal(McopConstants.MockActorId, item.ActorId);
                Assert.Equal("succeeded", item.Status);
            });
    }

    [Fact]
    public async Task RunReads_AreTenantIsolatedAndOverviewDoesNotLeakForeignMetadata()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        _ = await SessionAsync(client);
        var foreignRunId = Guid.NewGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var foreignTenantId = Guid.NewGuid();
            var foreignActorId = Guid.NewGuid();
            database.Tenants.Add(new Tenant
            {
                Id = foreignTenantId,
                ExternalTenantId = "foreign-intelligence-tenant",
                DisplayName = "Foreign Intelligence Tenant",
                PrimaryDomain = "foreign-intelligence.invalid",
                Environment = "test",
                Mode = "read-only",
                Cloud = "global",
                CreatedAt = DateTimeOffset.UtcNow,
                ConcurrencyVersion = 1
            });
            database.PlatformUsers.Add(new PlatformUser
            {
                Id = foreignActorId,
                TenantId = foreignTenantId,
                DisplayName = "Foreign Actor",
                Email = "foreign@foreign-intelligence.invalid",
                DirectoryExternalId = "foreign-intelligence-actor",
                RolesJson = "[\"Auditor\"]"
            });
            database.IntelligenceRuns.Add(new IntelligenceRun
            {
                Id = foreignRunId,
                TenantId = foreignTenantId,
                ActorId = foreignActorId,
                Kind = "report",
                SchemaVersion = "mcop.intelligenceRun.v1",
                EngineMode = "localDeterministic",
                Status = "succeeded",
                InputHash = new string('a', 64),
                IntentJson = "{}",
                OutputJson = "{\"searchPlan\":null,\"sections\":[],\"evidenceGaps\":[],\"proposals\":[]}",
                GroundingJson = "[]",
                Classification = "restricted",
                Uncertainty = "high",
                ContentHash = new string('b', 64),
                SourceCount = 0,
                CorrelationId = "foreign-intelligence-correlation",
                RowVersion = 1,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RetainUntil = DateTimeOffset.UtcNow.AddDays(90)
            });
            await database.SaveChangesAsync();
        }

        using var response = await client.GetAsync($"/api/v1/intelligence/runs/{foreignRunId:D}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var overview = await client.GetFromJsonAsync<IntelligenceOverviewDto>(
            "/api/v1/intelligence",
            JsonOptions);
        Assert.DoesNotContain(overview!.RecentRuns, item => item.Id == foreignRunId);
        Assert.DoesNotContain(
            JsonSerializer.Serialize(overview, JsonOptions),
            "Foreign Intelligence Tenant",
            StringComparison.Ordinal);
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

    private static async Task<Guid> SeedUserAsync(
        McopWebApplicationFactory factory,
        bool fresh = true)
    {
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var id = DeterministicGuid.Create("mcop:intelligence-test:user");
        var existing = await database.ManagedObjects.SingleOrDefaultAsync(item => item.Id == id);
        if (existing is not null)
        {
            database.ManagedObjects.Remove(existing);
            await database.SaveChangesAsync();
        }
        var now = DateTimeOffset.UtcNow;
        database.ManagedObjects.Add(new ManagedObject
        {
            Id = id,
            TenantId = McopConstants.MockTenantId,
            ProviderCode = McopConstants.GraphProviderCode,
            ExternalId = "intelligence-test-user",
            ObjectType = "identity.user",
            DisplayName = "Intelligence Test User",
            CanonicalName = "intelligence.test@northwind.example",
            Status = "active",
            SourceOfAuthority = "microsoftGraph",
            Risk = "low",
            Health = "healthy",
            AccountEnabled = true,
            IsPrivileged = false,
            PropertiesJson = "{\"department\":\"Operations\"}",
            ProviderVersion = 1,
            InventoryVersion = 1,
            CollectionMethod = "intelligence-acceptance-fixture",
            CoverageJson = "{}",
            CollectedAt = fresh ? now : now.AddHours(-8),
            FreshUntil = fresh ? now.AddMinutes(30) : now.AddHours(-4)
        });
        await database.SaveChangesAsync();
        return id;
    }

    private static HttpRequestMessage Request(string path, string csrf, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        return request;
    }

    private static async Task<T> PostAsync<T>(
        HttpClient client,
        string csrf,
        string path,
        object body,
        HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var request = Request(path, csrf, body);
        using var response = await client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>(JsonOptions))!;
    }
}
