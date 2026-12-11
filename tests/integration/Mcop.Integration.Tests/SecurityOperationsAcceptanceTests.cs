using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class SecurityOperationsAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task FullReadFirstSlice_PersistsSevenSectionsWithoutSensitiveProviderContent()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await ConnectAzureAsync(client, csrf);

        var started = await StartSyncAsync(client, csrf, []);
        Assert.Equal(7, started.Runs.Select(item => item.Id).Distinct().Count());
        Assert.Empty(started.BlockedScopes);
        var snapshot = await WaitForAsync(
            client,
            value => value.Sections.Count == 7
                && value.Sections.All(section => section.Items.Count > 0)
                && value.Sections.SelectMany(section => section.Runs)
                    .All(run => run.Status is not ("queued" or "running" or "cancelRequested")));

        Assert.All(snapshot.Providers, provider => Assert.Equal("connected", provider.Status));
        Assert.All(snapshot.Sections, section => Assert.Equal("available", section.Availability));
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "defenderIncidents").Items,
            item => item.ObjectType == "security.defenderIncident"
                && item.Properties.ContainsKey("alertCount"));
        Assert.Contains(
            snapshot.Sections.Single(item => item.Code == "sentinelIncidents").Items,
            item => item.ObjectType == "security.sentinelIncident"
                && item.Properties.ContainsKey("workspaceReference"));
        var serialized = JsonSerializer.Serialize(snapshot, JsonOptions);
        foreach (var forbidden in new[]
                 {
                     "accessToken",
                     "refreshToken",
                     "clientSecret",
                     "\"comments\":",
                     "\"entities\":",
                     "\"logQuery\":",
                     "\"rawEvidence\":",
                     "\"vendorPost\":"
                 })
        {
            Assert.DoesNotContain(forbidden, serialized, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task IncidentEvidenceAndContainment_AreEvidenceBoundAuditedAndTyped()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await SetModeAsync(client, csrf, "change");
        var target = await FindUserAsync(client, "Mila Jansen");

        var incident = await CreateIncidentAsync(client, csrf, target.Id);
        Assert.Equal("new", incident.Status);
        var evidence = await CaptureEvidenceAsync(client, csrf, incident.Id, target.Id);
        Assert.Equal("restricted", evidence.Classification);
        Assert.Equal("verified", evidence.Integrity);
        Assert.Equal(64, evidence.ContentHash.Length);
        Assert.Equal(64, evidence.ChainHeadHash.Length);
        Assert.Equal(
            0,
            evidence.CapturedAt.UtcDateTime.Ticks % TimeSpan.TicksPerMicrosecond);

        var preview = await PreviewContainmentAsync(
            client,
            csrf,
            incident.Id,
            target.Id,
            evidence.Id);
        Assert.Equal(
            [McopConstants.RevokeSessionsActionCode, McopConstants.DisableUserActionCode],
            preview.ActionCodes);
        using (var wrong = new HttpRequestMessage(HttpMethod.Post, "/api/v1/security/containment-runs")
        {
            Content = JsonContent.Create(new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmationText = "WRONG"
            })
        })
        {
            wrong.Headers.Add("X-CSRF-Token", csrf);
            using var response = await client.SendAsync(wrong);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        SecurityContainmentRunDto queued;
        using (var execute = new HttpRequestMessage(HttpMethod.Post, "/api/v1/security/containment-runs")
        {
            Content = JsonContent.Create(new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmationText = preview.ConfirmationText
            })
        })
        {
            execute.Headers.Add("X-CSRF-Token", csrf);
            using var response = await client.SendAsync(execute);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            queued = (await response.Content.ReadFromJsonAsync<SecurityContainmentRunDto>(
                JsonOptions))!;
        }
        Assert.NotNull(queued.RevokeActionRunId);
        Assert.NotNull(queued.DisableActionRunId);

        var completed = await WaitForAsync(
            client,
            value => value.ContainmentRuns.Any(item =>
                item.Id == queued.Id && item.Status == "succeededWithPendingValidation"));
        Assert.Equal(
            "succeededWithPendingValidation",
            completed.ContainmentRuns.Single(item => item.Id == queued.Id).Status);
        var refreshed = await FindUserAsync(client, "Mila Jansen");
        Assert.Equal("disabled", refreshed.Status);

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var artifact = await database.SecurityEvidenceArtifacts.AsNoTracking()
            .SingleAsync(item => item.Id == evidence.Id);
        var protectedText = Encoding.UTF8.GetString(artifact.EncryptedPayload);
        Assert.DoesNotContain("Mila Jansen", protectedText, StringComparison.Ordinal);
        Assert.DoesNotContain("Containment acceptance evidence", protectedText, StringComparison.Ordinal);
        Assert.NotEqual(artifact.ContentHash, Convert.ToHexString(artifact.EncryptedPayload));
        var chain = await database.SecurityEvidenceChainEvents
            .SingleAsync(item => item.ArtifactId == evidence.Id);
        Assert.Equal(
            0,
            chain.OccurredAt.UtcDateTime.Ticks % TimeSpan.TicksPerMicrosecond);
        chain.EventType = "tampered";
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => database.SaveChangesAsync());

        var audits = await database.AuditEvents.AsNoTracking()
            .Where(item => item.CorrelationId == queued.CorrelationId
                || item.TargetId == evidence.Id.ToString("D"))
            .ToListAsync();
        Assert.Contains(audits, item => item.EventType == "SecurityEvidenceCaptured");
        Assert.Contains(audits, item => item.EventType == "SecurityContainmentQueued");
        Assert.Contains(
            await database.AuditEvents.AsNoTracking()
                .Where(item => item.TenantId == McopConstants.MockTenantId)
                .ToListAsync(),
            item => item.EventType == "SecurityEvidenceMetadataAccessed");
        Assert.All(audits, audit =>
        {
            Assert.DoesNotContain("accessToken", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("refreshToken", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Containment acceptance evidence", audit.PayloadJson, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task DegradedGraphAndPartialSync_DoNotDisableHealthyAzureOrCachedReads()
    {
        using var degradedFactory = new McopWebApplicationFactory("provider-unavailable");
        using var degradedClient = Client(degradedFactory);
        var degradedCsrf = await SessionAsync(degradedClient);
        await ConnectAzureAsync(degradedClient, degradedCsrf);
        _ = await StartSyncAsync(degradedClient, degradedCsrf, ["m365Health", "azureHealth"]);
        var degraded = await WaitForAsync(
            degradedClient,
            value =>
            {
                var graphRun = value.Sections.Single(item => item.Code == "m365Health").Runs
                    .FirstOrDefault();
                var azureRun = value.Sections.Single(item => item.Code == "azureHealth").Runs
                    .FirstOrDefault();
                return graphRun?.Status == "failed" && azureRun?.Status == "succeeded";
            });
        Assert.Equal(
            "unavailable",
            degraded.Providers.Single(item => item.Code == McopConstants.GraphProviderCode).Status);
        Assert.NotEmpty(degraded.Sections.Single(item => item.Code == "azureHealth").Items);

        using var partialFactory = new McopWebApplicationFactory("partial-sync");
        using var partialClient = Client(partialFactory);
        var partialCsrf = await SessionAsync(partialClient);
        _ = await StartSyncAsync(partialClient, partialCsrf, ["defenderIncidents"]);
        var partial = await WaitForAsync(
            partialClient,
            value => value.Sections.Single(item => item.Code == "defenderIncidents").Runs
                .Any(run => run.Status == "partiallySucceeded"));
        var defender = partial.Sections.Single(item => item.Code == "defenderIncidents");
        Assert.Single(defender.Items);
        Assert.Contains(
            defender.Runs.SelectMany(run => run.Errors),
            error => error.Code == "partialPageFailure");
    }

    [Fact]
    public async Task TenantIsolationRoleBoundaryAndIncidentTransitions_FailClosed()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await SetModeAsync(client, csrf, "change");
        var target = await FindUserAsync(client, "Mila Jansen");
        var incident = await CreateIncidentAsync(client, csrf, target.Id);

        using (var invalid = new HttpRequestMessage(
                   HttpMethod.Put,
                   $"/api/v1/security/incidents/{incident.Id:D}/status")
        {
            Content = JsonContent.Create(new
            {
                status = "closed",
                reason = "Direct sluiten is niet toegestaan.",
                rowVersion = incident.RowVersion
            })
        })
        {
            invalid.Headers.Add("X-CSRF-Token", csrf);
            using var response = await client.SendAsync(invalid);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }

        var staleEvidence = await CaptureEvidenceAsync(
            client,
            csrf,
            incident.Id,
            target.Id);
        var stalePreview = await PreviewContainmentAsync(
            client,
            csrf,
            incident.Id,
            target.Id,
            staleEvidence.Id);
        using (var staleScope = factory.Services.CreateScope())
        {
            var staleDatabase = staleScope.ServiceProvider.GetRequiredService<McopDbContext>();
            var changedTarget = await staleDatabase.ManagedObjects.SingleAsync(
                item => item.Id == target.Id);
            changedTarget.ProviderVersion++;
            await staleDatabase.SaveChangesAsync();
        }
        using (var staleExecute = new HttpRequestMessage(
                   HttpMethod.Post,
                   "/api/v1/security/containment-runs")
        {
            Content = JsonContent.Create(new
            {
                previewId = stalePreview.Id,
                fingerprint = stalePreview.Fingerprint,
                confirmationText = stalePreview.ConfirmationText
            })
        })
        {
            staleExecute.Headers.Add("X-CSRF-Token", csrf);
            using var response = await client.SendAsync(staleExecute);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal(
                "securityContainment.previewStale",
                problem.GetProperty("code").GetString());
        }

        var protectedTarget = await FindUserAsync(client, "Emergency Access 01");
        var protectedEvidence = await CaptureEvidenceAsync(
            client,
            csrf,
            incident.Id,
            protectedTarget.Id);
        using (var protectedPreview = new HttpRequestMessage(
                   HttpMethod.Post,
                   $"/api/v1/security/incidents/{incident.Id:D}/containment/preview")
        {
            Content = JsonContent.Create(new
            {
                targetObjectId = protectedTarget.Id,
                evidenceArtifactId = protectedEvidence.Id
            })
        })
        {
            protectedPreview.Headers.Add("X-CSRF-Token", csrf);
            using var response = await client.SendAsync(protectedPreview);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal(
                "securityContainment.protectedObject",
                problem.GetProperty("code").GetString());
        }

        var otherTenantId = Guid.NewGuid();
        var auditorId = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        database.Tenants.Add(new Tenant
        {
            Id = otherTenantId,
            ExternalTenantId = "security-other.example",
            DisplayName = "Other Security Tenant",
            PrimaryDomain = "security-other.example",
            Environment = "test",
            Mode = "change",
            Cloud = "public",
            CreatedAt = DateTimeOffset.UtcNow,
            ConcurrencyVersion = 1
        });
        database.SecurityIncidents.Add(new SecurityIncident
        {
            Id = Guid.NewGuid(),
            TenantId = otherTenantId,
            CreatedBy = McopConstants.MockActorId,
            Code = "INC-OTHER-MUST-NOT-LEAK",
            Title = "MUST NOT LEAK",
            Severity = "critical",
            Status = "active",
            SourceType = "manual",
            Summary = "Cross-tenant negative fixture.",
            AffectedObjectsJson = "[]",
            ProviderReferencesJson = "[]",
            CorrelationId = "cross-tenant",
            RowVersion = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        database.PlatformUsers.Add(new PlatformUser
        {
            Id = auditorId,
            TenantId = McopConstants.MockTenantId,
            DisplayName = "Security Auditor",
            Email = "security-auditor@northwind.example",
            DirectoryExternalId = "mock-security-auditor",
            RolesJson = JsonSerializer.Serialize(
                new[] { McopConstants.AuditorRole },
                JsonOptions)
        });
        database.TenantAccessGrants.Add(TenantGrantTestData.Create(
            auditorId,
            ["security"],
            ["read"]));
        await database.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<ICapabilityRefreshService>()
            .RefreshAsync(
                McopConstants.MockTenantId,
                auditorId,
                [McopConstants.AuditorRole],
                "change",
                CancellationToken.None);
        var service = scope.ServiceProvider.GetRequiredService<SecurityOperationsService>();
        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        using (actorScope.Push(new ActorContext(
                   auditorId,
                   "mock-security-auditor",
                   "Security Auditor",
                   "security-auditor@northwind.example",
                   [McopConstants.AuditorRole])))
        {
            var readable = await service.GetSnapshotAsync(
                "security-auditor-read",
                CancellationToken.None);
            Assert.DoesNotContain(readable.Incidents, item => item.Title == "MUST NOT LEAK");
            var forbidden = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.StartSyncAsync(
                    new SecurityOperationsSyncRequestDto(["m365Health"]),
                    "auditor-cannot-sync",
                    CancellationToken.None));
            Assert.Equal("authorization.readOnlyRole", forbidden.Code);
        }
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

    private static async Task SetModeAsync(HttpClient client, string csrf, string mode)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
        {
            Content = JsonContent.Create(new
            {
                mode,
                reason = "Security Operations integration acceptance"
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    private static async Task ConnectAzureAsync(HttpClient client, string csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/providers/azure/connect")
        {
            Content = JsonContent.Create(new
            {
                authMode = "delegated",
                requestedCapabilityGroups = new[] { "resource-read", "vm-operate" },
                returnUrl = "/security/operations"
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var flow = await response.Content.ReadFromJsonAsync<AuthFlowReferenceDto>(JsonOptions);
        using var callback = await client.GetAsync(new Uri(flow!.AuthorizationUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
    }

    private static async Task<CollaborationSyncBatchDto> StartSyncAsync(
        HttpClient client,
        string csrf,
        IReadOnlyList<string> sections)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/security/operations/sync")
        {
            Content = JsonContent.Create(new { sections })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CollaborationSyncBatchDto>(
            JsonOptions))!;
    }

    private static async Task<SecurityIncidentDto> CreateIncidentAsync(
        HttpClient client,
        string csrf,
        Guid targetId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/security/incidents")
        {
            Content = JsonContent.Create(new
            {
                title = "Suspicious account activity",
                severity = "high",
                summary = "Multiple correlated signals require operator-led containment.",
                sourceType = "manual",
                affectedObjectIds = new[] { targetId },
                providerReferences = Array.Empty<string>()
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SecurityIncidentDto>(JsonOptions))!;
    }

    private static async Task<SecurityEvidenceMetadataDto> CaptureEvidenceAsync(
        HttpClient client,
        string csrf,
        Guid incidentId,
        Guid targetId)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/security/incidents/{incidentId:D}/evidence")
        {
            Content = JsonContent.Create(new
            {
                targetObjectId = targetId,
                purpose = "Containment acceptance evidence",
                retainUntil = DateTimeOffset.UtcNow.AddDays(30),
                legalHold = false
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SecurityEvidenceMetadataDto>(
            JsonOptions))!;
    }

    private static async Task<SecurityContainmentPreviewDto> PreviewContainmentAsync(
        HttpClient client,
        string csrf,
        Guid incidentId,
        Guid targetId,
        Guid evidenceId)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/security/incidents/{incidentId:D}/containment/preview")
        {
            Content = JsonContent.Create(new
            {
                targetObjectId = targetId,
                evidenceArtifactId = evidenceId
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SecurityContainmentPreviewDto>(
            JsonOptions))!;
    }

    private static async Task<ManagedObjectSummaryDto> FindUserAsync(
        HttpClient client,
        string name)
    {
        var collection = await client.GetFromJsonAsync<ObjectCollectionDto>(
            $"/api/v1/users?q={Uri.EscapeDataString(name)}",
            JsonOptions);
        Assert.NotNull(collection);
        return collection.Items.Single(item => item.DisplayName == name);
    }

    private static async Task<SecurityOperationsSnapshotDto> WaitForAsync(
        HttpClient client,
        Func<SecurityOperationsSnapshotDto, bool> completed)
    {
        SecurityOperationsSnapshotDto? latest = null;
        for (var attempt = 0; attempt < 300; attempt++)
        {
            latest = await client.GetFromJsonAsync<SecurityOperationsSnapshotDto>(
                "/api/v1/security/operations",
                JsonOptions);
            if (latest is not null && completed(latest))
            {
                return latest;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"Security Operations werd niet terminal. Laatste state: {JsonSerializer.Serialize(latest, JsonOptions)}");
    }
}
