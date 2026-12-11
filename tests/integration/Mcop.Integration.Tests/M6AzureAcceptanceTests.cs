using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class M6AzureAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ConnectInventoryListDetailAndSearch_ExposeTenantScopedAzureFoundation()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        await ConnectAzureAsync(client, csrf);
        var completed = await WaitForRunAsync(
            client,
            (await StartAzureRunAsync(client, csrf)).Id,
            "succeeded");
        Assert.Equal(90, completed.Counts["discovered"]);

        var subscriptions = await client.GetFromJsonAsync<AzureSubscriptionDto[]>(
            "/api/v1/azure/subscriptions",
            JsonOptions);
        Assert.NotNull(subscriptions);
        Assert.Equal(2, subscriptions.Length);
        Assert.Contains(subscriptions, item => item.Environment == "production");

        var resources = await client.GetFromJsonAsync<AzureResourceCollectionDto>(
            "/api/v1/azure/resources?pageSize=200",
            JsonOptions);
        Assert.NotNull(resources);
        Assert.Equal(88, resources.Items.Count);
        Assert.Equal("available", resources.ReadCapability?.Availability);
        Assert.Contains(resources.Items, item =>
            item.ObjectType == "azure.virtualMachine"
            && item.PowerState == "running");
        Assert.Contains(resources.Items, item => item.Tags.ContainsKey("environment"));

        var vm = resources.Items.Single(item => item.DisplayName == "vm-prod-01");
        var detail = await client.GetFromJsonAsync<AzureResourceDetailDto>(
            $"/api/v1/azure/resources/{vm.Id:D}",
            JsonOptions);
        Assert.NotNull(detail);
        Assert.Equal("production", detail.Resource.Environment);
        Assert.Contains(detail.Relationships, item => item.RelationshipType == "DEPENDS_ON");
        Assert.Equal(
            [McopConstants.StartAzureVmActionCode, McopConstants.DeallocateAzureVmActionCode, McopConstants.RestartAzureVmActionCode],
            detail.Actions.Select(item => item.Code));
        Assert.Contains(detail.Warnings, item => item.Contains("Productie", StringComparison.Ordinal));

        var search = await client.GetFromJsonAsync<ObjectCollectionDto>(
            "/api/v1/search?q=vm-prod-01",
            JsonOptions);
        Assert.Contains(search!.Items, item => item.Id == vm.Id);
    }

    [Fact]
    public async Task VmRestartDeallocateAndStart_UseLiveRefreshTypedConfirmationValidationAndAudit()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        await ConnectAzureAsync(client, csrf);
        await SetChangeModeAsync(client, csrf);
        await WaitForRunAsync(client, (await StartAzureRunAsync(client, csrf)).Id, "succeeded");
        var vm = await FindVmAsync(client, "vm-prod-01");

        var restart = await PreviewAsync(
            client,
            csrf,
            McopConstants.RestartAzureVmActionCode,
            vm,
            "Goedgekeurde M6 productierestart");
        Assert.Equal("ready", restart.Status);
        Assert.True(((JsonElement)restart.Guardrails["liveRefreshed"]!).GetBoolean());
        Assert.True(((JsonElement)restart.Impact["production"]!).GetBoolean());
        var restartText = JsonString(restart.Confirmation, "confirmationText");
        Assert.Equal("RESTART VM-PROD-01 IN PRODUCTION", restartText);

        using (var invalidRequest = ExecuteRequest(
            csrf,
            restart,
            "RESTART VM-PROD-01 IN NONPRODUCTION",
            "m6-invalid-confirmation"))
        {
            var invalid = await client.SendAsync(invalidRequest);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            var problem = await invalid.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal("confirmation.typedMismatch", problem.GetProperty("code").GetString());
        }

        Assert.Equal(
            "succeeded",
            (await ExecuteAsync(client, csrf, restart, restartText)).Status);

        vm = await FindVmAsync(client, "vm-prod-01");
        var deallocate = await PreviewAsync(
            client,
            csrf,
            McopConstants.DeallocateAzureVmActionCode,
            vm,
            "Goedgekeurde M6 deallocate");
        Assert.Equal(
            "succeeded",
            (await ExecuteAsync(
                client,
                csrf,
                deallocate,
                JsonString(deallocate.Confirmation, "confirmationText"))).Status);
        Assert.Equal("deallocated", (await FindVmAsync(client, "vm-prod-01")).PowerState);

        vm = await FindVmAsync(client, "vm-prod-01");
        var start = await PreviewAsync(
            client,
            csrf,
            McopConstants.StartAzureVmActionCode,
            vm,
            "Goedgekeurde M6 start");
        Assert.Equal("standard", JsonString(start.Confirmation, "level"));
        Assert.Equal("succeeded", (await ExecuteAsync(client, csrf, start, null)).Status);
        Assert.Equal("running", (await FindVmAsync(client, "vm-prod-01")).PowerState);

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var changeRecords = await database.ChangeRecords
            .Where(item => item.TargetObjectId == vm.Id)
            .ToListAsync();
        Assert.Contains(changeRecords, item => item.ActionCode == McopConstants.RestartAzureVmActionCode);
        Assert.Contains(changeRecords, item => item.ActionCode == McopConstants.DeallocateAzureVmActionCode);
        Assert.Contains(changeRecords, item => item.ActionCode == McopConstants.StartAzureVmActionCode);
        Assert.All(changeRecords, item =>
        {
            Assert.DoesNotContain("access_token", item.ExecutionResult, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("refresh_token", item.ExecutionResult, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task ProtectedVmAndNonRunningRestart_AreBlockedServerSide()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        await ConnectAzureAsync(client, csrf);
        await SetChangeModeAsync(client, csrf);

        var protectedVm = await FindVmAsync(client, "vm-prod-04");
        var protectedPreview = await PreviewAsync(
            client,
            csrf,
            McopConstants.RestartAzureVmActionCode,
            protectedVm,
            "Beschermde VM negatieve test");
        Assert.Equal("blocked", protectedPreview.Status);
        Assert.Equal("protectedObject", JsonString(protectedPreview.Guardrails, "blockCode"));

        var stoppedVm = await FindVmAsync(client, "vm-prod-02");
        Assert.Equal("deallocated", stoppedVm.PowerState);
        var stoppedPreview = await PreviewAsync(
            client,
            csrf,
            McopConstants.RestartAzureVmActionCode,
            stoppedVm,
            "Restart van gestopte VM blokkeren");
        Assert.Equal("blocked", stoppedPreview.Status);
        Assert.Equal("azure.vmNotRunning", JsonString(stoppedPreview.Guardrails, "blockCode"));
    }

    [Theory]
    [InlineData("azure-wrong-tenant", "provider.wrongTenant", "unavailable")]
    [InlineData("azure-expired-token", "provider.reauthenticationRequired", "reauthenticationRequired")]
    public async Task AzureNegativeAuthCases_FailClosedAndEraseTransientState(
        string scenario,
        string expectedCode,
        string expectedStatus)
    {
        using var factory = new McopWebApplicationFactory(scenario);
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        var flow = await StartAzureConnectAsync(client, csrf);
        var callback = await client.GetAsync(new Uri(flow.AuthorizationUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Conflict, callback.StatusCode);
        var problem = await callback.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(expectedCode, problem.GetProperty("code").GetString());
        var health = await client.GetFromJsonAsync<ProviderHealthDto>(
            "/api/v1/providers/azure",
            JsonOptions);
        Assert.Equal(expectedStatus, health!.Status);

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var failed = await database.ProviderAuthFlows.SingleAsync(item => item.Id == flow.FlowId);
        Assert.Equal("failed", failed.Status);
        Assert.Null(failed.EncryptedTransientState);
        Assert.Null(failed.KeyId);
    }

    [Fact]
    public async Task AzureOutageAndDisconnect_PreserveCachedReadsAndOtherProviders()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        await ConnectAzureAsync(client, csrf);
        await WaitForRunAsync(client, (await StartAzureRunAsync(client, csrf)).Id, "succeeded");

        using var disconnect = new HttpRequestMessage(HttpMethod.Post, "/api/v1/providers/azure/disconnect");
        disconnect.Headers.Add("X-CSRF-Token", csrf);
        disconnect.Headers.Add("X-Reason", "M6 expliciete Azure disconnecttest");
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(disconnect)).StatusCode);

        var resources = await client.GetFromJsonAsync<AzureResourceCollectionDto>(
            "/api/v1/azure/resources?pageSize=200",
            JsonOptions);
        Assert.Equal(88, resources!.Items.Count);
        Assert.Equal("readOnly", resources.ReadCapability?.Availability);
        var providers = await client.GetFromJsonAsync<ProviderHealthDto[]>(
            "/api/v1/providers",
            JsonOptions);
        var providerItems = Assert.IsType<ProviderHealthDto[]>(providers);
        Assert.Equal("disabled", providerItems.Single(item => item.Provider == "azure").Status);
        Assert.Equal("connected", providerItems.Single(item => item.Provider == "graph").Status);
        var users = await client.GetFromJsonAsync<ObjectCollectionDto>(
            "/api/v1/users?pageSize=5",
            JsonOptions);
        Assert.NotEmpty(users!.Items);
    }

    [Fact]
    public async Task AzurePartialAndInvalidDeltaRuns_PersistHonestRecoveryEvidence()
    {
        using (var partialFactory = new McopWebApplicationFactory("azure-partial-sync"))
        using (var partialClient = CreateNoRedirectClient(partialFactory))
        {
            var csrf = await LoadSessionAsync(partialClient);
            await ConnectAzureAsync(partialClient, csrf);
            var partial = await WaitForRunAsync(
                partialClient,
                (await StartAzureRunAsync(partialClient, csrf)).Id,
                "partiallySucceeded");
            Assert.Equal(25, partial.Counts["discovered"]);
            Assert.Contains(partial.Errors, item => item.Code == "partialPageFailure");
            var cached = await partialClient.GetFromJsonAsync<AzureResourceCollectionDto>(
                "/api/v1/azure/resources?pageSize=200",
                JsonOptions);
            Assert.Equal(88, cached!.Items.Count);
            Assert.Equal("readOnly", cached.ReadCapability?.Availability);
        }

        using var invalidFactory = new McopWebApplicationFactory("azure-invalid-cursor");
        using var invalidClient = CreateNoRedirectClient(invalidFactory);
        var invalidCsrf = await LoadSessionAsync(invalidClient);
        await ConnectAzureAsync(invalidClient, invalidCsrf);
        await WaitForRunAsync(
            invalidClient,
            (await StartAzureRunAsync(invalidClient, invalidCsrf)).Id,
            "succeeded");
        var recovered = await WaitForRunAsync(
            invalidClient,
            (await StartAzureRunAsync(invalidClient, invalidCsrf, "delta")).Id,
            "succeeded");
        Assert.Equal(1, recovered.Counts["fullFallbacks"]);
        Assert.Contains(recovered.Errors, item => item.Code == "syncStateNotFound");
        Assert.Equal(90, recovered.Counts["discovered"]);
    }

    [Fact]
    public async Task AzureDetail_IsTenantIsolatedAndBrowserPayloadsContainNoSecrets()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        await ConnectAzureAsync(client, csrf);
        var foreignId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var foreignTenant = Guid.NewGuid();
            database.Tenants.Add(new Tenant
            {
                Id = foreignTenant,
                ExternalTenantId = "foreign-azure.example",
                DisplayName = "Foreign Azure Tenant",
                PrimaryDomain = "foreign.example",
                Environment = "sandbox",
                Mode = "read-only",
                Cloud = "public",
                CreatedAt = DateTimeOffset.UtcNow,
                ConcurrencyVersion = 1
            });
            database.ManagedObjects.Add(new ManagedObject
            {
                Id = foreignId,
                TenantId = foreignTenant,
                ProviderCode = McopConstants.AzureProviderCode,
                ExternalId = "/subscriptions/33333333-3333-4333-8333-333333333333/resourceGroups/foreign/providers/microsoft.compute/virtualMachines/foreign-vm",
                ObjectType = "azure.virtualMachine",
                DisplayName = "foreign-vm",
                CanonicalName = "foreign-vm",
                Status = "running",
                SourceOfAuthority = "azureResourceManager",
                AccountEnabled = true,
                IsPrivileged = false,
                PropertiesJson = "{}",
                ProviderVersion = 1,
                InventoryVersion = 1,
                CollectedAt = DateTimeOffset.UtcNow,
                FreshUntil = DateTimeOffset.UtcNow.AddMinutes(30)
            });
            await database.SaveChangesAsync();
        }

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/v1/azure/resources/{foreignId:D}")).StatusCode);
        var body = await client.GetStringAsync("/api/v1/azure/resources?pageSize=200");
        Assert.DoesNotContain("foreign-vm", body, StringComparison.Ordinal);
        Assert.DoesNotContain("access_token", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh_token", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("client_secret", body, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpClient CreateNoRedirectClient(McopWebApplicationFactory factory) =>
        factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

    private static async Task<string> LoadSessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task<AuthFlowReferenceDto> StartAzureConnectAsync(
        HttpClient client,
        string csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/providers/azure/connect")
        {
            Content = JsonContent.Create(new
            {
                authMode = "delegated",
                requestedCapabilityGroups = new[] { "resource-read", "vm-operate" },
                returnUrl = "/settings/providers"
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthFlowReferenceDto>(JsonOptions))!;
    }

    private static async Task ConnectAzureAsync(HttpClient client, string csrf)
    {
        var flow = await StartAzureConnectAsync(client, csrf);
        var callback = await client.GetAsync(new Uri(flow.AuthorizationUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var health = await client.GetFromJsonAsync<ProviderHealthDto>(
            "/api/v1/providers/azure",
            JsonOptions);
        Assert.Equal("connected", health!.Status);
    }

    private static async Task SetChangeModeAsync(HttpClient client, string csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
        {
            Content = JsonContent.Create(new { mode = "change", reason = "M6 Azure acceptance" })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        (await client.SendAsync(request)).EnsureSuccessStatusCode();
    }

    private static async Task<OperationReferenceDto> StartAzureRunAsync(
        HttpClient client,
        string csrf,
        string mode = "full")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sync-runs")
        {
            Content = JsonContent.Create(new { provider = "azure", mode, scope = "resources" })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OperationReferenceDto>(JsonOptions))!;
    }

    private static async Task<SyncRunDto> WaitForRunAsync(
        HttpClient client,
        Guid runId,
        string expectedStatus)
    {
        SyncRunDto? latest = null;
        for (var attempt = 0; attempt < 180; attempt++)
        {
            latest = await client.GetFromJsonAsync<SyncRunDto>(
                $"/api/v1/sync-runs/{runId:D}",
                JsonOptions);
            if (latest!.Status == expectedStatus)
            {
                return latest;
            }

            if (latest.Status is "failed" or "partiallySucceeded" or "cancelled")
            {
                break;
            }

            await Task.Delay(100);
        }

        throw new Xunit.Sdk.XunitException(
            $"Azurerun bereikte {expectedStatus} niet; laatste status {latest?.Status}; "
            + $"fouten {string.Join(",", latest?.Errors.Select(item => item.Code) ?? [])}.");
    }

    private static async Task<AzureResourceSummaryDto> FindVmAsync(
        HttpClient client,
        string name)
    {
        var resources = await client.GetFromJsonAsync<AzureResourceCollectionDto>(
            $"/api/v1/azure/resources?q={Uri.EscapeDataString(name)}&pageSize=50",
            JsonOptions);
        return resources!.Items.Single(item => item.DisplayName == name);
    }

    private static async Task<ActionPreviewDto> PreviewAsync(
        HttpClient client,
        string csrf,
        string actionCode,
        AzureResourceSummaryDto vm,
        string reason)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/actions/preview")
        {
            Content = JsonContent.Create(new
            {
                actionCode,
                actionVersion = 1,
                targetIds = new[] { vm.Id },
                parameters = new { subscriptionId = vm.SubscriptionId, reason }
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ActionPreviewDto>(JsonOptions))!;
    }

    private static HttpRequestMessage ExecuteRequest(
        string csrf,
        ActionPreviewDto preview,
        string? confirmationText,
        string idempotencyKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action-runs")
        {
            Content = JsonContent.Create(new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmation = new { confirmed = true, confirmationText }
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return request;
    }

    private static async Task<ActionRunDto> ExecuteAsync(
        HttpClient client,
        string csrf,
        ActionPreviewDto preview,
        string? confirmationText)
    {
        using var request = ExecuteRequest(
            csrf,
            preview,
            confirmationText,
            $"m6-azure-{preview.Id:N}");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = (await response.Content.ReadFromJsonAsync<ActionRunDto>(JsonOptions))!;
        ActionRunDto? latest = queued;
        for (var attempt = 0; attempt < 180; attempt++)
        {
            latest = await client.GetFromJsonAsync<ActionRunDto>(
                $"/api/v1/action-runs/{queued.Id:D}",
                JsonOptions);
            if (latest!.Status is "succeeded" or "failed" or "pendingExternal")
            {
                return latest;
            }

            await Task.Delay(100);
        }

        throw new Xunit.Sdk.XunitException(
            $"Azureactie {queued.Id:D} bleef in status {latest?.Status}.");
    }

    private static string? JsonString(
        IReadOnlyDictionary<string, object?> source,
        string name) =>
        source.TryGetValue(name, out var value)
            ? value is JsonElement element
                ? element.ValueKind == JsonValueKind.Null ? null : element.GetString()
                : value?.ToString()
            : null;
}
