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

public sealed class DevicesAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task FullSlice_PersistsSixSectionsWithoutSensitiveMaterial()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAsync(client);

        var started = await StartAsync(client, csrf, []);
        Assert.Equal(6, started.Runs.Select(item => item.Id).Distinct().Count());
        var snapshot = await WaitForAsync(
            client,
            value => value.Sections.Count == 6
                && value.Sections.All(section => section.Items.Count > 0)
                && value.Sections.SelectMany(section => section.Runs)
                    .All(run => run.Status is not ("queued" or "running" or "cancelRequested")));

        Assert.Equal("connected", snapshot.Provider.Status);
        Assert.All(snapshot.Sections, section => Assert.Equal("available", section.Availability));
        Assert.All(snapshot.SafeActions, action =>
        {
            Assert.Equal("readOnly", action.Availability);
            Assert.Contains("Read-onlymodus", action.UnavailableReason, StringComparison.Ordinal);
        });
        var managed = snapshot.Sections.Single(item => item.Code == "managed");
        Assert.Contains(managed.Items, item =>
            item.Properties.ContainsKey("complianceState")
            && item.Properties.ContainsKey("isEncrypted"));
        Assert.Contains(managed.Items, item =>
            item.DisplayName == "NW-LAPTOP-001"
            && item.Properties.GetValueOrDefault("complianceState")?.ToString() == "compliant");

        var serialized = JsonSerializer.Serialize(snapshot, JsonOptions);
        Assert.DoesNotContain("\"recoveryKey\":", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"recoveryKeyValue\":", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"hardwareIdentifier\":", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"hardwareHash\":", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"productKey\":", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"accessToken\":", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"refreshToken\":", serialized, StringComparison.OrdinalIgnoreCase);

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var persistedTypes = await database.ManagedObjects
            .Where(item => item.TenantId == McopConstants.MockTenantId
                && item.ObjectType.StartsWith("device.")
                && item.DeletedAt == null)
            .Select(item => item.ObjectType)
            .Distinct()
            .ToListAsync();
        Assert.Equal(6, persistedTypes.Count);
        Assert.Equal(
            6,
            await database.AuditEvents.CountAsync(item =>
                item.TenantId == McopConstants.MockTenantId
                && item.EventType == "DeviceInventoryStarted"));
        Assert.All(
            await database.AuditEvents
                .Where(item => item.TenantId == McopConstants.MockTenantId)
                .ToListAsync(),
            audit =>
            {
                Assert.DoesNotContain("accessToken", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("refreshToken", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("recoveryKeyValue", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("hardwareHash", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
            });
    }

    [Fact]
    public async Task SyncAndRestart_UseFullActionPipelineAndRemainPendingExternal()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAndSetChangeAsync(client);
        _ = await StartAsync(client, csrf, ["managed"]);
        var snapshot = await WaitForAsync(
            client,
            value => value.Sections.Single(item => item.Code == "managed").Items.Count > 0
                && value.Sections.Single(item => item.Code == "managed")
                    .Runs.All(run => run.Status is not ("queued" or "running" or "cancelRequested")));
        Assert.All(snapshot.SafeActions, action => Assert.Equal("available", action.Availability));
        var device = snapshot.Sections.Single(item => item.Code == "managed")
            .Items.Single(item => item.DisplayName == "NW-LAPTOP-001");

        var syncPreview = await PreviewAsync(
            client,
            csrf,
            McopConstants.SyncDeviceActionCode,
            device.Id,
            new { reason = "Goedgekeurde operatorcontrole van devicebeleid" });
        Assert.Equal("ready", syncPreview.Status);
        Assert.Equal("standard", JsonString(syncPreview.Confirmation, "level"));
        var sync = await ExecuteAsync(client, csrf, syncPreview);
        Assert.Equal("pendingExternal", sync.Status);
        Assert.Equal("pendingExternal", JsonString(sync.Validation, "state"));

        var restartPreview = await PreviewAsync(
            client,
            csrf,
            McopConstants.RestartDeviceActionCode,
            device.Id,
            new { reason = "Goedgekeurd herstel na vastgelopen beheeragent" });
        Assert.Equal("ready", restartPreview.Status);
        Assert.Equal("strong", JsonString(restartPreview.Confirmation, "level"));
        Assert.Equal(device.DisplayName, JsonString(restartPreview.Confirmation, "confirmationText"));
        var restart = await ExecuteAsync(client, csrf, restartPreview, device.DisplayName);
        Assert.Equal("pendingExternal", restart.Status);
        Assert.Equal("pendingExternal", JsonString(restart.Validation, "state"));

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var actionCodes = await database.ChangeRecords
            .Where(item => item.TenantId == McopConstants.MockTenantId)
            .Select(item => item.ActionCode)
            .ToListAsync();
        Assert.Contains(McopConstants.SyncDeviceActionCode, actionCodes);
        Assert.Contains(McopConstants.RestartDeviceActionCode, actionCodes);
        Assert.All(
            await database.Jobs
                .Where(item => item.OperationCode.StartsWith("Graph.Device."))
                .ToListAsync(),
            job => Assert.DoesNotContain("token", job.ParametersJson, StringComparison.OrdinalIgnoreCase));
        var events = await database.AuditEvents
            .Where(item => item.TenantId == McopConstants.MockTenantId
                && item.TargetId == device.Id.ToString("D"))
            .Select(item => item.EventType)
            .ToListAsync();
        Assert.Contains("ActionPreviewCreated", events);
        Assert.Contains("ActionConfirmed", events);
        Assert.Contains("ActionExecuted", events);
        Assert.Contains("ActionValidationPending", events);
    }

    [Fact]
    public async Task StalePreviewAndDegradedProvider_FailClosedWhileCachedReadsRemain()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAndSetChangeAsync(client);
        _ = await StartAsync(client, csrf, ["managed"]);
        var snapshot = await WaitForAsync(
            client,
            value => value.Sections.Single(item => item.Code == "managed").Items.Count > 0
                && value.Sections.Single(item => item.Code == "managed")
                    .Runs.All(run => run.Status is not ("queued" or "running" or "cancelRequested")));
        var device = snapshot.Sections.Single(item => item.Code == "managed")
            .Items.Single(item => item.DisplayName == "NW-LAPTOP-001");
        var stalePreview = await PreviewAsync(
            client,
            csrf,
            McopConstants.RestartDeviceActionCode,
            device.Id,
            new { reason = "Stale-preview fail-closed acceptatiecontrole" });

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var persisted = await database.ManagedObjects.SingleAsync(item => item.Id == device.Id);
            persisted.ProviderVersion += 1;
            await database.SaveChangesAsync();
        }

        using (var staleResponse = await SendRunAsync(
                   client,
                   csrf,
                   stalePreview,
                   device.DisplayName))
        {
            Assert.Equal(HttpStatusCode.Conflict, staleResponse.StatusCode);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var graph = await database.ProviderConnections.SingleAsync(item =>
                item.TenantId == McopConstants.MockTenantId
                && item.ProviderCode == McopConstants.GraphProviderCode);
            graph.Status = "unavailable";
            graph.UpdatedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<ICapabilityRefreshService>()
                .RefreshAsync(
                    McopConstants.MockTenantId,
                    McopConstants.MockActorId,
                    [McopConstants.CloudAdministratorRole],
                    "change",
                    CancellationToken.None);
        }

        var cached = await client.GetFromJsonAsync<DeviceSnapshotDto>("/api/v1/devices", JsonOptions);
        Assert.NotNull(cached);
        Assert.Equal("unavailable", cached.Provider.Status);
        Assert.Equal(
            "readOnly",
            cached.Sections.Single(item => item.Code == "managed").Availability);
        Assert.NotEmpty(cached.Sections.Single(item => item.Code == "managed").Items);
        Assert.All(cached.SafeActions, action => Assert.Equal("unavailable", action.Availability));

        using var degradedPreview = new HttpRequestMessage(HttpMethod.Post, "/api/v1/actions/preview")
        {
            Content = JsonContent.Create(new
            {
                actionCode = McopConstants.SyncDeviceActionCode,
                actionVersion = 1,
                targetIds = new[] { device.Id },
                parameters = new { reason = "Provideruitval moet fail-closed blijven" }
            })
        };
        degradedPreview.Headers.Add("X-CSRF-Token", csrf);
        using var degradedResponse = await client.SendAsync(degradedPreview);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, degradedResponse.StatusCode);
    }

    [Fact]
    public async Task TenantIsolationAndAuditorReadOnly_AreEnforcedServerSide()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        _ = await LoadSessionAsync(client);
        var otherTenantId = Guid.NewGuid();
        var auditorId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        database.Tenants.Add(new Tenant
        {
            Id = otherTenantId,
            ExternalTenantId = "other-device-tenant.example",
            DisplayName = "Other Device Tenant",
            PrimaryDomain = "other-device.example",
            Environment = "test",
            Mode = "read-only",
            Cloud = "public",
            CreatedAt = DateTimeOffset.UtcNow,
            ConcurrencyVersion = 1
        });
        database.ManagedObjects.Add(new ManagedObject
        {
            Id = Guid.NewGuid(),
            TenantId = otherTenantId,
            ProviderCode = McopConstants.GraphProviderCode,
            ExternalId = "cross-tenant-device",
            ObjectType = "device.managed",
            DisplayName = "MUST NOT LEAK",
            Status = "active",
            SourceOfAuthority = "cloud",
            AccountEnabled = true,
            PropertiesJson = "{}",
            ProviderVersion = 1,
            InventoryVersion = 1,
            CollectedAt = DateTimeOffset.UtcNow,
            FreshUntil = DateTimeOffset.UtcNow.AddMinutes(30)
        });
        database.PlatformUsers.Add(new PlatformUser
        {
            Id = auditorId,
            TenantId = McopConstants.MockTenantId,
            DisplayName = "Fictional Device Auditor",
            Email = "device-auditor@northwind.example",
            DirectoryExternalId = "mock-device-auditor",
            RolesJson = JsonSerializer.Serialize(new[] { McopConstants.AuditorRole }, JsonOptions)
        });
        var grantNow = DateTimeOffset.UtcNow;
        database.TenantAccessGrants.Add(new TenantAccessGrant
        {
            Id = Guid.NewGuid(),
            ActorId = auditorId,
            TenantId = McopConstants.MockTenantId,
            Status = "active",
            DelegationModel = "direct",
            DomainScopesJson = JsonSerializer.Serialize(new[] { "device" }, JsonOptions),
            ActionScopesJson = JsonSerializer.Serialize(new[] { "read" }, JsonOptions),
            ResourceScopesJson = JsonSerializer.Serialize(new[] { "tenant" }, JsonOptions),
            CustomerApprovedAt = grantNow,
            ExpiresAt = grantNow.AddHours(1),
            CreatedAt = grantNow,
            UpdatedAt = grantNow
        });
        await database.SaveChangesAsync();

        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<DeviceService>();
        using (actorScope.Push(new ActorContext(
                   auditorId,
                   "mock-device-auditor",
                   "Fictional Device Auditor",
                   "device-auditor@northwind.example",
                   [McopConstants.AuditorRole])))
        {
            var readable = await service.GetSnapshotAsync(CancellationToken.None);
            Assert.DoesNotContain(
                readable.Sections.SelectMany(section => section.Items),
                item => item.DisplayName == "MUST NOT LEAK");
            var forbidden = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.StartSyncAsync(
                    new DeviceSyncRequestDto(["managed"]),
                    "auditor-must-remain-read-only",
                    CancellationToken.None));
            Assert.Equal("authorization.readOnlyRole", forbidden.Code);
        }
    }

    private static async Task<string> LoadSessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task<string> LoadSessionAndSetChangeAsync(HttpClient client)
    {
        var csrf = await LoadSessionAsync(client);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
        {
            Content = JsonContent.Create(new { mode = "change", reason = "Devices integration acceptance" })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return csrf;
    }

    private static async Task<IdentityGovernanceSyncBatchDto> StartAsync(
        HttpClient client,
        string csrf,
        IReadOnlyList<string> sections)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/devices/sync")
        {
            Content = JsonContent.Create(new { sections })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<IdentityGovernanceSyncBatchDto>(JsonOptions))!;
    }

    private static async Task<DeviceSnapshotDto> WaitForAsync(
        HttpClient client,
        Func<DeviceSnapshotDto, bool> completed)
    {
        DeviceSnapshotDto? latest = null;
        for (var attempt = 0; attempt < 240; attempt++)
        {
            latest = await client.GetFromJsonAsync<DeviceSnapshotDto>("/api/v1/devices", JsonOptions);
            if (latest is not null && completed(latest))
            {
                return latest;
            }
            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"Devices inventory werd niet terminal. Laatste status: {JsonSerializer.Serialize(latest, JsonOptions)}");
    }

    private static async Task<ActionPreviewDto> PreviewAsync(
        HttpClient client,
        string csrf,
        string actionCode,
        Guid targetId,
        object parameters)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/actions/preview")
        {
            Content = JsonContent.Create(new
            {
                actionCode,
                actionVersion = McopConstants.DeviceActionVersion,
                targetIds = new[] { targetId },
                parameters
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ActionPreviewDto>(JsonOptions))!;
    }

    private static async Task<ActionRunDto> ExecuteAsync(
        HttpClient client,
        string csrf,
        ActionPreviewDto preview,
        string? strongText = null)
    {
        using var response = await SendRunAsync(client, csrf, preview, strongText);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = await response.Content.ReadFromJsonAsync<ActionRunDto>(JsonOptions);
        return await WaitForActionAsync(client, queued!.Id);
    }

    private static async Task<HttpResponseMessage> SendRunAsync(
        HttpClient client,
        string csrf,
        ActionPreviewDto preview,
        string? strongText)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action-runs")
        {
            Content = JsonContent.Create(new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmation = new { confirmed = true, confirmationText = strongText }
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        return await client.SendAsync(request);
    }

    private static async Task<ActionRunDto> WaitForActionAsync(HttpClient client, Guid runId)
    {
        ActionRunDto? latest = null;
        for (var attempt = 0; attempt < 150; attempt++)
        {
            latest = await client.GetFromJsonAsync<ActionRunDto>(
                $"/api/v1/action-runs/{runId:D}",
                JsonOptions);
            if (latest!.Status is "succeeded" or "pendingExternal" or "failed")
            {
                return latest;
            }
            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"Deviceactie {runId:D} bleef {latest?.Status ?? "onbekend"}.");
    }

    private static string? JsonString(
        IReadOnlyDictionary<string, object?> values,
        string key)
    {
        if (!values.TryGetValue(key, out var value) || value is null)
        {
            return null;
        }
        return value is JsonElement element
            ? element.ValueKind == JsonValueKind.Null ? null : element.ToString()
            : value.ToString();
    }
}
