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

public sealed class M4LicensingAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task FullLicenseInventory_PersistsEightSkusAssignmentsSourcesErrorsAndFreshness()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAsync(client);

        var run = await StartLicenseRunAsync(client, csrf, "full");
        var completed = await WaitForRunAsync(client, run.Id, "succeeded");
        Assert.Equal(8, completed.Counts["skus"]);
        Assert.Equal(72, completed.Counts["assignments"]);

        var inventory = await client.GetFromJsonAsync<LicenseInventoryDto>("/api/v1/licenses", JsonOptions);
        Assert.NotNull(inventory);
        Assert.Equal(8, inventory.Skus.Count);
        Assert.Equal(72, inventory.Assignments.Count);
        Assert.Contains(inventory.Assignments, item => item.Source == "direct");
        Assert.Contains(inventory.Assignments, item => item.Source == "group");
        Assert.Contains(inventory.Assignments, item => item.AssignmentError == "ProhibitedInUsageLocation");
        Assert.Contains(inventory.Assignments.SelectMany(item => item.ServicePlans), item =>
            item.ProvisioningStatus == "PendingProvisioning");
        Assert.Equal("recent", inventory.Freshness.State);
        Assert.Equal("available", inventory.ReadCapability?.Availability);
        Assert.Equal("readOnly", inventory.WriteCapability?.Availability);

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.Equal(8, await database.LicenseSkus.CountAsync());
        Assert.Equal(72, await database.UserLicenseAssignments.CountAsync());
        Assert.All(
            await database.UserLicenseAssignments.ToListAsync(),
            item => Assert.Equal(McopConstants.MockTenantId, item.TenantId));

        var removedSku = await database.MockProviderLicenseSkus.SingleAsync(
            item => item.SkuPartNumber == "MCOP_M365_E5");
        var removedAssignment = await database.MockProviderLicenseAssignments.FirstAsync(
            item => item.ExternalSkuId != removedSku.ExternalSkuId);
        database.MockProviderLicenseSkus.Remove(removedSku);
        database.MockProviderLicenseAssignments.Remove(removedAssignment);
        await database.SaveChangesAsync();

        var reconciled = await WaitForRunAsync(
            client,
            (await StartLicenseRunAsync(client, csrf, "delta")).Id,
            "succeeded");
        Assert.Equal(1, reconciled.Counts["pollingFallbacks"]);
        Assert.Equal(1, reconciled.Counts["deletedSkus"]);
        Assert.Equal(1, reconciled.Counts["deletedAssignments"]);
        var afterRemoval = await client.GetFromJsonAsync<LicenseInventoryDto>("/api/v1/licenses", JsonOptions);
        Assert.Equal(7, afterRemoval!.Skus.Count);
        Assert.Equal(71, afterRemoval.Assignments.Count);

        var graph = await database.ProviderConnections.SingleAsync(
            item => item.TenantId == McopConstants.MockTenantId
                    && item.ProviderCode == McopConstants.GraphProviderCode);
        graph.Status = "unavailable";
        graph.LastHealthAt = DateTimeOffset.UtcNow;
        await database.SaveChangesAsync();
        var capabilityRefresh = scope.ServiceProvider.GetRequiredService<ICapabilityRefreshService>();
        await capabilityRefresh.RefreshAsync(
            McopConstants.MockTenantId,
            McopConstants.MockActorId,
            [McopConstants.CloudAdministratorRole],
            "read-only",
            CancellationToken.None);
        var degraded = await client.GetFromJsonAsync<LicenseInventoryDto>("/api/v1/licenses", JsonOptions);
        Assert.Equal(7, degraded!.Skus.Count);
        Assert.Equal("readOnly", degraded.ReadCapability?.Availability);
        Assert.Equal("providerUnavailable", degraded.ReadCapability?.ReasonCode);
        Assert.Equal("unavailable", degraded.WriteCapability?.Availability);
    }

    [Fact]
    public async Task PartialLicensePolling_PreservesPreviouslyCachedRowsAndReportsPartialFailure()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAsync(client);
        await WaitForRunAsync(
            client,
            (await StartLicenseRunAsync(client, csrf, "full")).Id,
            "succeeded");

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var graph = await database.ProviderConnections.SingleAsync(
                item => item.TenantId == McopConstants.MockTenantId
                        && item.ProviderCode == McopConstants.GraphProviderCode);
            var state = CapabilityRefreshService.ParseObservedState(graph.ConfigurationJson);
            graph.ConfigurationJson = JsonSerializer.Serialize(
                state with { Scenario = "partial-sync" },
                JsonOptions);
            var providerAssignment = await database.MockProviderLicenseAssignments
                .OrderBy(item => item.UserObjectId)
                .ThenBy(item => item.ExternalSkuId)
                .LastAsync();
            database.MockProviderLicenseAssignments.Remove(providerAssignment);
            await database.SaveChangesAsync();
        }

        var partial = await WaitForRunAsync(
            client,
            (await StartLicenseRunAsync(client, csrf, "full")).Id,
            "partiallySucceeded");
        Assert.Equal(60, partial.Counts["assignments"]);
        Assert.Contains(partial.Errors, item => item.Code == "mockPartialLicenseSync");
        var cached = await client.GetFromJsonAsync<LicenseInventoryDto>("/api/v1/licenses", JsonOptions);
        Assert.Equal(72, cached!.Assignments.Count);

        using var verificationScope = factory.Services.CreateScope();
        var verificationDatabase = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.Equal(
            0,
            await verificationDatabase.UserLicenseAssignments.CountAsync(item => item.DeletedAt != null));
    }

    [Fact]
    public async Task AssignAndRemove_DirectLicense_UseLiveCapacityStrongConfirmationAndAuditPipeline()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAndSetChangeAsync(client);
        await WaitForRunAsync(
            client,
            (await StartLicenseRunAsync(client, csrf, "full")).Id,
            "succeeded");
        var user = await FindUserAsync(client, "mock-user-080");
        var inventory = await client.GetFromJsonAsync<LicenseInventoryDto>("/api/v1/licenses", JsonOptions);
        var sku = inventory!.Skus.Single(item => item.SkuPartNumber == "MCOP_M365_E3");

        var assignPreview = await PreviewAsync(
            client,
            csrf,
            McopConstants.AssignLicenseActionCode,
            user.Id,
            new
            {
                reason = "Goedgekeurde directe licentietoewijzing",
                skuId = sku.SkuId,
                disabledPlanIds = Array.Empty<string>()
            });
        Assert.Equal("ready", assignPreview.Status);
        Assert.False(((JsonElement)assignPreview.Impact["automaticCostDecisionMade"]!).GetBoolean());
        var assign = await ExecuteAsync(client, csrf, assignPreview, null);
        Assert.Equal("succeeded", assign.Status);
        Assert.Equal("succeeded", assign.Validation["state"]?.ToString());

        var userLicensing = await client.GetFromJsonAsync<UserLicensingDto>(
            $"/api/v1/licenses/users/{user.Id:D}",
            JsonOptions);
        Assert.Contains(userLicensing!.Assignments, item =>
            item.SkuId == sku.SkuId && item.Source == "direct");

        var removePreview = await PreviewAsync(
            client,
            csrf,
            McopConstants.RemoveLicenseActionCode,
            user.Id,
            new
            {
                reason = "Goedgekeurde directe licentieverwijdering",
                skuId = sku.SkuId
            });
        Assert.Equal("ready", removePreview.Status);
        Assert.Contains("Exchange", removePreview.Impact["mailboxImpact"]?.ToString(), StringComparison.OrdinalIgnoreCase);
        var remove = await ExecuteAsync(client, csrf, removePreview, user.DisplayName);
        Assert.Equal("succeeded", remove.Status);

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var actionCodes = await database.ChangeRecords
            .Where(item => item.TargetObjectId == user.Id)
            .Select(item => item.ActionCode)
            .ToListAsync();
        Assert.Contains(McopConstants.AssignLicenseActionCode, actionCodes);
        Assert.Contains(McopConstants.RemoveLicenseActionCode, actionCodes);
        Assert.All(
            await database.Jobs.Where(item =>
                item.ActionRunId == assign.Id || item.ActionRunId == remove.Id).ToListAsync(),
            item => Assert.Equal(McopConstants.LicenseProviderOperationCode, item.OperationCode));
        Assert.DoesNotContain(
            await database.UserLicenseAssignments.Where(item => item.UserObjectId == user.Id).ToListAsync(),
            item => item.ExternalSkuId == sku.SkuId && item.IsDirect && item.DeletedAt == null);
        var persistedOperationalText = JsonSerializer.Serialize(new
        {
            Jobs = await database.Jobs
                .Where(item => item.ActionRunId == assign.Id || item.ActionRunId == remove.Id)
                .Select(item => new { item.ParametersJson, item.ProgressJson })
                .ToListAsync(),
            Audit = await database.AuditEvents
                .Where(item => item.TargetId == user.Id.ToString("D"))
                .Select(item => new { item.Summary, item.PayloadJson })
                .ToListAsync()
        });
        Assert.DoesNotContain("access_token", persistedOperationalText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh_token", persistedOperationalText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            McopWebApplicationFactory.WorkerSecret,
            persistedOperationalText,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task UsageLocationInheritedOnlyProtectedCapacityAndTenantIsolation_FailClosed()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAndSetChangeAsync(client);
        await WaitForRunAsync(
            client,
            (await StartLicenseRunAsync(client, csrf, "full")).Id,
            "succeeded");
        var inventory = await client.GetFromJsonAsync<LicenseInventoryDto>("/api/v1/licenses", JsonOptions);
        var sku = inventory!.Skus.Single(item => item.SkuPartNumber == "MCOP_M365_E3");

        var missingLocation = await FindUserAsync(client, "Mila Jansen");
        var usagePreview = await PreviewAsync(
            client,
            csrf,
            McopConstants.AssignLicenseActionCode,
            missingLocation.Id,
            new
            {
                reason = "Negatieve usage location acceptatietest",
                skuId = sku.SkuId,
                disabledPlanIds = Array.Empty<string>()
            });
        Assert.Equal("blocked", usagePreview.Status);
        Assert.Equal("license.usageLocationRequired", usagePreview.Guardrails["blockCode"]?.ToString());

        var inherited = await FindUserAsync(client, "mock-user-010");
        var inheritedPreview = await PreviewAsync(
            client,
            csrf,
            McopConstants.RemoveLicenseActionCode,
            inherited.Id,
            new { reason = "Groepsbron mag niet direct worden verwijderd", skuId = sku.SkuId });
        Assert.Equal("blocked", inheritedPreview.Status);
        Assert.Equal("license.inheritedOnly", inheritedPreview.Guardrails["blockCode"]?.ToString());

        var protectedUser = await FindUserAsync(client, "Emergency Access 01");
        var protectedPreview = await PreviewAsync(
            client,
            csrf,
            McopConstants.RemoveLicenseActionCode,
            protectedUser.Id,
            new { reason = "Protected-object negatieve licentietest", skuId = sku.SkuId });
        Assert.Equal("blocked", protectedPreview.Status);
        Assert.Equal("protected.object", protectedPreview.Guardrails["blockCode"]?.ToString());

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var providerSku = await database.MockProviderLicenseSkus.SingleAsync(
                item => item.ExternalSkuId == sku.SkuId);
            providerSku.EnabledUnits = 72;
            providerSku.Version++;
            await database.SaveChangesAsync();
        }

        var capacityUser = await FindUserAsync(client, "mock-user-080");
        var capacityPreview = await PreviewAsync(
            client,
            csrf,
            McopConstants.AssignLicenseActionCode,
            capacityUser.Id,
            new
            {
                reason = "Negatieve capaciteitstest zonder vrije units",
                skuId = sku.SkuId,
                disabledPlanIds = Array.Empty<string>()
            });
        Assert.Equal("blocked", capacityPreview.Status);
        Assert.Equal("license.capacityExceeded", capacityPreview.Guardrails["blockCode"]?.ToString());

        var foreignTenantId = Guid.NewGuid();
        var foreignUserId = Guid.NewGuid();
        var foreignBulkId = Guid.NewGuid();
        var foreignSkuId = Guid.NewGuid().ToString("D");
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var now = DateTimeOffset.UtcNow;
            database.Tenants.Add(new Tenant
            {
                Id = foreignTenantId,
                ExternalTenantId = Guid.NewGuid().ToString("D"),
                DisplayName = "Fictional Foreign Tenant",
                PrimaryDomain = "foreign.invalid",
                Environment = "test",
                Mode = "read-only",
                Cloud = "public",
                CreatedAt = now,
                ConcurrencyVersion = 1
            });
            database.ManagedObjects.Add(new ManagedObject
            {
                Id = foreignUserId,
                TenantId = foreignTenantId,
                ProviderCode = McopConstants.GraphProviderCode,
                ExternalId = "foreign-user",
                ObjectType = "identity.user",
                DisplayName = "Foreign User",
                CanonicalName = "foreign.user@foreign.invalid",
                Status = "active",
                SourceOfAuthority = "cloud",
                PropertiesJson = """{"usageLocation":"BE"}""",
                ProviderVersion = 1,
                InventoryVersion = 1,
                CollectedAt = now,
                FreshUntil = now.AddMinutes(30)
            });
            database.LicenseSkus.Add(new LicenseSkuInventory
            {
                Id = Guid.NewGuid(),
                TenantId = foreignTenantId,
                ProviderCode = McopConstants.GraphProviderCode,
                ExternalSkuId = foreignSkuId,
                SkuPartNumber = "FOREIGN_SKU_MUST_NOT_LEAK",
                CapabilityStatus = "Enabled",
                AppliesTo = "User",
                EnabledUnits = 1,
                ServicePlansJson = "[]",
                ProviderVersion = 1,
                InventoryVersion = 1,
                CollectedAt = now,
                FreshUntil = now.AddMinutes(30)
            });
            database.BulkLicenseRuns.Add(new BulkLicenseRun
            {
                Id = foreignBulkId,
                TenantId = foreignTenantId,
                ActorId = Guid.NewGuid(),
                Status = "mapped",
                SourceName = "foreign.csv",
                SourceHash = new string('a', 64),
                MappingJson = "{}",
                OptionsJson = "{}",
                CountsJson = "{}",
                CorrelationId = "foreign-bulk-correlation",
                CreatedAt = now,
                UpdatedAt = now
            });
            await database.SaveChangesAsync();
        }

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/v1/licenses/users/{foreignUserId:D}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/v1/licenses/bulk/{foreignBulkId:D}")).StatusCode);
        var isolatedInventory = await client.GetFromJsonAsync<LicenseInventoryDto>("/api/v1/licenses", JsonOptions);
        Assert.DoesNotContain(isolatedInventory!.Skus, item => item.SkuId == foreignSkuId);
    }

    [Fact]
    public async Task MissingPermissionAndDeltaRequest_ExplainReadFailureAndPollingFallback()
    {
        using (var factory = new McopWebApplicationFactory("missing-permission"))
        using (var client = factory.CreateClient())
        {
            await LoadSessionAsync(client);
            var response = await client.GetAsync("/api/v1/licenses");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.DoesNotContain("token", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
            var userResponse = await client.GetAsync(
                $"/api/v1/licenses/users/{DeterministicGuid.Create("mcop:user:mock-user-080"):D}");
            Assert.Equal(HttpStatusCode.Forbidden, userResponse.StatusCode);
        }

        using (var factory = new McopWebApplicationFactory())
        using (var client = factory.CreateClient())
        {
            var csrf = await LoadSessionAsync(client);
            var run = await StartLicenseRunAsync(client, csrf, "delta");
            var completed = await WaitForRunAsync(client, run.Id, "succeeded");
            Assert.Equal(1, completed.Counts["pollingFallbacks"]);
            Assert.Equal(0, completed.Counts.GetValueOrDefault("deltaCursorUpdated"));
        }
    }

    [Fact]
    public async Task BulkCsv_MixedRowsCanaryChunksPauseResumeRestartAndControlledExport_ArePersistent()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"mcop-m4-bulk-{Guid.NewGuid():N}.db");
        Guid bulkId;
        try
        {
            using (var factory = new McopWebApplicationFactory("healthy", databasePath))
            using (var client = factory.CreateClient())
            {
                var csrf = await LoadSessionAndSetChangeAsync(client);
                await WaitForRunAsync(
                    client,
                    (await StartLicenseRunAsync(client, csrf, "full")).Id,
                    "succeeded");
                var inventory = await client.GetFromJsonAsync<LicenseInventoryDto>("/api/v1/licenses", JsonOptions);
                var sku = inventory!.Skus.Single(item => item.SkuPartNumber == "MCOP_M365_E3");
                var csv = $"""
                    user,operation,skuId,reason
                    mock-user-080,assign,{sku.SkuId},Goedgekeurde bulktoewijzing rij een
                    mock-user-081,assign,{sku.SkuId},Goedgekeurde bulktoewijzing rij twee
                    missing-user,assign,{sku.SkuId},Onoplosbare gebruiker blijft in resultaat
                    mock-user-010,remove,{sku.SkuId},Groepsgeërfde bron mag niet direct weg
                    """;
                using var importRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/licenses/bulk/imports")
                {
                    Content = JsonContent.Create(new { sourceName = "fictional-license-bulk.csv", csvText = csv })
                };
                importRequest.Headers.Add("X-CSRF-Token", csrf);
                var importResponse = await client.SendAsync(importRequest);
                importResponse.EnsureSuccessStatusCode();
                var imported = await importResponse.Content.ReadFromJsonAsync<BulkLicenseRunDto>(JsonOptions);
                Assert.Equal("mapped", imported!.Status);
                bulkId = imported.Id;

                using var previewRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"/api/v1/licenses/bulk/{bulkId:D}/preview")
                {
                    Content = JsonContent.Create(new
                    {
                        canarySize = 1,
                        chunkSize = 1,
                        stopFailureThreshold = 1
                    })
                };
                previewRequest.Headers.Add("X-CSRF-Token", csrf);
                var previewResponse = await client.SendAsync(previewRequest);
                previewResponse.EnsureSuccessStatusCode();
                var preview = await previewResponse.Content.ReadFromJsonAsync<BulkLicenseRunDto>(JsonOptions);
                Assert.Equal("previewed", preview!.Status);
                Assert.Equal(4, preview.Counts["total"]);
                Assert.Equal(2, preview.Counts["included"]);
                Assert.Equal(2, preview.Counts["blocked"]);

                using var executeRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"/api/v1/licenses/bulk/{bulkId:D}/execute")
                {
                    Content = JsonContent.Create(new
                    {
                        fingerprint = preview.PreviewFingerprint,
                        confirmed = true,
                        confirmationText = (string?)null
                    })
                };
                executeRequest.Headers.Add("X-CSRF-Token", csrf);
                (await client.SendAsync(executeRequest)).EnsureSuccessStatusCode();

                var awaiting = await WaitForBulkAsync(client, bulkId, "awaitingResume");
                Assert.Equal(1, awaiting.Counts["succeeded"]);
                using var pause = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/licenses/bulk/{bulkId:D}/pause");
                pause.Headers.Add("X-CSRF-Token", csrf);
                var pausedResponse = await client.SendAsync(pause);
                pausedResponse.EnsureSuccessStatusCode();
                Assert.Equal(
                    "paused",
                    (await pausedResponse.Content.ReadFromJsonAsync<BulkLicenseRunDto>(JsonOptions))!.Status);
            }

            using (var restartedFactory = new McopWebApplicationFactory("healthy", databasePath))
            using (var restartedClient = restartedFactory.CreateClient())
            {
                var csrf = await LoadSessionAndSetChangeAsync(restartedClient);
                var persisted = await restartedClient.GetFromJsonAsync<BulkLicenseRunDto>(
                    $"/api/v1/licenses/bulk/{bulkId:D}",
                    JsonOptions);
                Assert.Equal("paused", persisted!.Status);

                using var resume = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/licenses/bulk/{bulkId:D}/resume");
                resume.Headers.Add("X-CSRF-Token", csrf);
                (await restartedClient.SendAsync(resume)).EnsureSuccessStatusCode();
                var completed = await WaitForBulkAsync(restartedClient, bulkId, "completed");
                Assert.Equal(2, completed.Counts["succeeded"]);
                Assert.Equal(2, completed.Counts["blocked"]);

                var export = await restartedClient.GetStringAsync($"/api/v1/licenses/bulk/{bulkId:D}/export");
                Assert.Contains("rowNumber,sourceUser,operation,targetObjectId", export, StringComparison.Ordinal);
                Assert.Contains("userNotResolved", export, StringComparison.Ordinal);
                Assert.Contains("license.inheritedOnly", export, StringComparison.Ordinal);

                using var scope = restartedFactory.Services.CreateScope();
                var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
                Assert.Equal(2, await database.ActionRuns.CountAsync(item =>
                    item.ActionCode == McopConstants.AssignLicenseActionCode));
                Assert.Contains(
                    await database.AuditEvents.Select(item => item.EventType).ToListAsync(),
                    item => item == "BulkLicensePaused");
                Assert.Contains(
                    await database.AuditEvents.Select(item => item.EventType).ToListAsync(),
                    item => item == "BulkLicenseExported");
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
    public async Task BulkExecution_RechecksCapacityAndStopsAtFailureThreshold()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAndSetChangeAsync(client);
        await WaitForRunAsync(
            client,
            (await StartLicenseRunAsync(client, csrf, "full")).Id,
            "succeeded");
        var inventory = await client.GetFromJsonAsync<LicenseInventoryDto>("/api/v1/licenses", JsonOptions);
        var sku = inventory!.Skus.Single(item => item.SkuPartNumber == "MCOP_M365_E3");
        var csv = $"""
            user,operation,skuId,reason
            mock-user-080,assign,{sku.SkuId},Capaciteit faalt na preview op canary
            mock-user-081,assign,{sku.SkuId},Tweede rij wacht door stop threshold
            """;
        var imported = await SendBulkAsync<BulkLicenseRunDto>(
            client,
            csrf,
            HttpMethod.Post,
            "/api/v1/licenses/bulk/imports",
            new { sourceName = "capacity-race.csv", csvText = csv });
        var preview = await SendBulkAsync<BulkLicenseRunDto>(
            client,
            csrf,
            HttpMethod.Post,
            $"/api/v1/licenses/bulk/{imported.Id:D}/preview",
            new { canarySize = 1, chunkSize = 1, stopFailureThreshold = 1 });

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var providerSku = await database.MockProviderLicenseSkus.SingleAsync(
                item => item.ExternalSkuId == sku.SkuId);
            providerSku.EnabledUnits = 72;
            providerSku.Version++;
            await database.SaveChangesAsync();
        }

        await SendBulkAsync<BulkLicenseRunDto>(
            client,
            csrf,
            HttpMethod.Post,
            $"/api/v1/licenses/bulk/{imported.Id:D}/execute",
            new { fingerprint = preview.PreviewFingerprint, confirmed = true, confirmationText = (string?)null });
        var stopped = await WaitForBulkAsync(client, imported.Id, "pausedThreshold");
        Assert.Equal(1, stopped.Counts["failed"]);
        Assert.Equal(0, stopped.Counts["succeeded"]);
        Assert.Contains(stopped.Rows, item => item.Status == "validated");

        using var cancel = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/licenses/bulk/{imported.Id:D}/cancel");
        cancel.Headers.Add("X-CSRF-Token", csrf);
        var cancelled = await client.SendAsync(cancel);
        cancelled.EnsureSuccessStatusCode();
        Assert.Equal(
            "cancelled",
            (await cancelled.Content.ReadFromJsonAsync<BulkLicenseRunDto>(JsonOptions))!.Status);
    }

    [Fact]
    public async Task BulkCsv_RejectsUnsafeShapesAndNeutralizesFormulaCellsInControlledExport()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAsync(client);

        var formula = await SendBulkAsync<BulkLicenseRunDto>(
            client,
            csrf,
            HttpMethod.Post,
            "/api/v1/licenses/bulk/imports",
            new
            {
                sourceName = "../../formula-result.csv",
                csvText = """
                    user,operation,skuId,reason
                    =1+1,assign,00000000-0000-0000-0000-000000000001,Veilige formule-exporttest
                    """
            });
        Assert.Equal("formula-result.csv", formula.SourceName);
        var persistedBeforePreview = await client.GetFromJsonAsync<BulkLicenseRunDto>(
            $"/api/v1/licenses/bulk/{formula.Id:D}",
            JsonOptions);
        Assert.Equal("mapped", persistedBeforePreview!.Status);
        var export = await client.GetStringAsync($"/api/v1/licenses/bulk/{formula.Id:D}/export");
        Assert.Contains(",'=1+1,", export, StringComparison.Ordinal);
        Assert.DoesNotContain(",=1+1,", export, StringComparison.Ordinal);

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var run = await database.BulkLicenseRuns.SingleAsync(item => item.Id == formula.Id);
            run.ActorId = Guid.NewGuid();
            await database.SaveChangesAsync();
        }

        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await client.GetAsync($"/api/v1/licenses/bulk/{formula.Id:D}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await client.GetAsync($"/api/v1/licenses/bulk/{formula.Id:D}/export")).StatusCode);

        await AssertBulkProblemAsync(
            client,
            csrf,
            "bulk.headersInvalid",
            "user,user,operation,skuId,reason\r\none,two,assign,sku,reason");
        await AssertBulkProblemAsync(
            client,
            csrf,
            "bulk.csvInvalid",
            "user,operation,skuId,reason\r\n\"unterminated,assign,sku,reason");
        await AssertBulkProblemAsync(
            client,
            csrf,
            "bulk.fileInvalid",
            $"user,operation,skuId,reason\r\nuser,assign,sku,{new string('x', 1_048_576)}");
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
            Content = JsonContent.Create(new { mode = "change", reason = "M4 licensing integration acceptance" })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        (await client.SendAsync(request)).EnsureSuccessStatusCode();
        return csrf;
    }

    private static async Task<OperationReferenceDto> StartLicenseRunAsync(
        HttpClient client,
        string csrf,
        string mode)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sync-runs")
        {
            Content = JsonContent.Create(new
            {
                provider = McopConstants.GraphProviderCode,
                mode,
                scope = McopConstants.LicenseInventoryScope
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<OperationReferenceDto>(JsonOptions))!;
    }

    private static async Task<SyncRunDto> WaitForRunAsync(
        HttpClient client,
        Guid runId,
        string expected)
    {
        SyncRunDto? latest = null;
        for (var attempt = 0; attempt < 600; attempt++)
        {
            latest = await client.GetFromJsonAsync<SyncRunDto>($"/api/v1/sync-runs/{runId:D}", JsonOptions);
            if (latest!.Status is "succeeded" or "partiallySucceeded" or "failed" or "cancelled")
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(latest);
        Assert.Equal(expected, latest.Status);
        return latest;
    }

    private static async Task<ManagedObjectSummaryDto> FindUserAsync(HttpClient client, string query)
    {
        var result = await client.GetFromJsonAsync<ObjectCollectionDto>(
            $"/api/v1/users?q={Uri.EscapeDataString(query)}&pageSize=10",
            JsonOptions);
        Assert.NotNull(result);
        return result.Items.First(item =>
            item.DisplayName == query || item.ExternalId == query);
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
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = await response.Content.ReadFromJsonAsync<ActionRunDto>(JsonOptions);
        for (var attempt = 0; attempt < 120; attempt++)
        {
            var latest = await client.GetFromJsonAsync<ActionRunDto>(
                $"/api/v1/action-runs/{queued!.Id:D}",
                JsonOptions);
            if (latest!.Status is "succeeded" or "pendingExternal" or "failed")
            {
                return latest;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException("Licentieaction bereikte geen terminale status.");
    }

    private static async Task<BulkLicenseRunDto> WaitForBulkAsync(
        HttpClient client,
        Guid runId,
        string expected)
    {
        BulkLicenseRunDto? latest = null;
        for (var attempt = 0; attempt < 160; attempt++)
        {
            latest = await client.GetFromJsonAsync<BulkLicenseRunDto>(
                $"/api/v1/licenses/bulk/{runId:D}",
                JsonOptions);
            if (latest!.Status == expected)
            {
                return latest;
            }

            if (latest.Status is "completed" or "partiallySucceeded" or "cancelled"
                && latest.Status != expected)
            {
                break;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"Bulk-run bereikte {expected} niet; laatste status was {latest?.Status ?? "unknown"}.");
    }

    private static async Task<T> SendBulkAsync<T>(
        HttpClient client,
        string csrf,
        HttpMethod method,
        string url,
        object body)
    {
        using var request = new HttpRequestMessage(method, url)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(JsonOptions))!;
    }

    private static async Task AssertBulkProblemAsync(
        HttpClient client,
        string csrf,
        string expectedCode,
        string csvText)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/licenses/bulk/imports")
        {
            Content = JsonContent.Create(new { sourceName = "invalid.csv", csvText })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(expectedCode, body, StringComparison.Ordinal);
    }
}
