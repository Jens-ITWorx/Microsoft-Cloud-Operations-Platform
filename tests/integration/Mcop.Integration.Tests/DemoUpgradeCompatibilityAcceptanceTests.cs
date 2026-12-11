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

public sealed class DemoUpgradeCompatibilityAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task PersistedLegacyLiveDemoActor_IsRepairedOnRestartAndSettingsStayReadOnly()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"mcop-live-demo-upgrade-{Guid.NewGuid():N}.db");
        var demoConfiguration = new Dictionary<string, string?>
        {
            ["MCOP_ENABLE_DEMO"] = "true",
            ["MCOP_DEMO_SCALE"] = "1"
        };

        try
        {
            using (var initialFactory = new McopWebApplicationFactory(
                       "healthy",
                       databasePath,
                       autoBootstrapMock: false,
                       profile: "live",
                       configurationOverrides: demoConfiguration))
            {
                using var initialClient = LiveClient(initialFactory);
                using var setup = await initialClient.GetAsync("/api/v1/setup/status");
                setup.EnsureSuccessStatusCode();

                await using var scope = initialFactory.Services.CreateAsyncScope();
                var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
                Assert.Equal(
                    120,
                    await database.ManagedObjects.CountAsync(item =>
                        item.TenantId == McopConstants.MockTenantId
                        && item.ObjectType == "identity.user"
                        && item.DeletedAt == null));

                var legacyActor = await database.PlatformUsers.SingleAsync(item =>
                    item.Id == McopConstants.MockActorId
                    && item.TenantId == McopConstants.MockTenantId
                    && item.DirectoryExternalId == McopConstants.MockActorDirectoryExternalId);
                legacyActor.RolesJson = JsonSerializer.Serialize(
                    new[] { McopConstants.CloudAdministratorRole },
                    JsonOptions);
                await database.SaveChangesAsync();
            }

            using (var restartedFactory = new McopWebApplicationFactory(
                       "healthy",
                       databasePath,
                       autoBootstrapMock: false,
                       profile: "live",
                       configurationOverrides: demoConfiguration))
            using (var client = LiveClient(restartedFactory))
            {
                using (var login = await client.PostAsync("/api/v1/auth/demo/login", null))
                {
                    Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
                }

                using var sessionResponse = await client.GetAsync("/api/v1/session");
                sessionResponse.EnsureSuccessStatusCode();
                var session = await sessionResponse.Content.ReadFromJsonAsync<SessionContextDto>(JsonOptions);
                Assert.NotNull(session);
                Assert.True(session.Demo);
                Assert.Equal(
                    [
                        McopConstants.CloudAdministratorRole,
                        McopConstants.PlatformAdministratorRole
                    ],
                    session.Roles);
                Assert.Equal("read-only", session.Context.Mode);

                var tenancy = await client.GetFromJsonAsync<TenancyOverviewDto>(
                    "/api/v1/tenancy",
                    JsonOptions);
                Assert.NotNull(tenancy);
                var activeTenant = Assert.Single(tenancy.Tenants, item => item.Active);
                Assert.Equal(McopConstants.MockTenantId, activeTenant.TenantId);

                var csrf = Assert.Single(sessionResponse.Headers.GetValues("X-CSRF-Token"));
                using var updateRequest = new HttpRequestMessage(
                    HttpMethod.Put,
                    "/api/v1/tenancy/profile")
                {
                    Content = JsonContent.Create(
                        new TenantProfileUpdateDto(
                            "Demo must remain unchanged",
                            "production",
                            activeTenant.ProfileVersion,
                            "Een herstelde demoactor mag de demo nooit wijzigen."),
                        options: JsonOptions)
                };
                updateRequest.Headers.Add("X-CSRF-Token", csrf);
                using var updateResponse = await client.SendAsync(updateRequest);
                Assert.Equal(HttpStatusCode.Forbidden, updateResponse.StatusCode);
                var problem = await updateResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
                Assert.Equal("demo.readOnly", problem.GetProperty("code").GetString());

                await using var scope = restartedFactory.Services.CreateAsyncScope();
                var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
                var repairedActor = await database.PlatformUsers.AsNoTracking().SingleAsync(item =>
                    item.Id == McopConstants.MockActorId
                    && item.TenantId == McopConstants.MockTenantId
                    && item.DirectoryExternalId == McopConstants.MockActorDirectoryExternalId);
                var repairedRoles = JsonSerializer.Deserialize<string[]>(
                    repairedActor.RolesJson,
                    JsonOptions);
                Assert.NotNull(repairedRoles);
                Assert.Equal(
                    [
                        McopConstants.CloudAdministratorRole,
                        McopConstants.PlatformAdministratorRole
                    ],
                    repairedRoles);

                var unchangedTenant = await database.Tenants.AsNoTracking().SingleAsync(item =>
                    item.Id == McopConstants.MockTenantId);
                Assert.Equal(activeTenant.DisplayName, unchangedTenant.DisplayName);
                Assert.Equal(activeTenant.Environment, unchangedTenant.Environment);
                Assert.Equal(activeTenant.ProfileVersion, unchangedTenant.ConcurrencyVersion);

                var rolesBeforeRepeatSeed = repairedActor.RolesJson;
                await MockTenantSeeder.SeedAsync(database, "healthy", 1, CancellationToken.None);
                database.ChangeTracker.Clear();
                var actorAfterRepeatSeed = await database.PlatformUsers.AsNoTracking().SingleAsync(item =>
                    item.Id == McopConstants.MockActorId);
                Assert.Equal(rolesBeforeRepeatSeed, actorAfterRepeatSeed.RolesJson);
                Assert.Equal(
                    1,
                    await database.PlatformUsers.CountAsync(item => item.Id == McopConstants.MockActorId));
            }
        }
        finally
        {
            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }
        }
    }

    [Fact]
    public async Task Seeder_DoesNotElevateActorWhenCanonicalDirectoryIdentityDoesNotMatch()
    {
        using var factory = new McopWebApplicationFactory();
        _ = factory.CreateClient();

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var actor = await database.PlatformUsers.SingleAsync(item =>
            item.Id == McopConstants.MockActorId
            && item.TenantId == McopConstants.MockTenantId);
        actor.DirectoryExternalId = "non-canonical-demo-actor";
        actor.RolesJson = JsonSerializer.Serialize(
            new[] { McopConstants.AuditorRole },
            JsonOptions);
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();

        await MockTenantSeeder.SeedAsync(database, "healthy", 1, CancellationToken.None);
        database.ChangeTracker.Clear();

        var unchanged = await database.PlatformUsers.AsNoTracking().SingleAsync(item =>
            item.Id == McopConstants.MockActorId);
        Assert.Equal("non-canonical-demo-actor", unchanged.DirectoryExternalId);
        var unchangedRoles = JsonSerializer.Deserialize<string[]>(unchanged.RolesJson, JsonOptions);
        Assert.NotNull(unchangedRoles);
        Assert.Equal(
            [McopConstants.AuditorRole],
            unchangedRoles);
    }

    [Fact]
    public async Task LiveProfileDemo_RoutesMicrosoftProvidersToTenantBoundMocksAndRepairsHealth()
    {
        using var factory = new McopWebApplicationFactory(
            "healthy",
            autoBootstrapMock: false,
            profile: "live",
            configurationOverrides: new Dictionary<string, string?>
            {
                ["MCOP_ENABLE_DEMO"] = "true",
                ["MCOP_DEMO_SCALE"] = "2"
            });
        using var client = LiveClient(factory);
        using (var setup = await client.GetAsync("/api/v1/setup/status"))
        {
            setup.EnsureSuccessStatusCode();
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var providerCodes = new[]
        {
            McopConstants.GraphProviderCode,
            McopConstants.ExchangeProviderCode,
            McopConstants.AzureProviderCode
        };

        // Demo-provisioning en healthherstel gebeuren tijdens applicatiestart.
        // Een enkele read is een race: op een snelle in-memory testprovider is dat
        // werk toevallig al klaar, tegen een echte database niet altijd.
        var connections = await WaitForProvisionedProvidersAsync(database, providerCodes);
        foreach (var providerCode in providerCodes)
        {
            Assert.Equal("mock", connections[providerCode].AuthMode);
            Assert.Equal("connected", connections[providerCode].Status);
            Assert.NotNull(connections[providerCode].LastSuccessAt);
        }

        var registry = scope.ServiceProvider.GetRequiredService<IProviderRegistry>();
        foreach (var definition in registry.Definitions.Where(item =>
                     item.Code is McopConstants.GraphProviderCode
                         or McopConstants.ExchangeProviderCode
                         or McopConstants.AzureProviderCode))
        {
            Assert.DoesNotContain("-mock", definition.Version, StringComparison.Ordinal);
        }

        async Task<ProviderAdapterContext> ContextAsync(string providerCode)
        {
            var connection = connections[providerCode];
            var session = await database.ProviderSessions.AsNoTracking().FirstOrDefaultAsync(item =>
                item.ProviderConnectionId == connection.Id
                && (item.ActorId == null || item.ActorId == McopConstants.MockActorId));
            return new ProviderAdapterContext(
                McopConstants.MockTenantId,
                McopConstants.MockActorId,
                "itworx-tech-demo.example",
                connection,
                session);
        }

        var graph = Assert.IsAssignableFrom<ILicensingProviderAdapter>(
            registry.GetRequired(McopConstants.GraphProviderCode));
        var graphContext = await ContextAsync(McopConstants.GraphProviderCode);
        var graphDiagnostic = await graph.DiagnoseAsync(graphContext, CancellationToken.None);
        Assert.EndsWith("-mock", graphDiagnostic.Version, StringComparison.Ordinal);
        var users = await graph.GetInventoryPageAsync(
            graphContext,
            new ProviderInventoryRequest("full", McopConstants.DefaultInventoryScope, null, null, 1),
            CancellationToken.None);
        Assert.Null(users.Error);
        Assert.NotEmpty(users.Items);
        var licenses = await graph.GetLicenseInventoryPageAsync(
            graphContext,
            new ProviderInventoryRequest("full", McopConstants.LicenseInventoryScope, null, null, 1),
            CancellationToken.None);
        Assert.Null(licenses.Error);
        Assert.NotEmpty(licenses.Skus);

        var exchange = Assert.IsAssignableFrom<IExchangeProviderAdapter>(
            registry.GetRequired(McopConstants.ExchangeProviderCode));
        var exchangeContext = await ContextAsync(McopConstants.ExchangeProviderCode);
        var exchangeDiagnostic = await exchange.DiagnoseAsync(exchangeContext, CancellationToken.None);
        Assert.EndsWith("-mock", exchangeDiagnostic.Version, StringComparison.Ordinal);
        var mailboxes = await exchange.GetInventoryPageAsync(
            exchangeContext,
            new ProviderInventoryRequest("full", McopConstants.MailboxInventoryScope, null, null, 1),
            CancellationToken.None);
        Assert.Null(mailboxes.Error);
        Assert.NotEmpty(mailboxes.Items);

        var azure = Assert.IsAssignableFrom<IAzureProviderAdapter>(
            registry.GetRequired(McopConstants.AzureProviderCode));
        var azureContext = await ContextAsync(McopConstants.AzureProviderCode);
        var azureDiagnostic = await azure.DiagnoseAsync(azureContext, CancellationToken.None);
        Assert.EndsWith("-mock", azureDiagnostic.Version, StringComparison.Ordinal);
        var resources = await azure.GetInventoryPageAsync(
            azureContext,
            new ProviderInventoryRequest("full", McopConstants.AzureInventoryScope, null, null, 1),
            CancellationToken.None);
        Assert.Null(resources.Error);
        Assert.NotEmpty(resources.Items);

        var failedRun = new InventorySyncRun
        {
            Id = Guid.NewGuid(),
            TenantId = McopConstants.MockTenantId,
            ProviderCode = McopConstants.GraphProviderCode,
            Scope = McopConstants.LicenseInventoryScope,
            Mode = "full",
            Status = "failed",
            RequestedBy = McopConstants.MockActorId,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-9),
            CountsJson = "{}",
            ErrorsJson = "[]",
            CorrelationId = "demo-bootstrap-legacy",
            Attempt = 1
        };
        database.InventorySyncRuns.Add(failedRun);
        var graphConnection = await database.ProviderConnections.SingleAsync(item =>
            item.TenantId == McopConstants.MockTenantId
            && item.ProviderCode == McopConstants.GraphProviderCode);
        var legacyScopeHealth = await database.ProviderInventoryScopeHealth.SingleAsync(item =>
            item.TenantId == McopConstants.MockTenantId
            && item.ProviderConnectionId == graphConnection.Id
            && item.Scope == McopConstants.LicenseInventoryScope);
        legacyScopeHealth.HealthStatus = "attention";
        legacyScopeHealth.DiagnosticsJson = "{\"reason\":\"legacy-demo-bootstrap-failure\"}";
        legacyScopeHealth.LastRunId = failedRun.Id;
        legacyScopeHealth.LastCheckedAt = DateTimeOffset.UtcNow.AddMinutes(-9);
        legacyScopeHealth.LastSuccessAt = null;
        legacyScopeHealth.LastFailureAt = DateTimeOffset.UtcNow.AddMinutes(-9);
        legacyScopeHealth.RowVersion++;
        await database.SaveChangesAsync();

        await MockTenantSeeder.SeedAsync(database, "healthy", 2, CancellationToken.None);
        database.ChangeTracker.Clear();
        Assert.True(await database.InventorySyncRuns.AsNoTracking().AnyAsync(item =>
            item.TenantId == McopConstants.MockTenantId
            && item.Status == "failed"
            && item.CorrelationId.StartsWith("demo-bootstrap-")));
        var reconciledHealth = await database.ProviderInventoryScopeHealth.AsNoTracking().SingleAsync(item =>
            item.TenantId == McopConstants.MockTenantId
            && item.ProviderConnectionId == graphConnection.Id
            && item.Scope == McopConstants.LicenseInventoryScope);
        Assert.Equal("healthy", reconciledHealth.HealthStatus);
        Assert.Null(reconciledHealth.LastFailureAt);
        Assert.NotEqual(failedRun.Id, reconciledHealth.LastRunId);
        Assert.True(await database.InventorySyncRuns.AsNoTracking().AnyAsync(item =>
            item.Id == reconciledHealth.LastRunId
            && item.Status == "succeeded"
            && item.CorrelationId == "demo-seed-reconciliation-license-inventory"));
    }

    private static HttpClient LiveClient(McopWebApplicationFactory factory) =>
        factory.CreateClient(
            new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost")
            });

    /// <summary>
    /// Wacht begrensd tot de opstartprovisionering klaar is: providerverbindingen
    /// op connected, én de bijbehorende inventory-scope-health aanwezig. Die
    /// laatste rijen worden ná de verbindingen geschreven, dus alleen op de
    /// verbindingen wachten laat een race open die de test verderop laat vallen
    /// op een SingleAsync zonder rijen.
    /// </summary>
    private static async Task<Dictionary<string, ProviderConnection>> WaitForProvisionedProvidersAsync(
        McopDbContext database,
        IReadOnlyList<string> providerCodes)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            // Lees ongetrackt om de wachtlus geen verouderde first-level cache te
            // laten hergebruiken, en lever daarna de getrackte stand op zodat de
            // rest van de test met dezelfde entiteiten werkt als voorheen.
            database.ChangeTracker.Clear();
            var probe = await database.ProviderConnections.AsNoTracking()
                .Where(item => item.TenantId == McopConstants.MockTenantId)
                .ToListAsync();
            var connected = providerCodes
                .Select(code => probe.SingleOrDefault(item => item.ProviderCode == code))
                .ToArray();
            var ready = connected.All(item => item is { Status: "connected", LastSuccessAt: not null })
                && await database.ProviderSessions.AsNoTracking().AnyAsync()
                && await ScopeHealthProvisionedAsync(database, probe);
            if (ready || DateTimeOffset.UtcNow >= deadline)
            {
                database.ChangeTracker.Clear();
                return await database.ProviderConnections
                    .Where(item => item.TenantId == McopConstants.MockTenantId)
                    .ToDictionaryAsync(item => item.ProviderCode, StringComparer.Ordinal);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }
    }

    /// <summary>
    /// De licentie-inventoryscope van de Graph-verbinding is de laatste rij die
    /// de opstartprovisionering schrijft; is die er, dan is de rest er ook.
    /// </summary>
    private static async Task<bool> ScopeHealthProvisionedAsync(
        McopDbContext database,
        IReadOnlyList<ProviderConnection> connections)
    {
        var graph = connections.SingleOrDefault(item =>
            item.ProviderCode == McopConstants.GraphProviderCode);
        return graph is not null
            && await database.ProviderInventoryScopeHealth.AsNoTracking().AnyAsync(item =>
                item.TenantId == McopConstants.MockTenantId
                && item.ProviderConnectionId == graph.Id
                && item.Scope == McopConstants.LicenseInventoryScope);
    }

}
