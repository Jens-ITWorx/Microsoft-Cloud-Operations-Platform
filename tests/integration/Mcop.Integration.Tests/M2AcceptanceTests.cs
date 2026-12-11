using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Mcop.Integration.Tests;

public sealed class M2AcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task RegistryCapabilitiesAndDegradedMode_AreActionOrientedAndKeepCachedReads()
    {
        using var factory = new McopWebApplicationFactory("provider-unavailable");
        using var client = factory.CreateClient();
        await LoadSessionAsync(client);

        var providers = await client.GetFromJsonAsync<ProviderHealthDto[]>("/api/v1/providers", JsonOptions);
        Assert.NotNull(providers);
        Assert.Equal(["mock", "graph", "exchange", "azure", "hybridad"], providers.Select(item => item.Provider));
        Assert.Equal("connected", providers.Single(item => item.Provider == "mock").Status);
        Assert.Equal("unavailable", providers.Single(item => item.Provider == "graph").Status);
        Assert.Equal("notConfigured", providers.Single(item => item.Provider == "exchange").Status);
        Assert.Equal("connected", providers.Single(item => item.Provider == "hybridad").Status);

        var capabilities = await client.GetFromJsonAsync<CapabilityDto[]>(
            "/api/v1/capabilities",
            JsonOptions);
        Assert.NotNull(capabilities);
        var read = capabilities.Single(item => item.Code == "user.read");
        Assert.Equal("readOnly", read.Availability);
        Assert.Equal("providerUnavailable", read.ReasonCode);
        Assert.Contains("gecachete inventaris", read.Explanation, StringComparison.OrdinalIgnoreCase);
        var write = capabilities.Single(item => item.Code == McopConstants.DisableUserCapability);
        Assert.Equal("unavailable", write.Availability);
        Assert.Equal("providerUnavailable", write.ReasonCode);
        var azureWrite = capabilities.Single(item => item.Code == McopConstants.AzureVmOperateCapability);
        Assert.Equal("unavailable", azureWrite.Availability);
        Assert.Equal("providerNotConfigured", azureWrite.ReasonCode);

        var cachedSearch = await client.GetAsync("/api/v1/search?q=Mila%20Jansen");
        cachedSearch.EnsureSuccessStatusCode();
        var body = await cachedSearch.Content.ReadAsStringAsync();
        Assert.Contains("Mila Jansen", body, StringComparison.Ordinal);

        var providersAfterRead = await client.GetFromJsonAsync<ProviderHealthDto[]>(
            "/api/v1/providers",
            JsonOptions);
        Assert.Equal("connected", providersAfterRead!.Single(item => item.Provider == "mock").Status);
    }

    [Fact]
    public async Task GraphConnectReconnectDisconnect_ValidatesStateAndClearsLocalSessionMaterial()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var csrf = await LoadSessionAsync(client);

        var first = await StartConnectAsync(client, csrf);
        var firstState = ReadQuery(first.AuthorizationUrl, "state");
        var tampered = await client.GetAsync(
            $"/api/v1/providers/graph/callback?code=mock-success&state={Uri.EscapeDataString(firstState + "tampered")}");
        Assert.Equal(HttpStatusCode.BadRequest, tampered.StatusCode);

        var callback = await client.GetAsync(new Uri(first.AuthorizationUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/settings/providers", callback.Headers.Location?.ToString());

        var connected = await client.GetFromJsonAsync<ProviderHealthDto>(
            "/api/v1/providers/graph",
            JsonOptions);
        Assert.Equal("connected", connected!.Status);
        Assert.Equal("delegated", connected.AuthMode);

        using var disconnect = new HttpRequestMessage(HttpMethod.Post, "/api/v1/providers/graph/disconnect");
        disconnect.Headers.Add("X-CSRF-Token", csrf);
        disconnect.Headers.Add("X-Reason", "M2 lifecycle integration test");
        var disconnectedResponse = await client.SendAsync(disconnect);
        Assert.Equal(HttpStatusCode.Accepted, disconnectedResponse.StatusCode);
        var disconnected = await client.GetFromJsonAsync<ProviderHealthDto>(
            "/api/v1/providers/graph",
            JsonOptions);
        Assert.Equal("disabled", disconnected!.Status);

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var providerSession = await database.ProviderSessions.SingleAsync(
                item => item.ActorId == McopConstants.MockActorId);
            Assert.Null(providerSession.EncryptedTokenCache);
            Assert.Null(providerSession.KeyId);
            Assert.Equal("revoked", providerSession.Status);
            Assert.All(
                await database.ProviderAuthFlows.ToListAsync(),
                flow => Assert.Null(flow.EncryptedTransientState));
        }

        var reconnect = await StartConnectAsync(client, csrf);
        var reconnectResponse = await client.GetAsync(new Uri(reconnect.AuthorizationUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, reconnectResponse.StatusCode);
        var capabilities = await client.GetFromJsonAsync<CapabilityDto[]>(
            "/api/v1/capabilities",
            JsonOptions);
        Assert.Equal(
            "readOnly",
            capabilities!.Single(item => item.Code == McopConstants.DisableUserCapability).Availability);
    }

    [Theory]
    [InlineData("wrong-tenant", "provider.wrongTenant", "unavailable")]
    [InlineData("expired-token", "provider.reauthenticationRequired", "reauthenticationRequired")]
    public async Task GraphNegativeAuthCases_FailClosedAndEraseTransientState(
        string scenario,
        string expectedCode,
        string expectedStatus)
    {
        using var factory = new McopWebApplicationFactory(scenario);
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var csrf = await LoadSessionAsync(client);
        var flow = await StartConnectAsync(client, csrf);
        var response = await client.GetAsync(new Uri(flow.AuthorizationUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(expectedCode, problem.GetProperty("code").GetString());

        var provider = await client.GetFromJsonAsync<ProviderHealthDto>(
            "/api/v1/providers/graph",
            JsonOptions);
        Assert.Equal(expectedStatus, provider!.Status);
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var failed = await database.ProviderAuthFlows.SingleAsync(item => item.Id == flow.FlowId);
        Assert.Equal("failed", failed.Status);
        Assert.Null(failed.EncryptedTransientState);
        Assert.Null(failed.KeyId);
    }

    [Fact]
    public async Task GraphConnectConfigurationFailure_IsNormalizedAndCreatesNoAuthFlow()
    {
        using var baseFactory = new McopWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGraphAuthorizationClient>();
                services.AddSingleton<IGraphAuthorizationClient>(
                    new RejectingGraphAuthorizationClient(
                        "wrongTenant",
                        "De geconfigureerde Graph tenant komt niet overeen met de actieve platformtenant."));
            }));
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var csrf = await LoadSessionAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/providers/graph/connect")
        {
            Content = JsonContent.Create(new ProviderConnectRequest(
                "delegated",
                ["identity-read"],
                "/settings/providers"))
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("provider.wrongTenant", problem.GetProperty("code").GetString());
        Assert.Equal(
            "De geconfigureerde Graph tenant komt niet overeen met de actieve platformtenant.",
            problem.GetProperty("detail").GetString());

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.Empty(await database.ProviderAuthFlows.ToListAsync());
    }

    [Fact]
    public async Task ValidLoginWithMissingPermission_DoesNotCreateReadOrWriteCapability()
    {
        using var factory = new McopWebApplicationFactory("missing-permission");
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var csrf = await LoadSessionAsync(client);
        var flow = await StartConnectAsync(client, csrf);
        var callback = await client.GetAsync(new Uri(flow.AuthorizationUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);

        var capabilities = await client.GetFromJsonAsync<CapabilityDto[]>(
            "/api/v1/capabilities",
            JsonOptions);
        var items = capabilities ?? throw new Xunit.Sdk.XunitException("Capabilitiesresponse ontbreekt.");
        var read = items.Single(item => item.Code == "user.read");
        Assert.Equal("readOnly", read.Availability);
        Assert.Equal("missingPermission", read.ReasonCode);
        var write = items.Single(item => item.Code == McopConstants.DisableUserCapability);
        Assert.Equal("unavailable", write.Availability);
        Assert.Equal("missingPermission", write.ReasonCode);
    }

    [Fact]
    public async Task InventoryFullDeltaInvalidCursorPartialRetryThrottleAndCancellation_ArePersistent()
    {
        await VerifyHealthyAndInvalidDeltaAsync();
        await VerifyPartialAndRetryAsync();
        await VerifyThrottleRetryAsync();
        await VerifyCancellationAsync();
    }

    [Fact]
    public async Task InterruptedRun_IsRecoveredAfterApplicationRestart()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"mcop-m2-restart-{Guid.NewGuid():N}.db");
        var runId = Guid.NewGuid();
        try
        {
            using (var firstFactory = new McopWebApplicationFactory("healthy", databasePath))
            {
                using var firstClient = firstFactory.CreateClient();
                await LoadSessionAsync(firstClient);
                using var scope = firstFactory.Services.CreateScope();
                var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
                database.InventorySyncRuns.Add(new InventorySyncRun
                {
                    Id = runId,
                    TenantId = McopConstants.MockTenantId,
                    ProviderCode = McopConstants.GraphProviderCode,
                    Scope = "users",
                    Mode = "full",
                    Status = "running",
                    RequestedBy = McopConstants.MockActorId,
                    StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                    CountsJson = "{}",
                    ErrorsJson = "[]",
                    CorrelationId = $"restart-{runId:N}",
                    Attempt = 1,
                    HeartbeatAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                });
                await database.SaveChangesAsync();
            }

            using (var secondFactory = new McopWebApplicationFactory("healthy", databasePath))
            {
                using var secondClient = secondFactory.CreateClient();
                await LoadSessionAsync(secondClient);
                var recovered = await WaitForRunAsync(secondClient, runId, "succeeded");
                Assert.True(recovered.Attempt >= 2);
                Assert.Contains(recovered.Errors, item => item.Code == "inventory.recoveredAfterRestart");
                Assert.True(recovered.Counts.GetValueOrDefault("upserted") > 0);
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
    public async Task TenantIsolationAndSecretRedaction_AreEnforcedServerSide()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var csrf = await LoadSessionAsync(client);
        var flow = await StartConnectAsync(client, csrf);
        var state = ReadQuery(flow.AuthorizationUrl, "state");

        var foreignTenantId = Guid.NewGuid();
        var foreignRunId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            database.Tenants.Add(new Tenant
            {
                Id = foreignTenantId,
                ExternalTenantId = Guid.NewGuid().ToString("D"),
                DisplayName = "Fictional Isolated Tenant",
                PrimaryDomain = "isolated.invalid",
                Environment = "test",
                Mode = "read-only",
                Cloud = "public",
                CreatedAt = DateTimeOffset.UtcNow,
                ConcurrencyVersion = 1
            });
            database.InventorySyncRuns.Add(new InventorySyncRun
            {
                Id = foreignRunId,
                TenantId = foreignTenantId,
                ProviderCode = "graph",
                Scope = "users",
                Mode = "full",
                Status = "failed",
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                CountsJson = "{}",
                ErrorsJson = "[]",
                CorrelationId = "foreign-tenant-correlation",
                Attempt = 1
            });
            await database.SaveChangesAsync();
        }

        var foreignRead = await client.GetAsync($"/api/v1/sync-runs/{foreignRunId:D}");
        Assert.Equal(HttpStatusCode.NotFound, foreignRead.StatusCode);

        var callback = await client.GetAsync(new Uri(flow.AuthorizationUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        using var verificationScope = factory.Services.CreateScope();
        var verificationDatabase = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        var allText = string.Join(
            '\n',
            (await verificationDatabase.AuditEvents.AsNoTracking().ToListAsync())
                .SelectMany(item => new[] { item.Summary, item.PayloadJson })
                .Concat((await verificationDatabase.Jobs.AsNoTracking().ToListAsync())
                    .SelectMany(item => new[] { item.ParametersJson, item.ProgressJson }))
                .Concat((await verificationDatabase.InventorySyncRuns.AsNoTracking().ToListAsync())
                    .SelectMany(item => new[] { item.CountsJson, item.ErrorsJson })));
        Assert.DoesNotContain(state, allText, StringComparison.Ordinal);
        Assert.DoesNotContain("mock-success", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("access_token", allText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh_token", allText, StringComparison.OrdinalIgnoreCase);
        var completedFlow = await verificationDatabase.ProviderAuthFlows.SingleAsync(
            item => item.Id == flow.FlowId);
        Assert.NotEqual(state, completedFlow.StateHash);
        Assert.Null(completedFlow.EncryptedTransientState);
    }

    private static async Task VerifyHealthyAndInvalidDeltaAsync()
    {
        using var factory = new McopWebApplicationFactory("invalid-delta-state");
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAsync(client);
        var first = await StartRunAsync(client, csrf, "delta");
        var firstCompleted = await WaitForRunAsync(client, first.Id, "succeeded");
        Assert.Equal(1, firstCompleted.Counts.GetValueOrDefault("deltaCursorUpdated"));

        var second = await StartRunAsync(client, csrf, "delta");
        var fallback = await WaitForRunAsync(client, second.Id, "succeeded");
        Assert.Equal(1, fallback.Counts.GetValueOrDefault("fullFallbacks"));
        Assert.Contains(fallback.Errors, item => item.Code == "syncStateNotFound");
    }

    private static async Task VerifyPartialAndRetryAsync()
    {
        using var factory = new McopWebApplicationFactory("partial-sync");
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAsync(client);
        var started = await StartRunAsync(client, csrf, "full");
        var partial = await WaitForRunAsync(client, started.Id, "partiallySucceeded");
        Assert.Equal(3, partial.Counts.GetValueOrDefault("upserted"));
        Assert.Contains(partial.Errors, item => item.Code == "partialPageFailure");

        using var retryRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/sync-runs/{started.Id:D}/retry");
        retryRequest.Headers.Add("X-CSRF-Token", csrf);
        var retryResponse = await client.SendAsync(retryRequest);
        Assert.Equal(HttpStatusCode.Accepted, retryResponse.StatusCode);
        var retry = await retryResponse.Content.ReadFromJsonAsync<OperationReferenceDto>(JsonOptions);
        var retryResult = await WaitForRunAsync(client, retry!.Id, "partiallySucceeded");
        Assert.Equal(started.Id, retryResult.RetryOfRunId);
    }

    private static async Task VerifyThrottleRetryAsync()
    {
        using var factory = new McopWebApplicationFactory("throttling");
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAsync(client);
        var started = await StartRunAsync(client, csrf, "full");
        var completed = await WaitForRunAsync(client, started.Id, "succeeded", 150);
        Assert.Equal(3, completed.Attempt);
        Assert.Equal(2, completed.Errors.Count(item => item.Code == "TooManyRequests"));
    }

    private static async Task VerifyCancellationAsync()
    {
        using var factory = new McopWebApplicationFactory("slow");
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAsync(client);
        var started = await StartRunAsync(client, csrf, "full");
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var current = await client.GetFromJsonAsync<SyncRunDto>(
                $"/api/v1/sync-runs/{started.Id:D}",
                JsonOptions);
            if (current!.Status == "running")
            {
                break;
            }

            await Task.Delay(50);
        }

        using var cancel = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/sync-runs/{started.Id:D}/cancel");
        cancel.Headers.Add("X-CSRF-Token", csrf);
        cancel.Headers.Add("X-Reason", "Cancellation contract test");
        var response = await client.SendAsync(cancel);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var cancelled = await WaitForRunAsync(client, started.Id, "cancelled");
        Assert.Equal("cancelled", cancelled.Status);
    }

    private static async Task<string> LoadSessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task<AuthFlowReferenceDto> StartConnectAsync(HttpClient client, string csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/providers/graph/connect")
        {
            Content = JsonContent.Create(new
            {
                authMode = "delegated",
                requestedCapabilityGroups = new[] { "identity-read" },
                returnUrl = "/settings/providers"
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthFlowReferenceDto>(JsonOptions))!;
    }

    private static async Task<OperationReferenceDto> StartRunAsync(
        HttpClient client,
        string csrf,
        string mode)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sync-runs")
        {
            Content = JsonContent.Create(new { provider = "graph", mode, scope = "users" })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OperationReferenceDto>(JsonOptions))!;
    }

    private static async Task<SyncRunDto> WaitForRunAsync(
        HttpClient client,
        Guid runId,
        string expectedStatus,
        int attempts = 100)
    {
        SyncRunDto? latest = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            latest = await client.GetFromJsonAsync<SyncRunDto>(
                $"/api/v1/sync-runs/{runId:D}",
                JsonOptions);
            if (latest!.Status == expectedStatus)
            {
                return latest;
            }

            if (latest.Status is "failed" or "partiallySucceeded" or "cancelled"
                && latest.Status != expectedStatus)
            {
                break;
            }

            await Task.Delay(100);
        }

        throw new Xunit.Sdk.XunitException(
            $"Run {runId:D} bereikte {expectedStatus} niet; laatste status was "
            + $"{latest?.Status ?? "onbekend"}; fouten: "
            + $"{string.Join(", ", latest?.Errors.Select(item => item.Code) ?? [])}.");
    }

    private static string ReadQuery(string url, string key)
    {
        var query = new Uri(url).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var item in query)
        {
            var parts = item.Split('=', 2);
            if (Uri.UnescapeDataString(parts[0]) == key)
            {
                return Uri.UnescapeDataString(parts[1]);
            }
        }

        throw new Xunit.Sdk.XunitException($"Queryparameter {key} ontbreekt.");
    }

    private sealed class RejectingGraphAuthorizationClient(
        string code,
        string safeMessage) : IGraphAuthorizationClient
    {
        public Task<ProviderAuthorizationStart> StartAsync(
            Tenant tenant,
            ActorContext actor,
            ProviderConnection connection,
            IReadOnlyList<string> requestedCapabilityGroups,
            string returnUrl,
            CancellationToken cancellationToken) =>
            throw new ProviderAuthenticationException(code, safeMessage);

        public Task<ProviderAuthorizationCompletion> CompleteAsync(
            Tenant tenant,
            ActorContext actor,
            ProviderConnection connection,
            ProviderAuthFlow flow,
            string authorizationCode,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
