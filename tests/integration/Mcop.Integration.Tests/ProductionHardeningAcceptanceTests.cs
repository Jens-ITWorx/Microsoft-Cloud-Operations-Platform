using System.Net;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Text.Json;
using Mcop.Application;
using Mcop.Api;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Routing;
using Xunit.Abstractions;

namespace Mcop.Integration.Tests;

public sealed class ProductionHardeningAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ITestOutputHelper output;

    public ProductionHardeningAcceptanceTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task BuildInformation_IsAuthenticatedTraceableAndSchemaAware()
    {
        using var factory = new McopWebApplicationFactory("healthy");
        using var client = factory.CreateClient();

        var build = await client.GetFromJsonAsync<BuildInformationDto>(
            "/api/v1/platform/build-information",
            JsonOptions);

        Assert.NotNull(build);
        Assert.Equal("2.0.0-rc.10", build.ProductVersion);
        Assert.StartsWith("2.0.0-rc.10", build.InformationalVersion, StringComparison.Ordinal);
        Assert.Equal("development", build.CommitSha);
        Assert.Equal("2.1.0", build.SpecificationVersion);
        Assert.NotNull(build.DatabaseMigration);
        Assert.Contains(".NET", build.Runtime, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryUnsafePublicApiRoute_HasAnExplicitDemoClassification()
    {
        using var factory = new McopWebApplicationFactory("healthy");
        _ = factory.CreateClient();
        var unsafeMethods = new HashSet<string>(
            ["POST", "PUT", "PATCH", "DELETE"],
            StringComparer.OrdinalIgnoreCase);
        var routes = factory.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith(
                "/api/v1",
                StringComparison.OrdinalIgnoreCase) is true)
            .Where(endpoint => endpoint.Metadata
                .GetMetadata<HttpMethodMetadata>()?
                .HttpMethods.Any(unsafeMethods.Contains) is true)
            .ToArray();

        Assert.NotEmpty(routes);
        var classifications = routes.Select(endpoint =>
        {
            var classification = endpoint.Metadata
                .GetMetadata<DemoMutationClassificationMetadata>();
            Assert.True(
                classification is not null,
                $"Unsafe route {endpoint.RoutePattern.RawText} has no demo mutation classification.");
            Assert.False(string.IsNullOrWhiteSpace(classification!.Reason));
            return classification;
        }).ToArray();
        Assert.Contains(classifications, item => item.Allowed);
        Assert.Contains(classifications, item => !item.Allowed);
    }

    [Fact]
    public async Task AtSetup001_FirstRunMockWizard_IsPersistentReadOnlyAndRecoverableAfterRestart()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"mcop-first-run-{Guid.NewGuid():N}.db");
        const string password = "Release-Only-Mock!2026";
        try
        {
            using (var factory = new McopWebApplicationFactory(
                       "healthy",
                       databasePath,
                       autoBootstrapMock: false))
            using (var client = factory.CreateClient())
            {
                var initial = await client.GetFromJsonAsync<SetupStatusDto>(
                    "/api/v1/setup/status",
                    JsonOptions);
                Assert.NotNull(initial);
                Assert.Equal("notBootstrapped", initial.State);
                Assert.Equal("bootstrap-admin", initial.NextStep);
                Assert.Equal("mock", initial.Profile);
                Assert.False(initial.BootstrapTokenRequired);
                Assert.False(initial.PlatformOidcConfigured);

                var unauthorized = await client.GetAsync("/api/v1/session");
                Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

                var weak = await client.PostAsJsonAsync(
                    "/api/v1/setup/bootstrap-admin",
                    new BootstrapAdminRequestDto(
                        "Release Administrator",
                        "release.admin@northwind.example",
                        "too-short",
                        null),
                    JsonOptions);
                Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);

                var bootstrap = await client.PostAsJsonAsync(
                    "/api/v1/setup/bootstrap-admin",
                    new BootstrapAdminRequestDto(
                        "Release Administrator",
                        "release.admin@northwind.example",
                        password,
                        null),
                    JsonOptions);
                Assert.Equal(HttpStatusCode.Created, bootstrap.StatusCode);
                var csrf = Assert.Single(bootstrap.Headers.GetValues("X-CSRF-Token"));
                var session = await bootstrap.Content.ReadFromJsonAsync<SessionContextDto>(JsonOptions);
                Assert.NotNull(session);
                Assert.Contains("Platform Administrator", session.Roles);
                Assert.Equal("read-only", session.Context.Mode);

                using var duplicateRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    "/api/v1/setup/bootstrap-admin")
                {
                    Content = JsonContent.Create(
                        new BootstrapAdminRequestDto(
                            "Andere Administrator",
                            "other.admin@northwind.example",
                            "Another-Strong-Mock!2026",
                            null),
                        options: JsonOptions)
                };
                duplicateRequest.Headers.Add("X-CSRF-Token", csrf);
                var duplicate = await client.SendAsync(duplicateRequest);
                Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

                using var tenantRequest = new HttpRequestMessage(
                    HttpMethod.Put,
                    "/api/v1/setup/tenant")
                {
                    Content = JsonContent.Create(
                        new TenantProfileInputDto(
                            "northwind-cloud-lab.example",
                            "Northwind Cloud Lab",
                            "northwind.example",
                            "sandbox",
                            "public",
                            "nl-BE",
                            "Europe/Brussels",
                            "http://localhost:3000",
                            "read-only",
                            90,
                            30),
                        options: JsonOptions)
                };
                tenantRequest.Headers.Add("X-CSRF-Token", csrf);
                tenantRequest.Headers.Add("Idempotency-Key", $"setup-tenant-{Guid.NewGuid():N}");
                var configured = await client.SendAsync(tenantRequest);
                Assert.Equal(HttpStatusCode.OK, configured.StatusCode);
                var tenant = await configured.Content.ReadFromJsonAsync<TenantContextDto>(JsonOptions);
                Assert.NotNull(tenant);
                Assert.Equal("read-only", tenant.Mode);
                Assert.Equal("ITWorx.tech Demo", tenant.DisplayName);

                using var completeRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    "/api/v1/setup/complete");
                completeRequest.Headers.Add("X-CSRF-Token", csrf);
                completeRequest.Headers.Add("Idempotency-Key", $"setup-complete-{Guid.NewGuid():N}");
                var complete = await client.SendAsync(completeRequest);
                Assert.Equal(HttpStatusCode.Accepted, complete.StatusCode);
                var operation = await complete.Content.ReadFromJsonAsync<OperationReferenceDto>(JsonOptions);
                Assert.NotNull(operation);

                SetupStatusDto? final = null;
                for (var attempt = 0; attempt < 80; attempt++)
                {
                    final = await client.GetFromJsonAsync<SetupStatusDto>(
                        "/api/v1/setup/status",
                        JsonOptions);
                    if (final?.State == "complete")
                    {
                        break;
                    }

                    await Task.Delay(100);
                }

                Assert.NotNull(final);
                Assert.Equal("complete", final.State);
                Assert.Equal(operation.Id, final.InitialSyncRunId);
                Assert.Contains("inventory", final.CompletedSteps);

                using var scope = factory.Services.CreateScope();
                var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
                var credential = await database.LocalPlatformCredentials.AsNoTracking().SingleAsync();
                Assert.DoesNotContain(password, credential.PasswordHash, StringComparison.Ordinal);
                Assert.StartsWith("pbkdf2-sha512$", credential.PasswordHash, StringComparison.Ordinal);
                Assert.True(await database.AuditEvents.AnyAsync(
                    item => item.EventType == "SetupCompleted"));
                Assert.Equal(
                    "read-only",
                    await database.Tenants
                        .Where(item => item.Id == McopConstants.MockTenantId)
                        .Select(item => item.Mode)
                        .SingleAsync());
            }

            using (var restartedFactory = new McopWebApplicationFactory(
                       "healthy",
                       databasePath,
                       autoBootstrapMock: false))
            using (var restartedClient = restartedFactory.CreateClient())
            {
                var persisted = await restartedClient.GetFromJsonAsync<SetupStatusDto>(
                    "/api/v1/setup/status",
                    JsonOptions);
                Assert.NotNull(persisted);
                Assert.Equal("complete", persisted.State);

                var recovery = await restartedClient.PostAsJsonAsync(
                    "/api/v1/auth/recovery/login",
                    new RecoveryLoginRequestDto(
                        "release.admin@northwind.example",
                        password),
                    JsonOptions);
                Assert.Equal(HttpStatusCode.NoContent, recovery.StatusCode);
                var restoredSession = await restartedClient.GetFromJsonAsync<SessionContextDto>(
                    "/api/v1/session",
                    JsonOptions);
                Assert.NotNull(restoredSession);
                Assert.Equal("Release Administrator", restoredSession.Actor.DisplayName);
                Assert.Equal("read-only", restoredSession.Context.Mode);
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
    public async Task WorkerRegistration_BeforeFirstRun_WaitsForTenantAndAssignsOnHeartbeat()
    {
        using var factory = new McopWebApplicationFactory(
            "healthy",
            databasePath: null,
            autoBootstrapMock: false);
        using var client = factory.CreateClient();
        using var workerClient = factory.CreateClient(
            new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
            {
                HandleCookies = false
            });
        var worker = new SignedWorkerClient(
            workerClient,
            McopWebApplicationFactory.WorkerSecret,
            $"first-run-worker-{Guid.NewGuid():N}");

        await worker.RegisterAsync();
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            Assert.Empty(await database.WorkerTenantAssignments.AsNoTracking().ToListAsync());
        }

        var bootstrap = await client.PostAsJsonAsync(
            "/api/v1/setup/bootstrap-admin",
            new BootstrapAdminRequestDto(
                "Release Administrator",
                "release.admin@northwind.example",
                "Release-Only-Mock!2026",
                null),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Created, bootstrap.StatusCode);

        using (var tenantScope = factory.Services.CreateScope())
        {
            var tenantDatabase = tenantScope.ServiceProvider.GetRequiredService<McopDbContext>();
            Assert.Equal(
                McopConstants.MockTenantId,
                await tenantDatabase.Tenants
                    .AsNoTracking()
                    .Select(item => item.Id)
                    .SingleAsync());
        }

        await worker.HeartbeatAsync();
        using var assignedScope = factory.Services.CreateScope();
        var assignedDatabase = assignedScope.ServiceProvider.GetRequiredService<McopDbContext>();
        var assignment = await assignedDatabase.WorkerTenantAssignments
            .AsNoTracking()
            .SingleAsync();
        Assert.Equal(McopConstants.MockTenantId, assignment.TenantId);
        Assert.Equal("mock", assignment.ProviderCode);
        Assert.True(assignment.Active);
    }

    [Fact]
    public async Task SetupStatus_IsAnonymousButEveryOtherSetupWriteFailsClosed()
    {
        using var factory = new McopWebApplicationFactory(
            "healthy",
            databasePath: null,
            autoBootstrapMock: false);
        using var client = factory.CreateClient();

        var status = await client.GetAsync("/api/v1/setup/status");
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal("no-store", status.Headers.CacheControl?.ToString());
        Assert.True(status.Headers.Contains("Content-Security-Policy"));
        Assert.Equal("nosniff", Assert.Single(status.Headers.GetValues("X-Content-Type-Options")));

        var configure = await client.PutAsJsonAsync(
            "/api/v1/setup/tenant",
            new TenantProfileInputDto(
                "forbidden.example",
                "Forbidden",
                "forbidden.example",
                "sandbox",
                "public",
                "nl-BE",
                "Europe/Brussels",
                "http://localhost:3000",
                "read-only",
                90,
                30),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, configure.StatusCode);

        var complete = await client.PostAsync("/api/v1/setup/complete", null);
        Assert.Equal(HttpStatusCode.Unauthorized, complete.StatusCode);

        using var rejectedHost = new HttpRequestMessage(HttpMethod.Get, "/api/v1/setup/status");
        rejectedHost.Headers.Host = "unexpected.example";
        var hostResponse = await client.SendAsync(rejectedHost);
        Assert.Equal(HttpStatusCode.BadRequest, hostResponse.StatusCode);
        Assert.DoesNotContain(
            "Northwind",
            await hostResponse.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProductionBootstrap_RequiresOneTimeTokenAndIssuesHardenedCookie()
    {
        var tokenFile = Path.Combine(
            Path.GetTempPath(),
            $"mcop-bootstrap-token-{Guid.NewGuid():N}");
        var token = Convert.ToHexString(Guid.NewGuid().ToByteArray())
            + Convert.ToHexString(Guid.NewGuid().ToByteArray());
        await File.WriteAllTextAsync(tokenFile, token);
        try
        {
            using var factory = new McopWebApplicationFactory(
                "healthy",
                autoBootstrapMock: false,
                profile: "live",
                bootstrapTokenFile: tokenFile);
            using var client = factory.CreateClient(
                new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
                {
                    BaseAddress = new Uri("https://localhost")
                });
            var status = await client.GetFromJsonAsync<SetupStatusDto>(
                "/api/v1/setup/status",
                JsonOptions);
            Assert.NotNull(status);
            Assert.True(status.BootstrapTokenRequired);
            Assert.False(status.PlatformOidcConfigured);
            var request = new BootstrapAdminRequestDto(
                "Production Recovery Administrator",
                "recovery.admin@example.test",
                "MCOP-Deployment!938475",
                null);

            var missingToken = await client.PostAsJsonAsync(
                "/api/v1/setup/bootstrap-admin",
                request,
                JsonOptions);
            var missingBody = await missingToken.Content.ReadAsStringAsync();
            Assert.True(
                missingToken.StatusCode == HttpStatusCode.Forbidden,
                $"Expected 403, received {(int)missingToken.StatusCode}: {missingBody}");

            using var invalidRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/api/v1/setup/bootstrap-admin")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            };
            invalidRequest.Headers.Add(
                "X-MCOP-Bootstrap-Token",
                new string('0', 64));
            var invalidToken = await client.SendAsync(invalidRequest);
            Assert.Equal(HttpStatusCode.Forbidden, invalidToken.StatusCode);

            using var validRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/api/v1/setup/bootstrap-admin")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            };
            validRequest.Headers.Add("X-MCOP-Bootstrap-Token", token);
            var accepted = await client.SendAsync(validRequest);
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
            var cookie = Assert.Single(accepted.Headers.GetValues("Set-Cookie"));
            Assert.Contains("__Host-mcop-session=", cookie, StringComparison.Ordinal);
            Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
            var csrf = Assert.Single(accepted.Headers.GetValues("X-CSRF-Token"));

            using var duplicateRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/api/v1/setup/bootstrap-admin")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            };
            duplicateRequest.Headers.Add("X-MCOP-Bootstrap-Token", token);
            duplicateRequest.Headers.Add("X-CSRF-Token", csrf);
            var duplicate = await client.SendAsync(duplicateRequest);
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task LiveFirstRun_SeedsAndRepairsPersistentProviderFoundation()
    {
        var tokenFile = Path.Combine(
            Path.GetTempPath(),
            $"mcop-live-provider-bootstrap-{Guid.NewGuid():N}");
        var token = Convert.ToHexString(Guid.NewGuid().ToByteArray())
            + Convert.ToHexString(Guid.NewGuid().ToByteArray());
        await File.WriteAllTextAsync(tokenFile, token);
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<McopDbContext>()
                .UseSqlite(connection)
                .Options;
            await using var database = new McopDbContext(options);
            await database.Database.EnsureCreatedAsync();
            await PlatformSetupService.EnsureSetupStateAsync(
                database,
                "live",
                autoBootstrapMock: false,
                CancellationToken.None);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["MCOP_PROFILE"] = "live",
                    ["MCOP_BOOTSTRAP_TOKEN_FILE"] = tokenFile,
                    ["MCOP_PUBLIC_ORIGIN"] = "https://localhost",
                    ["MCOP_PLATFORM_OIDC_INITIAL_OPERATOR_EMAIL"] =
                        "live.operator@example.test",
                    ["MCOP_PLATFORM_OIDC_INITIAL_OPERATOR_DISPLAY_NAME"] =
                        "Live OIDC Operator"
                })
                .Build();
            var service = new PlatformSetupService(
                database,
                configuration,
                new SetupProviderRegistry(),
                new NoOpCapabilityRefreshService(),
                new SystemClock());
            var (session, actorId, tenantId) = await service.BootstrapAdminAsync(
                new BootstrapAdminRequestDto(
                    "Live Recovery Administrator",
                    "live.recovery@example.test",
                    "MCOP-Live-Provider!938475",
                    null),
                token,
                $"live-bootstrap-{Guid.NewGuid():N}",
                CancellationToken.None);
            var actor = new ActorContext(
                actorId,
                $"local-bootstrap:{actorId:D}",
                session.Actor.DisplayName,
                session.Actor.Email,
                session.Roles);
            await service.ConfigureTenantAsync(
                new TenantProfileInputDto(
                    "11111111-2222-3333-4444-555555555555",
                    "Live Pilot Tenant",
                    "example.test",
                    "test",
                    "public",
                    "nl-BE",
                    "Europe/Brussels",
                    "https://localhost",
                    "read-only",
                    90,
                    30),
                actor,
                $"live-tenant-{Guid.NewGuid():N}",
                CancellationToken.None);

            var providers = await database.ProviderConnections
                .AsNoTracking()
                .Where(item => item.TenantId == tenantId)
                .OrderBy(item => item.ProviderCode)
                .ToListAsync();
            Assert.Equal(5, providers.Count);
            Assert.Equal(
                ["azure", "exchange", "graph", "hybridad", "mock"],
                providers.Select(item => item.ProviderCode).ToArray());
            Assert.All(providers, item => Assert.Equal("notConfigured", item.Status));
            var graph = providers.Single(item => item.ProviderCode == McopConstants.GraphProviderCode);
            Assert.Equal("delegated", graph.AuthMode);
            Assert.DoesNotContain("token", graph.ConfigurationJson, StringComparison.OrdinalIgnoreCase);

            database.ProviderConnections.Remove(
                await database.ProviderConnections.SingleAsync(
                    item => item.TenantId == tenantId
                        && item.ProviderCode == McopConstants.GraphProviderCode));
            await database.SaveChangesAsync();

            var resumed = await service.GetStatusAsync(CancellationToken.None);
            Assert.Equal("tenantConfigured", resumed.State);

            var repaired = await database.ProviderConnections
                .AsNoTracking()
                .SingleAsync(item =>
                    item.TenantId == tenantId
                    && item.ProviderCode == McopConstants.GraphProviderCode);
            Assert.Equal(
                DeterministicGuid.Create(
                    $"mcop:provider-connection:{tenantId:D}:{McopConstants.GraphProviderCode}"),
                repaired.Id);
            Assert.Equal("delegated", repaired.AuthMode);
            Assert.Equal("notConfigured", repaired.Status);

            var setupState = await database.PlatformSetupStates.SingleAsync(
                item => item.Id == PlatformSetupService.SetupStateId);
            setupState.State = "complete";
            setupState.CompletedAt = DateTimeOffset.UtcNow;
            setupState.UpdatedAt = setupState.CompletedAt.Value;
            setupState.RowVersion++;
            await database.SaveChangesAsync();

            var rejected = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.ResolveOidcUserAsync(
                    "11111111-2222-3333-4444-555555555555",
                    "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                    "not.allowed@example.test",
                    CancellationToken.None));
            Assert.Equal("auth.userNotProvisioned", rejected.Code);

            var oidcOperator = await service.ResolveOidcUserAsync(
                "11111111-2222-3333-4444-555555555555",
                "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                "live.operator@example.test",
                CancellationToken.None);
            Assert.Equal("Live OIDC Operator", oidcOperator.DisplayName);
            var oidcRoles = JsonSerializer.Deserialize<string[]>(
                oidcOperator.RolesJson,
                JsonOptions);
            Assert.NotNull(oidcRoles);
            Assert.Equal(["Platform Administrator", "Cloud Administrator"], oidcRoles);
            Assert.True(await database.TenantAccessGrants.AnyAsync(item =>
                item.ActorId == oidcOperator.Id
                && item.TenantId == tenantId
                && item.Status == "active"));
            var provisioningAudit = await database.AuditEvents
                .AsNoTracking()
                .SingleAsync(item => item.EventType == "PlatformOidcOperatorProvisioned");
            Assert.Equal(oidcOperator.Id.ToString("D"), provisioningAudit.TargetId);
            Assert.DoesNotContain(
                "live.operator",
                provisioningAudit.PayloadJson,
                StringComparison.OrdinalIgnoreCase);
            var oidcSetupState = await database.PlatformSetupStates
                .AsNoTracking()
                .SingleAsync(item => item.Id == PlatformSetupService.SetupStateId);
            Assert.Equal("entra-oidc", oidcSetupState.AuthenticationMode);
            Assert.Equal(
                1,
                await database.AuditEvents.CountAsync(
                    item => item.EventType == "PlatformAuthenticationModeChanged"));

            var resumedOidcOperator = await service.ResolveOidcUserAsync(
                "11111111-2222-3333-4444-555555555555",
                "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                "renamed.operator@example.test",
                CancellationToken.None);
            Assert.Equal(oidcOperator.Id, resumedOidcOperator.Id);
            Assert.Equal(
                "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                resumedOidcOperator.DirectoryExternalId);
            Assert.Equal("live.operator@example.test", resumedOidcOperator.Email);

            oidcOperator.RolesJson = JsonSerializer.Serialize(
                new[] { McopConstants.CloudAdministratorRole },
                JsonOptions);
            var initialGrant = await database.TenantAccessGrants.SingleAsync(item =>
                item.ActorId == oidcOperator.Id
                && item.TenantId == tenantId
                && item.RelationshipReference == $"oidc-initial:{tenantId:D}");
            initialGrant.Status = "revoked";
            await database.SaveChangesAsync();

            var inactiveGrantLogin = await service.ResolveOidcUserAsync(
                "11111111-2222-3333-4444-555555555555",
                "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                "live.operator@example.test",
                CancellationToken.None);
            var inactiveGrantRoles = JsonSerializer.Deserialize<string[]>(
                inactiveGrantLogin.RolesJson,
                JsonOptions);
            Assert.NotNull(inactiveGrantRoles);
            Assert.Equal([McopConstants.CloudAdministratorRole], inactiveGrantRoles);
            Assert.Equal(
                0,
                await database.AuditEvents.CountAsync(
                    item => item.EventType == "PlatformOidcOperatorRolesUpgraded"));

            initialGrant.Status = "active";
            await database.SaveChangesAsync();
            var mismatchedOperatorConfiguration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["MCOP_PLATFORM_OIDC_INITIAL_OPERATOR_EMAIL"] =
                        "different.operator@example.test",
                    ["MCOP_PLATFORM_OIDC_INITIAL_OPERATOR_DISPLAY_NAME"] =
                        "Different OIDC Operator"
                })
                .Build();
            var mismatchedOperatorService = new PlatformSetupService(
                database,
                mismatchedOperatorConfiguration,
                new SetupProviderRegistry(),
                new NoOpCapabilityRefreshService(),
                new SystemClock());
            var mismatchedConfigurationLogin = await mismatchedOperatorService.ResolveOidcUserAsync(
                "11111111-2222-3333-4444-555555555555",
                "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                "live.operator@example.test",
                CancellationToken.None);
            var mismatchedConfigurationRoles = JsonSerializer.Deserialize<string[]>(
                mismatchedConfigurationLogin.RolesJson,
                JsonOptions);
            Assert.NotNull(mismatchedConfigurationRoles);
            Assert.Equal([McopConstants.CloudAdministratorRole], mismatchedConfigurationRoles);

            var upgradedLegacyOperator = await service.ResolveOidcUserAsync(
                "11111111-2222-3333-4444-555555555555",
                "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                "renamed.operator@example.test",
                CancellationToken.None);
            var upgradedLegacyRoles = JsonSerializer.Deserialize<string[]>(
                upgradedLegacyOperator.RolesJson,
                JsonOptions);
            Assert.NotNull(upgradedLegacyRoles);
            Assert.Equal(
                [McopConstants.PlatformAdministratorRole, McopConstants.CloudAdministratorRole],
                upgradedLegacyRoles);
            _ = await service.ResolveOidcUserAsync(
                "11111111-2222-3333-4444-555555555555",
                "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                "renamed.operator@example.test",
                CancellationToken.None);
            Assert.Equal(
                1,
                await database.AuditEvents.CountAsync(
                    item => item.EventType == "PlatformOidcOperatorRolesUpgraded"));

            var rejectedEmailRebind = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.ResolveOidcUserAsync(
                    "11111111-2222-3333-4444-555555555555",
                    "ffffffff-1111-2222-3333-444444444444",
                    "live.operator@example.test",
                    CancellationToken.None));
            Assert.Equal("auth.identityMismatch", rejectedEmailRebind.Code);
            Assert.Equal(
                "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                (await database.PlatformUsers.SingleAsync(
                    item => item.Id == oidcOperator.Id)).DirectoryExternalId);
            Assert.Equal(
                1,
                await database.AuditEvents.CountAsync(
                    item => item.EventType == "PlatformOidcOperatorProvisioned"));
            Assert.Equal(
                1,
                await database.AuditEvents.CountAsync(
                    item => item.EventType == "PlatformAuthenticationModeChanged"));
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    private sealed class SetupProviderRegistry : IProviderRegistry
    {
        public IReadOnlyList<ProviderDefinition> Definitions { get; } =
        [
            new("mock", "Mock Lab", "m2.mock.v1", false, true, false),
            new("graph", "Microsoft Graph", "v1.0-rest", true, true, false),
            new("exchange", "Exchange Online", "ExchangeOnlineManagement/3.11.1", true, true, false),
            new("azure", "Azure", "resource-graph/2024-04-01", true, true, false),
            new("hybridad", "Hybrid Active Directory", "hybrid-contract/1.0", false, true, false)
        ];

        public IProviderAdapter GetRequired(string providerCode) =>
            throw new NotSupportedException($"Provider {providerCode} is not invoked by this setup test.");
    }

    private sealed class NoOpCapabilityRefreshService : ICapabilityRefreshService
    {
        public Task<IReadOnlyList<CapabilityEvidence>> RefreshAsync(
            Guid tenantId,
            Guid actorId,
            IReadOnlyList<string> platformRoles,
            string mode,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CapabilityEvidence>>([]);
    }

    [Fact]
    public async Task ReleaseMockProfile_StillRequiresDeploymentToken()
    {
        var tokenFile = Path.Combine(
            Path.GetTempPath(),
            $"mcop-mock-bootstrap-token-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(tokenFile, new string('a', 64));
        try
        {
            using var factory = new McopWebApplicationFactory(
                "healthy",
                autoBootstrapMock: false,
                profile: "mock",
                bootstrapTokenFile: tokenFile,
                requireBootstrapToken: true);
            using var client = factory.CreateClient();
            var status = await client.GetFromJsonAsync<SetupStatusDto>(
                "/api/v1/setup/status",
                JsonOptions);
            Assert.NotNull(status);
            Assert.Equal("mock", status.Profile);
            Assert.True(status.BootstrapTokenRequired);

            var rejected = await client.PostAsJsonAsync(
                "/api/v1/setup/bootstrap-admin",
                new BootstrapAdminRequestDto(
                    "Release Mock Administrator",
                    "release.mock@example.test",
                    "Mock-Deployment!938475",
                    null),
                JsonOptions);
            Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task ExplicitEnterpriseDemo_IsAnonymousScaledAndStrictlyReadOnly()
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
        using var client = factory.CreateClient(
            new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost")
            });

        var status = await client.GetFromJsonAsync<SetupStatusDto>(
            "/api/v1/setup/status",
            JsonOptions);
        Assert.NotNull(status);
        Assert.True(status.DemoAvailable);

        int managedObjectsBeforeLogin;
        var expiredDemoSessionId = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            managedObjectsBeforeLogin = await database.ManagedObjects.CountAsync();
            database.PlatformSessions.Add(new PlatformSessionRecord
            {
                Id = expiredDemoSessionId,
                ActorId = McopConstants.MockActorId,
                TenantId = McopConstants.MockTenantId,
                AuthenticationMethod = "demo",
                SessionHash = new string('e', 64),
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                LastSeenAt = DateTimeOffset.UtcNow.AddDays(-2),
                IdleExpiresAt = DateTimeOffset.UtcNow.AddDays(-1),
                AbsoluteExpiresAt = DateTimeOffset.UtcNow.AddDays(-1),
                TenantContextVersion = 1
            });
            await database.SaveChangesAsync();
        }

        using var login = await client.PostAsync("/api/v1/auth/demo/login", null);
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            Assert.Equal(managedObjectsBeforeLogin, await database.ManagedObjects.CountAsync());
            Assert.False(await database.PlatformSessions.AnyAsync(
                item => item.Id == expiredDemoSessionId));
        }

        using var sessionResponse = await client.GetAsync("/api/v1/session");
        sessionResponse.EnsureSuccessStatusCode();
        var session = await sessionResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.True(session.GetProperty("demo").GetBoolean());
        Assert.Equal("read-only", session.GetProperty("context").GetProperty("mode").GetString());

        var users = await client.GetFromJsonAsync<JsonElement>(
            "/api/v1/users?page=1&pageSize=1",
            JsonOptions);
        Assert.Equal(240, users.GetProperty("page").GetProperty("count").GetInt32());

        var csrfToken = Assert.Single(sessionResponse.Headers.GetValues("X-CSRF-Token"));
        foreach (var mutationPath in new[]
                 {
                     "/api/v1/providers/graph/disconnect",
                     "/api/v1/providers/graph/diagnose",
                     "/api/v1/capabilities/refresh"
                 })
        {
            using var mutationRequest = new HttpRequestMessage(HttpMethod.Post, mutationPath);
            mutationRequest.Headers.Add("X-CSRF-Token", csrfToken);
            using var mutationResponse = await client.SendAsync(mutationRequest);
            Assert.Equal(HttpStatusCode.Forbidden, mutationResponse.StatusCode);
            var mutationProblem = await mutationResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal("demo.readOnly", mutationProblem.GetProperty("code").GetString());
        }
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var denials = await database.AuditEvents
                .Where(item => item.EventType == "security.demoMutationDenied")
                .ToListAsync();
            Assert.Single(denials);
            Assert.All(denials, denial =>
            {
                Assert.Equal("security", denial.Classification);
                Assert.DoesNotContain("password", denial.PayloadJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("token", denial.PayloadJson, StringComparison.OrdinalIgnoreCase);
            });
        }

        using var switchRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/tenancy/switch")
        {
            Content = JsonContent.Create(
                new { tenantId = McopConstants.MockCustomerTenantId },
                options: JsonOptions)
        };
        switchRequest.Headers.Add("X-CSRF-Token", csrfToken);
        using var switched = await client.SendAsync(switchRequest);
        Assert.Equal(HttpStatusCode.OK, switched.StatusCode);
        var customerDemoSession = await client.GetFromJsonAsync<JsonElement>(
            "/api/v1/session",
            JsonOptions);
        Assert.True(customerDemoSession.GetProperty("demo").GetBoolean());
        Assert.Equal(
            McopConstants.MockCustomerTenantId,
            customerDemoSession.GetProperty("context").GetProperty("tenantId").GetGuid());

        using var elevateRequest = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
        {
            Content = JsonContent.Create(
                new { mode = "change", reason = "Demo must never elevate" },
                options: JsonOptions)
        };
        elevateRequest.Headers.Add("X-CSRF-Token", csrfToken);
        using var elevate = await client.SendAsync(elevateRequest);
        Assert.Equal(HttpStatusCode.Forbidden, elevate.StatusCode);
        var problem = await elevate.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("demo.readOnly", problem.GetProperty("code").GetString());

        for (var index = 0; index < 7; index++)
        {
            using var boundedRequest = new HttpRequestMessage(
                HttpMethod.Post,
                index % 2 == 0
                    ? "/api/v1/providers/graph/disconnect"
                    : "/api/v1/capabilities/refresh");
            boundedRequest.Headers.Add("X-CSRF-Token", csrfToken);
            using var bounded = await client.SendAsync(boundedRequest);
            Assert.Equal(HttpStatusCode.Forbidden, bounded.StatusCode);
        }

        using var overBudgetRequest = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/providers/graph/diagnose");
        overBudgetRequest.Headers.Add("X-CSRF-Token", csrfToken);
        using var overBudget = await client.SendAsync(overBudgetRequest);
        Assert.Equal(HttpStatusCode.TooManyRequests, overBudget.StatusCode);
        var overBudgetProblem = await overBudget.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("rateLimit.exceeded", overBudgetProblem.GetProperty("code").GetString());

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            Assert.Equal(
                2,
                await database.AuditEvents.CountAsync(
                    item => item.EventType == "security.demoMutationDenied"));
        }
    }

    [Fact]
    public async Task LiveFirstRun_WithPublicDemo_RemainsUnbootstrappedAndCreatesSeparateRealTenant()
    {
        var tokenFile = Path.Combine(
            Path.GetTempPath(),
            $"mcop-live-demo-bootstrap-{Guid.NewGuid():N}");
        var emptyOidcSecretFile = Path.Combine(
            Path.GetTempPath(),
            $"mcop-live-demo-oidc-{Guid.NewGuid():N}");
        var token = Convert.ToHexString(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .ToLowerInvariant();
        await File.WriteAllTextAsync(tokenFile, token);
        await File.WriteAllTextAsync(emptyOidcSecretFile, string.Empty);
        try
        {
            using var factory = new McopWebApplicationFactory(
                "healthy",
                autoBootstrapMock: false,
                profile: "live",
                bootstrapTokenFile: tokenFile,
                requireBootstrapToken: true,
                configurationOverrides: new Dictionary<string, string?>
                {
                    ["MCOP_ENABLE_DEMO"] = "true",
                    ["MCOP_DEMO_SCALE"] = "1",
                    ["MCOP_PLATFORM_OIDC_TENANT_ID"] = string.Empty,
                    ["MCOP_PLATFORM_OIDC_CLIENT_ID"] = string.Empty,
                    ["MCOP_PLATFORM_OIDC_CLIENT_SECRET_FILE"] = emptyOidcSecretFile
                });
            using var demoClient = factory.CreateClient(
                new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
                {
                    BaseAddress = new Uri("https://localhost")
                });

            await using (var initialScope = factory.Services.CreateAsyncScope())
            {
                var initialDatabase = initialScope.ServiceProvider.GetRequiredService<McopDbContext>();
                var setupState = await initialDatabase.PlatformSetupStates.SingleAsync();
                var tenantEvidence = await initialDatabase.Tenants.AsNoTracking()
                    .Select(item => $"{item.Id:D}:{item.ExternalTenantId}")
                    .ToArrayAsync();
                Assert.True(
                    setupState.State == "notBootstrapped",
                    $"Fresh live demo setup was {setupState.State}/{setupState.Profile}; tenants: {string.Join(", ", tenantEvidence)}");
            }

            var initial = await demoClient.GetFromJsonAsync<SetupStatusDto>(
                "/api/v1/setup/status",
                JsonOptions);
            Assert.NotNull(initial);
            Assert.Equal("notBootstrapped", initial.State);
            Assert.Equal("bootstrap-admin", initial.NextStep);
            Assert.True(initial.DemoAvailable);
            Assert.True(initial.BootstrapTokenRequired);

            using var demoLogin = await demoClient.PostAsync("/api/v1/auth/demo/login", null);
            Assert.Equal(HttpStatusCode.NoContent, demoLogin.StatusCode);
            var demoSession = await demoClient.GetFromJsonAsync<SessionContextDto>(
                "/api/v1/session",
                JsonOptions);
            Assert.NotNull(demoSession);
            Assert.True(demoSession.Demo);
            Assert.Equal(McopConstants.MockTenantId, demoSession.Context.TenantId);
            Assert.Equal("read-only", demoSession.Context.Mode);

            using var bootstrapClient = factory.CreateClient(
                new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
                {
                    BaseAddress = new Uri("https://localhost")
                });
            using var bootstrapRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/api/v1/setup/bootstrap-admin")
            {
                Content = JsonContent.Create(
                    new BootstrapAdminRequestDto(
                        "Live Platform Administrator",
                        "platform.admin@example.test",
                        "Live-Demo-Separate!2026",
                        null),
                    options: JsonOptions)
            };
            bootstrapRequest.Headers.Add("X-MCOP-Bootstrap-Token", token);
            using var bootstrapResponse = await bootstrapClient.SendAsync(bootstrapRequest);
            Assert.Equal(HttpStatusCode.Created, bootstrapResponse.StatusCode);
            var bootstrapSession = await bootstrapResponse.Content.ReadFromJsonAsync<SessionContextDto>(
                JsonOptions);
            Assert.NotNull(bootstrapSession);
            Assert.False(bootstrapSession.Demo);
            Assert.NotEqual(McopConstants.MockTenantId, bootstrapSession.Context.TenantId);
            Assert.NotEqual(McopConstants.MockCustomerTenantId, bootstrapSession.Context.TenantId);

            await using var scope = factory.Services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var setup = await database.PlatformSetupStates.SingleAsync(
                item => item.Id == PlatformSetupService.SetupStateId);
            Assert.Equal("adminCreated", setup.State);
            Assert.Equal(bootstrapSession.Context.TenantId, setup.TenantId);
            Assert.True(await database.Tenants.AnyAsync(item => item.Id == McopConstants.MockTenantId));
            Assert.True(await database.Tenants.AnyAsync(item => item.Id == McopConstants.MockCustomerTenantId));
            Assert.True(await database.Tenants.AnyAsync(item =>
                item.Id == bootstrapSession.Context.TenantId
                && item.ExternalTenantId.StartsWith("setup-pending-")));
        }
        finally
        {
            File.Delete(tokenFile);
            File.Delete(emptyOidcSecretFile);
        }
    }

    [Fact]
    public async Task EnterpriseDemoScale_IncreasesDeterministicallyAcrossRestart()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"mcop-demo-scale-{Guid.NewGuid():N}.db");
        try
        {
            using (var initialFactory = new McopWebApplicationFactory(
                       "healthy",
                       databasePath,
                       configurationOverrides: new Dictionary<string, string?>
                       {
                           ["MCOP_DEMO_SCALE"] = "1"
                       }))
            {
                _ = initialFactory.CreateClient();
                await using var scope = initialFactory.Services.CreateAsyncScope();
                var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
                Assert.Equal(120, await database.ManagedObjects.CountAsync(
                    item => item.TenantId == McopConstants.MockTenantId
                        && item.ObjectType == "identity.user"
                        && item.DeletedAt == null));
            }

            using (var scaledFactory = new McopWebApplicationFactory(
                       "healthy",
                       databasePath,
                       configurationOverrides: new Dictionary<string, string?>
                       {
                           ["MCOP_DEMO_SCALE"] = "2"
                       }))
            {
                _ = scaledFactory.CreateClient();
                await using var scope = scaledFactory.Services.CreateAsyncScope();
                var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
                Assert.Equal(240, await database.ManagedObjects.CountAsync(
                    item => item.TenantId == McopConstants.MockTenantId
                        && item.ObjectType == "identity.user"
                        && item.DeletedAt == null));
                Assert.Equal(240, await database.MockProviderUsers.CountAsync(
                    item => item.TenantId == McopConstants.MockTenantId));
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
    public async Task AuthenticationRateLimit_IsFailClosedAndReturnsSafeProblem()
    {
        using var factory = new McopWebApplicationFactory(
            "healthy",
            autoBootstrapMock: false);
        using var client = factory.CreateClient();
        HttpResponseMessage? response = null;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            response?.Dispose();
            response = await client.PostAsJsonAsync(
                "/api/v1/auth/recovery/login",
                new RecoveryLoginRequestDto(
                    "does.not.exist@example.test",
                    "Never-A-Valid-Password!2026"),
                JsonOptions);
        }

        var finalResponse = Assert.IsType<HttpResponseMessage>(response);
        using (finalResponse)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, finalResponse.StatusCode);
            Assert.Equal("60", Assert.Single(finalResponse.Headers.GetValues("Retry-After")));
            var problem = await finalResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal("rateLimit.exceeded", problem.GetProperty("code").GetString());
            Assert.DoesNotContain(
                "Never-A-Valid-Password",
                problem.GetRawText(),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MidProfile_250KObjectsAnd25ConcurrentReads_MeetCachedAndSearchBudgets()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"mcop-mid-performance-{Guid.NewGuid():N}.db");
        try
        {
            using var factory = new McopWebApplicationFactory(
                "healthy",
                databasePath,
                autoBootstrapMock: true);
            using var client = factory.CreateClient();
            var session = await client.GetFromJsonAsync<SessionContextDto>(
                "/api/v1/session",
                JsonOptions);
            Assert.NotNull(session);

            // IJkpunt vóór het vullen, op exact dezelfde aanroepen. Zo meet deze
            // test wat hij bedoelt te meten — de invloed van datasetgrootte — en
            // treft gelijktijdige belasting het ijkpunt en de meting even hard.
            var baselineObjectId = await BaselineObjectIdAsync(factory);
            var searchPath = "/api/v1/search?q=scale-user-249999%40example.test&pageSize=10";
            var baselineObjectPath = $"/api/v1/identity/objects/{baselineObjectId:D}";
            await WarmUpAsync(client, ["/api/v1/context", searchPath, baselineObjectPath]);
            var baselineCached = Percentile(
                await MeasureConcurrentAsync(client, "/api/v1/context", concurrency: 25),
                0.95);
            var baselineSearch = Percentile(
                await MeasureConcurrentAsync(client, searchPath, concurrency: 25),
                0.95);
            var baselineObject = Percentile(
                await MeasureConcurrentAsync(client, baselineObjectPath, concurrency: 25),
                0.95);

            const int targetObjectCount = 250_000;
            Guid finalObjectId = Guid.Empty;
            using (var scope = factory.Services.CreateScope())
            {
                var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
                var existing = await database.ManagedObjects.CountAsync();
                var now = DateTimeOffset.UtcNow;
                // Eén transactie om de hele fixture: per batch committen kostte een
                // fsync per 5.000 rijen en maakte het vullen zelf de dominante
                // schijfbelasting van de testsuite.
                await using var seeding = await database.Database.BeginTransactionAsync();
                database.ChangeTracker.AutoDetectChangesEnabled = false;
                for (var offset = existing; offset < targetObjectCount; offset += 5_000)
                {
                    var count = Math.Min(5_000, targetObjectCount - offset);
                    var items = new ManagedObject[count];
                    for (var itemIndex = 0; itemIndex < count; itemIndex++)
                    {
                        var index = offset + itemIndex;
                        var id = Guid.NewGuid();
                        if (index == targetObjectCount - 1)
                        {
                            finalObjectId = id;
                        }
                        items[itemIndex] = new ManagedObject
                        {
                            Id = id,
                            TenantId = McopConstants.MockTenantId,
                            ProviderCode = McopConstants.GraphProviderCode,
                            ExternalId = $"scale-user-{index:D6}",
                            ObjectType = "identity.user",
                            DisplayName = $"Scale User {index:D6}",
                            CanonicalName = $"scale-user-{index:D6}@example.test",
                            Status = "active",
                            SourceOfAuthority = "cloud",
                            Risk = "low",
                            Health = "healthy",
                            AccountEnabled = true,
                            IsPrivileged = false,
                            PropertiesJson = """{"userType":"member","usageLocation":"BE"}""",
                            ProviderVersion = 1,
                            InventoryVersion = 1,
                            CollectionMethod = "performance-fixture",
                            CoverageJson = """{"manager":"unknown","directMembership":"unknown","transitiveMembership":"unknown"}""",
                            CollectedAt = now,
                            FreshUntil = now.AddMinutes(30)
                        };
                    }

                    database.ManagedObjects.AddRange(items);
                    await database.SaveChangesAsync();
                    database.ChangeTracker.Clear();
                }

                await seeding.CommitAsync();
                database.ChangeTracker.AutoDetectChangesEnabled = true;
            }

            Assert.NotEqual(Guid.Empty, finalObjectId);
            await WarmUpAsync(client, [searchPath, $"/api/v1/identity/objects/{finalObjectId:D}"]);

            var cachedReads = await MeasureConcurrentAsync(
                client,
                "/api/v1/context",
                concurrency: 25);
            var searches = await MeasureConcurrentAsync(
                client,
                searchPath,
                concurrency: 25);
            var objectReads = await MeasureConcurrentAsync(
                client,
                $"/api/v1/identity/objects/{finalObjectId:D}",
                concurrency: 25);

            var cachedP95 = Percentile(cachedReads, 0.95);
            var searchP95 = Percentile(searches, 0.95);
            var objectP95 = Percentile(objectReads, 0.95);
            output.WriteLine(
                "MID 250k/25: cached {0:F1}->{1:F1} ms p95; search {2:F1}->{3:F1} ms p95; object API {4:F1}->{5:F1} ms p95 (p50 cached {6:F1}, search {7:F1})",
                baselineCached,
                cachedP95,
                baselineSearch,
                searchP95,
                baselineObject,
                objectP95,
                Percentile(cachedReads, 0.50),
                Percentile(searches, 0.50));
            AssertWithinBudget("Cached read", cachedP95, 500, baselineCached);
            AssertWithinBudget("Search", searchP95, 1_000, baselineSearch);
            AssertWithinBudget("Object API", objectP95, 500, baselineObject);
        }
        finally
        {
            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }
        }
    }

    /// <summary>
    /// Hoeveel trager dezelfde aanroep mag worden door de datasetgrootte. Alles
    /// daarboven is het schaalprobleem dat deze test moet vangen.
    /// </summary>
    private const double AllowedGrowthFactor = 4;

    /// <summary>
    /// Een meting is geslaagd zolang zij binnen het absolute budget blijft, of
    /// binnen een begrensde groei ten opzichte van dezelfde aanroep vóór het
    /// vullen. Die tweede grens vangt gelijktijdige belasting op zonder het
    /// schaalprobleem te verbergen: belasting treft beide metingen even hard.
    /// </summary>
    private static void AssertWithinBudget(
        string label,
        double measuredP95,
        double budgetMs,
        double baselineP95)
    {
        var allowed = Math.Max(budgetMs, baselineP95 * AllowedGrowthFactor);
        Assert.True(
            measuredP95 < allowed,
            $"{label} p95 was {measuredP95:F1} ms; toegestaan {allowed:F1} ms "
            + $"({budgetMs:F0} ms budget of {AllowedGrowthFactor:F0}x het ijkpunt van {baselineP95:F1} ms).");
    }

    /// <summary>
    /// Verwarmt JIT, EF-model en verbindingspool. Zonder deze stap meet het
    /// eerste ijkpunt opstartkosten in plaats van het codepad zelf.
    /// </summary>
    private static async Task WarmUpAsync(HttpClient client, IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                using var response = await client.GetAsync(path);
                response.EnsureSuccessStatusCode();
            }
        }
    }

    /// <summary>Een bestaand identityobject om het ijkpunt op te meten.</summary>
    private static async Task<Guid> BaselineObjectIdAsync(McopWebApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        return await database.ManagedObjects.AsNoTracking()
            .Where(item => item.ObjectType == "identity.user" && item.DeletedAt == null)
            .Select(item => item.Id)
            .FirstAsync();
    }

    private static async Task<double[]> MeasureConcurrentAsync(
        HttpClient client,
        string path,
        int concurrency)
    {
        var measurements = await Task.WhenAll(
            Enumerable.Range(0, concurrency).Select(async _ =>
            {
                var stopwatch = Stopwatch.StartNew();
                using var response = await client.GetAsync(path);
                stopwatch.Stop();
                response.EnsureSuccessStatusCode();
                return stopwatch.Elapsed.TotalMilliseconds;
            }));
        Array.Sort(measurements);
        return measurements;
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        var index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }
}
