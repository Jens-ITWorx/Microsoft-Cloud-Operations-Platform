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

public sealed class M5ExchangeAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ConnectInventoryAndDetail_ExposeMailboxMetadataWithoutMailboxContent()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        await ConnectExchangeAsync(client, csrf);

        var run = await StartMailboxRunAsync(client, csrf);
        var completed = await WaitForRunAsync(client, run.Id, "succeeded");
        Assert.Equal(75, completed.Counts["discovered"]);

        var inventory = await client.GetFromJsonAsync<MailboxCollectionDto>(
            "/api/v1/mailboxes?pageSize=100",
            JsonOptions);
        Assert.NotNull(inventory);
        Assert.Equal(75, inventory.Items.Count);
        Assert.Contains(inventory.Items, item => item.MailboxType == "UserMailbox");
        Assert.Contains(inventory.Items, item => item.MailboxType == "SharedMailbox");
        Assert.Contains(inventory.Items, item => item.ExternalForwardingEnabled);
        Assert.Equal("available", inventory.ReadCapability?.Availability);
        Assert.Equal("recent", inventory.Freshness.State);

        var target = inventory.Items.Single(item => item.ExternalId == "mock-mailbox-001");
        var detail = await client.GetFromJsonAsync<MailboxDetailDto>(
            $"/api/v1/mailboxes/{target.Id:D}",
            JsonOptions);
        Assert.NotNull(detail);
        Assert.NotEmpty(detail.Aliases);
        Assert.True(((JsonElement)detail.Quota["totalItemSizeBytes"]!).GetInt64() > 0);
        Assert.Contains(detail.Delegations, item => item.PermissionType == "FullAccess");
        Assert.False(((JsonElement)detail.AutomaticReply["messageContentStored"]!).GetBoolean());
        Assert.DoesNotContain(
            JsonSerializer.Serialize(detail, JsonOptions),
            "internalMessage",
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            JsonSerializer.Serialize(detail, JsonOptions),
            "externalMessage",
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DelegationAliasAndForwardingActions_UsePreviewConfirmationValidationAndAudit()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        await ConnectExchangeAsync(client, csrf);
        await SetChangeModeAsync(client, csrf);
        await WaitForRunAsync(client, (await StartMailboxRunAsync(client, csrf)).Id, "succeeded");

        var mailbox = await FindMailboxAsync(client, "mock-mailbox-002");
        var aliasPreview = await PreviewAsync(
            client,
            csrf,
            "ACT-MBX-007",
            mailbox.Id,
            new
            {
                smtpAddress = "validated.alias@northwind.example",
                reason = "Goedgekeurd aliasbeheer voor M5"
            });
        Assert.Equal("ready", aliasPreview.Status);
        Assert.False(((JsonElement)aliasPreview.Impact["mailboxContentAccessed"]!).GetBoolean());
        var aliasRun = await ExecuteAsync(client, csrf, aliasPreview, null);
        Assert.Equal("succeeded", aliasRun.Status);

        var detail = await client.GetFromJsonAsync<MailboxDetailDto>(
            $"/api/v1/mailboxes/{mailbox.Id:D}",
            JsonOptions);
        Assert.Contains("validated.alias@northwind.example", detail!.Aliases);

        var delegationPreview = await PreviewAsync(
            client,
            csrf,
            "ACT-MBX-001",
            mailbox.Id,
            new
            {
                trusteeExternalId = "mock-user-020",
                autoMapping = true,
                reason = "Goedgekeurde Full Access delegatie"
            });
        Assert.Equal("ready", delegationPreview.Status);
        var delegationRun = await ExecuteAsync(
            client,
            csrf,
            delegationPreview,
            mailbox.DisplayName);
        Assert.Equal("succeeded", delegationRun.Status);
        detail = await client.GetFromJsonAsync<MailboxDetailDto>(
            $"/api/v1/mailboxes/{mailbox.Id:D}",
            JsonOptions);
        Assert.Contains(detail!.Delegations, item =>
            item.PermissionType == "FullAccess"
            && item.TrusteeExternalId == "mock-user-020"
            && item.ProjectionType == "direct");

        var forwardingMailbox = await FindMailboxAsync(client, "mock-mailbox-012");
        Assert.True(forwardingMailbox.ExternalForwardingEnabled);
        var forwardingPreview = await PreviewAsync(
            client,
            csrf,
            "ACT-MBX-009",
            forwardingMailbox.Id,
            new { reason = "Externe forwarding volgens securitybeleid uitschakelen" });
        Assert.Equal("ready", forwardingPreview.Status);
        var forwardingRun = await ExecuteAsync(client, csrf, forwardingPreview, null);
        Assert.Equal("succeeded", forwardingRun.Status);
        var forwardingDetail = await client.GetFromJsonAsync<MailboxDetailDto>(
            $"/api/v1/mailboxes/{forwardingMailbox.Id:D}",
            JsonOptions);
        Assert.False(((JsonElement)forwardingDetail!.Forwarding["enabled"]!).GetBoolean());
        Assert.False(((JsonElement)forwardingDetail.Forwarding["external"]!).GetBoolean());

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var actionCodes = await database.ChangeRecords
            .Where(item => item.TargetObjectId == mailbox.Id
                || item.TargetObjectId == forwardingMailbox.Id)
            .Select(item => item.ActionCode)
            .ToListAsync();
        Assert.Contains("ACT-MBX-007", actionCodes);
        Assert.Contains("ACT-MBX-001", actionCodes);
        Assert.Contains("ACT-MBX-009", actionCodes);
        Assert.All(
            await database.AuditEvents
                .Where(item => actionCodes.Contains("ACT-MBX-007")
                    && item.TargetType == "exchange.mailbox")
                .ToListAsync(),
            item => Assert.DoesNotContain("token", item.PayloadJson, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PrimarySmtpAndDirectSharedConversion_AreBlockedServerSide()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        await ConnectExchangeAsync(client, csrf);
        await SetChangeModeAsync(client, csrf);
        var mailbox = await FindMailboxAsync(client, "mock-mailbox-002");

        var primaryPreview = await PreviewAsync(
            client,
            csrf,
            "ACT-MBX-008",
            mailbox.Id,
            new
            {
                smtpAddress = mailbox.PrimarySmtpAddress,
                reason = "Negatieve primary SMTP guardrailtest"
            });
        Assert.Equal("blocked", primaryPreview.Status);
        Assert.Equal(
            "mailbox.primarySmtpRemovalBlocked",
            primaryPreview.Guardrails["blockCode"]?.ToString());

        var conversionPreview = await PreviewAsync(
            client,
            csrf,
            "ACT-MBX-010",
            mailbox.Id,
            new { reason = "Directe conversie hoort geblokkeerd te blijven" });
        Assert.Equal("blocked", conversionPreview.Status);
        Assert.Equal(
            "mailbox.workflowRequired",
            conversionPreview.Guardrails["blockCode"]?.ToString());
    }

    [Fact]
    public async Task ExchangeFailure_KeepsCachedMailboxReadsAndGraphProviderAvailable()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        await ConnectExchangeAsync(client, csrf);
        await WaitForRunAsync(client, (await StartMailboxRunAsync(client, csrf)).Id, "succeeded");

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            await database.ProviderConnections
                .Where(item => item.ProviderCode == McopConstants.ExchangeProviderCode)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, "unavailable")
                    .SetProperty(item => item.LastHealthAt, DateTimeOffset.UtcNow)
                    .SetProperty(item => item.RowVersion, item => item.RowVersion + 1));
            var capabilities = scope.ServiceProvider.GetRequiredService<ICapabilityRefreshService>();
            await capabilities.RefreshAsync(
                McopConstants.MockTenantId,
                McopConstants.MockActorId,
                [McopConstants.CloudAdministratorRole],
                "read-only",
                CancellationToken.None);
        }

        var mailboxes = await client.GetFromJsonAsync<MailboxCollectionDto>(
            "/api/v1/mailboxes?pageSize=100",
            JsonOptions);
        Assert.Equal(75, mailboxes!.Items.Count);
        Assert.Equal("readOnly", mailboxes.ReadCapability?.Availability);
        Assert.Equal("providerUnavailable", mailboxes.ReadCapability?.ReasonCode);
        var providers = await client.GetFromJsonAsync<ProviderHealthDto[]>(
            "/api/v1/providers",
            JsonOptions);
        var providerItems = Assert.IsType<ProviderHealthDto[]>(providers);
        Assert.Equal("unavailable", providerItems.Single(item => item.Provider == "exchange").Status);
        Assert.Equal("connected", providerItems.Single(item => item.Provider == "graph").Status);
        var users = await client.GetFromJsonAsync<ObjectCollectionDto>(
            "/api/v1/users?pageSize=5",
            JsonOptions);
        Assert.NotEmpty(users!.Items);
    }

    [Theory]
    [InlineData("exchange-wrong-tenant", "provider.wrongTenant", "unavailable")]
    [InlineData("exchange-expired-token", "provider.reauthenticationRequired", "reauthenticationRequired")]
    public async Task ExchangeNegativeAuthCases_FailClosedAndEraseTransientState(
        string scenario,
        string expectedCode,
        string expectedStatus)
    {
        using var factory = new McopWebApplicationFactory(scenario);
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        var flow = await StartExchangeConnectAsync(client, csrf);
        var callback = await client.GetAsync(new Uri(flow.AuthorizationUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Conflict, callback.StatusCode);
        var problem = await callback.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(expectedCode, problem.GetProperty("code").GetString());
        var health = await client.GetFromJsonAsync<ProviderHealthDto>(
            "/api/v1/providers/exchange",
            JsonOptions);
        Assert.Equal(expectedStatus, health!.Status);

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var failed = await database.ProviderAuthFlows.SingleAsync(item => item.Id == flow.FlowId);
        Assert.Equal("failed", failed.Status);
        Assert.Null(failed.EncryptedTransientState);
        Assert.Null(failed.KeyId);
        Assert.DoesNotContain(
            await database.AuditEvents.Select(item => item.PayloadJson).ToListAsync(),
            item => item.Contains("mock-success", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MailboxEndpoints_AreTenantIsolatedAndBrowserFacingPayloadsContainNoTokens()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        await ConnectExchangeAsync(client, csrf);
        var foreignId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var foreignTenant = Guid.NewGuid();
            database.Tenants.Add(new Tenant
            {
                Id = foreignTenant,
                ExternalTenantId = "foreign-exchange.example",
                DisplayName = "Foreign Exchange Tenant",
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
                ProviderCode = McopConstants.ExchangeProviderCode,
                ExternalId = "foreign-mailbox-001",
                ObjectType = "exchange.mailbox",
                DisplayName = "Foreign Mailbox",
                CanonicalName = "foreign@foreign.example",
                Status = "active",
                SourceOfAuthority = "exchangeOnline",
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
            (await client.GetAsync($"/api/v1/mailboxes/{foreignId:D}")).StatusCode);
        var body = await client.GetStringAsync("/api/v1/mailboxes?pageSize=100");
        Assert.DoesNotContain("foreign-mailbox-001", body, StringComparison.Ordinal);
        Assert.DoesNotContain("access_token", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh_token", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DisconnectAndReconnect_ClearExchangeSessionWithoutAffectingGraph()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = CreateNoRedirectClient(factory);
        var csrf = await LoadSessionAsync(client);
        await ConnectExchangeAsync(client, csrf);

        using var disconnect = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/providers/exchange/disconnect");
        disconnect.Headers.Add("X-CSRF-Token", csrf);
        disconnect.Headers.Add("X-Reason", "M5 expliciete disconnecttest");
        Assert.Equal(
            HttpStatusCode.Accepted,
            (await client.SendAsync(disconnect)).StatusCode);

        var disconnected = await client.GetFromJsonAsync<ProviderHealthDto>(
            "/api/v1/providers/exchange",
            JsonOptions);
        Assert.Equal("disabled", disconnected!.Status);
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var connectionId = await database.ProviderConnections
                .Where(item => item.TenantId == McopConstants.MockTenantId
                               && item.ProviderCode == McopConstants.ExchangeProviderCode)
                .Select(item => item.Id)
                .SingleAsync();
            var revoked = await database.ProviderSessions
                .Where(item => item.ProviderConnectionId == connectionId)
                .ToListAsync();
            Assert.All(revoked, item =>
            {
                Assert.Equal("revoked", item.Status);
                Assert.Null(item.EncryptedTokenCache);
                Assert.Null(item.CredentialReference);
                Assert.Null(item.KeyId);
                Assert.Null(item.ExpiresAt);
            });
        }

        var providers = await client.GetFromJsonAsync<ProviderHealthDto[]>(
            "/api/v1/providers",
            JsonOptions);
        Assert.Equal("connected", providers!.Single(item => item.Provider == "graph").Status);
        await ConnectExchangeAsync(client, csrf);
    }

    [Fact]
    public async Task PartialSyncAndInvalidDeltaFallback_PersistHonestEvidence()
    {
        using (var partialFactory = new McopWebApplicationFactory("exchange-partial-sync"))
        using (var partialClient = CreateNoRedirectClient(partialFactory))
        {
            var csrf = await LoadSessionAsync(partialClient);
            await ConnectExchangeAsync(partialClient, csrf);
            var partial = await WaitForRunAsync(
                partialClient,
                (await StartMailboxRunAsync(partialClient, csrf)).Id,
                "partiallySucceeded");
            Assert.Equal(25, partial.Counts["discovered"]);
            Assert.Contains(partial.Errors, item => item.Code == "partialPageFailure");
            var cached = await partialClient.GetFromJsonAsync<MailboxCollectionDto>(
                "/api/v1/mailboxes?pageSize=100",
                JsonOptions);
            Assert.Equal(75, cached!.Items.Count);
            Assert.Equal("readOnly", cached.ReadCapability?.Availability);
        }

        using var invalidFactory = new McopWebApplicationFactory("exchange-invalid-delta");
        using var invalidClient = CreateNoRedirectClient(invalidFactory);
        var invalidCsrf = await LoadSessionAsync(invalidClient);
        await ConnectExchangeAsync(invalidClient, invalidCsrf);
        await WaitForRunAsync(
            invalidClient,
            (await StartMailboxRunAsync(invalidClient, invalidCsrf)).Id,
            "succeeded");
        var delta = await StartMailboxRunAsync(invalidClient, invalidCsrf, "delta");
        var recovered = await WaitForRunAsync(invalidClient, delta.Id, "succeeded");
        Assert.Equal(1, recovered.Counts["fullFallbacks"]);
        Assert.Contains(recovered.Errors, item => item.Code == "syncStateNotFound");
        Assert.Equal(75, recovered.Counts["discovered"]);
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

    private static async Task<AuthFlowReferenceDto> StartExchangeConnectAsync(
        HttpClient client,
        string csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/providers/exchange/connect")
        {
            Content = JsonContent.Create(new
            {
                authMode = "delegated",
                requestedCapabilityGroups = new[] { "mailbox-read", "mailbox-write" },
                returnUrl = "/settings/providers"
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthFlowReferenceDto>(JsonOptions))!;
    }

    private static async Task ConnectExchangeAsync(HttpClient client, string csrf)
    {
        var flow = await StartExchangeConnectAsync(client, csrf);
        var callback = await client.GetAsync(new Uri(flow.AuthorizationUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var health = await client.GetFromJsonAsync<ProviderHealthDto>(
            "/api/v1/providers/exchange",
            JsonOptions);
        Assert.Equal("connected", health!.Status);
    }

    private static async Task SetChangeModeAsync(HttpClient client, string csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
        {
            Content = JsonContent.Create(new { mode = "change", reason = "M5 Exchange acceptance" })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        (await client.SendAsync(request)).EnsureSuccessStatusCode();
    }

    private static async Task<OperationReferenceDto> StartMailboxRunAsync(
        HttpClient client,
        string csrf,
        string mode = "full")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sync-runs")
        {
            Content = JsonContent.Create(new
            {
                provider = "exchange",
                mode,
                scope = "mailboxes"
            })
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
        for (var attempt = 0; attempt < 150; attempt++)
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
            $"Mailboxrun bereikte {expectedStatus} niet; laatste status {latest?.Status}; "
            + $"fouten {string.Join(",", latest?.Errors.Select(item => item.Code) ?? [])}.");
    }

    private static async Task<MailboxSummaryDto> FindMailboxAsync(HttpClient client, string externalId)
    {
        var mailboxes = await client.GetFromJsonAsync<MailboxCollectionDto>(
            "/api/v1/mailboxes?pageSize=100",
            JsonOptions);
        return mailboxes!.Items.Single(item => item.ExternalId == externalId);
    }

    private static async Task<ActionPreviewDto> PreviewAsync(
        HttpClient client,
        string csrf,
        string code,
        Guid targetId,
        object parameters)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/actions/preview")
        {
            Content = JsonContent.Create(new
            {
                actionCode = code,
                actionVersion = 1,
                targetIds = new[] { targetId },
                parameters
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ActionPreviewDto>(JsonOptions))!;
    }

    private static async Task<ActionRunDto> ExecuteAsync(
        HttpClient client,
        string csrf,
        ActionPreviewDto preview,
        string? confirmationText)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action-runs")
        {
            Content = JsonContent.Create(new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmation = new { confirmed = true, confirmationText }
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Headers.Add("Idempotency-Key", $"m5-exchange-{preview.Id:N}");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = (await response.Content.ReadFromJsonAsync<ActionRunDto>(JsonOptions))!;
        ActionRunDto? latest = queued;
        for (var attempt = 0; attempt < 150; attempt++)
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
            $"Mailboxactie {queued.Id:D} bleef in status {latest?.Status}.");
    }
}
