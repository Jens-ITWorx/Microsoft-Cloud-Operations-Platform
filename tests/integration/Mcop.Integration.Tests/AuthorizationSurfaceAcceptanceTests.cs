using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class AuthorizationSurfaceAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SearchAndExactDetail_ApplyDenyByDefaultPolicyAndHideDeletedObjects()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var group = await database.ManagedObjects.FirstAsync(item =>
            item.TenantId == McopConstants.MockTenantId && item.ObjectType == "identity.group");
        var deletedUser = await database.ManagedObjects.FirstAsync(item =>
            item.TenantId == McopConstants.MockTenantId && item.ObjectType == "identity.user");
        deletedUser.DeletedAt = DateTimeOffset.UtcNow;
        var unknown = ManagedObject("future.secret", "DENY-BY-DEFAULT-MUST-NOT-LEAK");
        database.ManagedObjects.Add(unknown);
        await database.SaveChangesAsync();

        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var platform = scope.ServiceProvider.GetRequiredService<M1PlatformService>();
        var identity = scope.ServiceProvider.GetRequiredService<M3IdentityService>();
        using (actorScope.Push(Actor([McopConstants.PlatformAdministratorRole])))
        {
            var search = await platform.SearchAsync("*", 200, CancellationToken.None);
            Assert.DoesNotContain(search.Items, item => item.Id == group.Id);
            Assert.DoesNotContain(search.Items, item => item.Id == deletedUser.Id);
            Assert.DoesNotContain(search.Items, item => item.Id == unknown.Id);

            await AssertNotFoundAsync(() => platform.GetObjectAsync(group.Id, CancellationToken.None));
            await AssertNotFoundAsync(() => platform.GetObjectAsync(unknown.Id, CancellationToken.None));
            await AssertNotFoundAsync(() => platform.GetObjectAsync(deletedUser.Id, CancellationToken.None));
            await AssertNotFoundAsync(() => identity.GetIdentityObjectAsync(deletedUser.Id, CancellationToken.None));
        }

        using (actorScope.Push(Actor([McopConstants.CloudAdministratorRole])))
        {
            var readableGroup = await platform.GetObjectAsync(group.Id, CancellationToken.None);
            Assert.Equal("identity.group", readableGroup.ObjectType);
        }
    }

    [Fact]
    public async Task ObjectRelationships_RequireSourceAccessAndHideUnreadableTargets()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var user = await database.ManagedObjects.FirstAsync(item =>
            item.TenantId == McopConstants.MockTenantId
            && item.ObjectType == "identity.user"
            && item.DeletedAt == null);
        var readableTarget = ManagedObject("identity.group", "Relationship Readable Target");
        var unreadableTarget = ManagedObject("future.secret", "RELATIONSHIP-TARGET-MUST-NOT-LEAK");
        database.ManagedObjects.AddRange(readableTarget, unreadableTarget);
        database.ManagedRelationships.AddRange(
            Relationship(user.Id, readableTarget.Id, "MEMBER_OF"),
            Relationship(user.Id, unreadableTarget.Id, "MEMBER_OF"));
        await database.SaveChangesAsync();

        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var platform = scope.ServiceProvider.GetRequiredService<M1PlatformService>();
        using (actorScope.Push(Actor([McopConstants.CloudAdministratorRole])))
        {
            var relationships = await platform.ListObjectRelationshipsAsync(
                user.Id,
                CancellationToken.None);

            Assert.Contains(relationships.Items, item => item.TargetObjectId == readableTarget.Id);
            // Een relatie mag geen naam of type prijsgeven van een object dat de
            // actor niet rechtstreeks mag opvragen.
            Assert.DoesNotContain(relationships.Items, item => item.TargetObjectId == unreadableTarget.Id);
            Assert.DoesNotContain(
                "RELATIONSHIP-TARGET-MUST-NOT-LEAK",
                JsonSerializer.Serialize(relationships, JsonOptions),
                StringComparison.Ordinal);
            Assert.Equal(relationships.Items.Count, relationships.Page.Count);
        }

        // Zonder leesrecht op het bronobject is het endpoint niet te onderscheiden
        // van een onbestaand object.
        using (actorScope.Push(Actor([])))
        {
            await AssertNotFoundAsync(() =>
                platform.ListObjectRelationshipsAsync(user.Id, CancellationToken.None));
        }
    }

    private static ManagedRelationship Relationship(Guid sourceId, Guid targetId, string relationshipType) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = McopConstants.MockTenantId,
        SourceObjectId = sourceId,
        TargetObjectId = targetId,
        RelationshipType = relationshipType,
        ProjectionType = "direct",
        Coverage = "complete",
        PropertiesJson = "{}",
        ProviderCode = McopConstants.MockProviderCode,
        CollectedAt = DateTimeOffset.UtcNow,
        FreshUntil = DateTimeOffset.UtcNow.AddMinutes(30)
    };

    [Fact]
    public async Task LegacyActionJobAndWorkerReads_AreOwnerOrCatalogRoleBound()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var ownRun = ActionRun(McopConstants.MockActorId, "own");
        var foreignRun = ActionRun(Guid.NewGuid(), "foreign");
        var ownJob = Job(ownRun, "own");
        var foreignJob = Job(foreignRun, "foreign");
        database.ActionRuns.AddRange(ownRun, foreignRun);
        database.Jobs.AddRange(ownJob, foreignJob);
        await database.SaveChangesAsync();

        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<M1PlatformService>();
        using (actorScope.Push(Actor([])))
        {
            Assert.Equal(ownRun.Id, (await service.GetActionRunAsync(ownRun.Id, CancellationToken.None)).Id);
            Assert.Equal(ownJob.Id, (await service.GetJobAsync(ownJob.Id, CancellationToken.None)).Id);
            await AssertNotFoundAsync(() => service.GetActionRunAsync(foreignRun.Id, CancellationToken.None));
            await AssertNotFoundAsync(() => service.GetJobAsync(foreignJob.Id, CancellationToken.None));
            var jobs = await service.ListJobsAsync(200, CancellationToken.None);
            Assert.Contains(jobs.Items, item => item.Id == ownJob.Id);
            Assert.DoesNotContain(jobs.Items, item => item.Id == foreignJob.Id);
            Assert.Equal(403, (await Assert.ThrowsAsync<McopProblemException>(() =>
                service.ListWorkersAsync(CancellationToken.None))).Status);
        }

        using (actorScope.Push(Actor([McopConstants.CloudAdministratorRole])))
        {
            Assert.Equal(foreignJob.Id, (await service.GetJobAsync(foreignJob.Id, CancellationToken.None)).Id);
            Assert.Equal(403, (await Assert.ThrowsAsync<McopProblemException>(() =>
                service.ListWorkersAsync(CancellationToken.None))).Status);
        }

        using (actorScope.Push(Actor([McopConstants.PlatformAdministratorRole])))
        {
            await service.ListWorkersAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ActionRunCancellation_IsOwnerBoundIdempotentAndStopsAtTheProviderBoundary()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var ownRun = ActionRun(McopConstants.MockActorId, "cancel-own");
        var foreignRun = ActionRun(Guid.NewGuid(), "cancel-foreign");
        var settledRun = ActionRun(McopConstants.MockActorId, "cancel-settled");
        settledRun.Status = "pendingExternal";
        var ownJob = Job(ownRun, "cancel-own");
        database.ActionRuns.AddRange(ownRun, foreignRun, settledRun);
        database.Jobs.Add(ownJob);
        await database.SaveChangesAsync();

        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<M1PlatformService>();
        using (actorScope.Push(Actor([])))
        {
            var operation = await service.CancelActionRunAsync(
                ownRun.Id,
                "cancel-own-correlation",
                CancellationToken.None);
            Assert.Equal(ownRun.Id, operation.Id);
            Assert.Equal($"/api/v1/action-runs/{ownRun.Id:D}", operation.StatusUrl);

            // Nogmaals annuleren blijft toegestaan: de aanvraag is idempotent.
            await service.CancelActionRunAsync(ownRun.Id, "cancel-own-again", CancellationToken.None);

            // Een run van een andere actor is niet te onderscheiden van onbestaand.
            await AssertNotFoundAsync(() =>
                service.CancelActionRunAsync(foreignRun.Id, "cancel-foreign", CancellationToken.None));

            // Voorbij de providergrens is annuleren een belofte die MCOP niet kan
            // waarmaken; dat wordt geweigerd in plaats van stilzwijgend genegeerd.
            var settled = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.CancelActionRunAsync(settledRun.Id, "cancel-settled", CancellationToken.None));
            Assert.Equal(409, settled.Status);
            Assert.Equal("actionRun.notCancellable", settled.Code);
        }

        database.ChangeTracker.Clear();
        var persistedRun = await database.ActionRuns.AsNoTracking()
            .SingleAsync(item => item.Id == ownRun.Id);
        var persistedJob = await database.Jobs.AsNoTracking()
            .SingleAsync(item => item.Id == ownJob.Id);
        Assert.Equal("cancelRequested", persistedRun.Status);
        Assert.Equal("cancelRequested", persistedJob.Status);
        Assert.True(await database.AuditEvents.AsNoTracking()
            .AnyAsync(item => item.EventType == "ActionCancellationRequested"
                && item.TargetId == ownRun.Id.ToString("D")));
        // De onaangeroerde run mag niet zijn meegesleept.
        Assert.Equal(
            "pendingExternal",
            (await database.ActionRuns.AsNoTracking().SingleAsync(item => item.Id == settledRun.Id)).Status);
    }

    [Fact]
    public async Task GeneralSettings_AreRoleBoundAuditedAndNeverChangeTheActiveMode()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<PlatformSetupService>();
        var modeBefore = (await database.Tenants.AsNoTracking()
            .SingleAsync(item => item.Id == McopConstants.MockTenantId)).Mode;

        // Lezen mag een Auditor; wijzigen niet.
        using (actorScope.Push(Actor([McopConstants.AuditorRole])))
        {
            var readable = await service.GetGeneralSettingsAsync(Actor([McopConstants.AuditorRole]), CancellationToken.None);
            Assert.Equal("read-only", readable.DefaultMode);
            Assert.Equal(15, readable.ExportRetentionMinutes);

            await AssertForbiddenAsync(() => service.UpdateGeneralSettingsAsync(
                Update("change", "Auditor mag dit niet wijzigen."),
                Actor([McopConstants.AuditorRole]),
                "settings-auditor",
                CancellationToken.None));
        }

        using (actorScope.Push(Actor([McopConstants.PlatformAdministratorRole])))
        {
            var administrator = Actor([McopConstants.PlatformAdministratorRole]);

            // Een reden is verplicht: de wijziging moet controleerbaar blijven.
            var missingReason = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.UpdateGeneralSettingsAsync(
                    Update("change", "kort"),
                    administrator,
                    "settings-reason",
                    CancellationToken.None));
            Assert.Equal("settings.reasonRequired", missingReason.Code);

            var updated = await service.UpdateGeneralSettingsAsync(
                Update("change", "Standaardmodus verhoogd na goedkeuring."),
                administrator,
                "settings-update",
                CancellationToken.None);
            Assert.Equal("change", updated.DefaultMode);
            Assert.Equal(45, updated.ExportRetentionMinutes);
            Assert.Equal(120, updated.AuditRetentionDays);
        }

        database.ChangeTracker.Clear();
        // De securitygrens: de standaardmodus voor nieuwe sessies is gewijzigd,
        // de actieve tenantmodus niet. Die blijft alleen via /context/mode gaan.
        Assert.Equal(
            modeBefore,
            (await database.Tenants.AsNoTracking().SingleAsync(item => item.Id == McopConstants.MockTenantId)).Mode);
        Assert.True(await database.AuditEvents.AsNoTracking()
            .AnyAsync(item => item.EventType == "PlatformSettingsUpdated"));
    }

    private static GeneralSettingsUpdateDto Update(string defaultMode, string reason) =>
        new(defaultMode, "nl-BE", "Europe/Brussels", 45, 120, reason);

    [Fact]
    public async Task SyncSettings_AreRoleBoundAndTheFreshnessWindowTakesEffect()
    {
        using var factory = new McopWebApplicationFactory();
        var administrator = Actor([McopConstants.PlatformAdministratorRole]);

        using (var scope = factory.Services.CreateScope())
        {
            var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
            var service = scope.ServiceProvider.GetRequiredService<PlatformSetupService>();
            using (actorScope.Push(Actor([McopConstants.AuditorRole])))
            {
                var readable = await service.GetSyncSettingsAsync(
                    Actor([McopConstants.AuditorRole]),
                    CancellationToken.None);
                Assert.Equal(30, readable.FreshnessMinutes);

                await AssertForbiddenAsync(() => service.UpdateSyncSettingsAsync(
                    new SyncSettingsUpdateDto(90, "Auditor mag dit niet wijzigen."),
                    Actor([McopConstants.AuditorRole]),
                    "sync-auditor",
                    CancellationToken.None));
            }

            using (actorScope.Push(administrator))
            {
                var invalid = await Assert.ThrowsAsync<McopProblemException>(() =>
                    service.UpdateSyncSettingsAsync(
                        new SyncSettingsUpdateDto(4, "Buiten het toegestane bereik."),
                        administrator,
                        "sync-invalid",
                        CancellationToken.None));
                Assert.Equal("settings.freshnessInvalid", invalid.Code);

                var updated = await service.UpdateSyncSettingsAsync(
                    new SyncSettingsUpdateDto(90, "Freshnessvenster verruimd na overleg."),
                    administrator,
                    "sync-update",
                    CancellationToken.None);
                Assert.Equal(90, updated.FreshnessMinutes);
            }
        }

        // Een verse scope leest het nieuwe beleid: het venster stuurt de
        // werkelijke geldigheid van een verzamelde projectie, niet alleen de
        // weergave ervan.
        using (var scope = factory.Services.CreateScope())
        {
            var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
            using var _ = actorScope.Push(administrator);
            var identityStore = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var externalId = $"freshness-{Guid.NewGuid():N}";
            var collectedAt = DateTimeOffset.UtcNow;
            await identityStore.UpsertLiveObjectAsync(
                McopConstants.MockTenantId,
                McopConstants.GraphProviderCode,
                new ProviderInventoryObject(
                    externalId,
                    "identity.user",
                    "Freshness Probe",
                    $"{externalId}@example.test",
                    "active",
                    "cloud",
                    "low",
                    "healthy",
                    AccountEnabled: true,
                    IsPrivileged: false,
                    new Dictionary<string, object?>(),
                    ProviderVersion: 1),
                collectedAt,
                CancellationToken.None);

            var stored = await database.ManagedObjects.AsNoTracking()
                .SingleAsync(item => item.TenantId == McopConstants.MockTenantId
                    && item.ExternalId == externalId);
            var window = stored.FreshUntil - stored.CollectedAt;
            Assert.Equal(90, window.TotalMinutes, 1);
        }
    }

    [Fact]
    public async Task ProviderConfiguration_RequiresPlatformAdministratorAndCallbackRevalidatesRole()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<M2PlatformService>();
        var request = new ProviderConnectRequest("delegated", ["identity-read"], "/settings/providers");

        using (actorScope.Push(Actor([McopConstants.CloudAdministratorRole])))
        {
            var denied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.ConnectProviderAsync("graph", request, "provider-cloud-denied", CancellationToken.None));
            Assert.Equal("authorization.providerConfigureRequired", denied.Code);
        }

        AuthFlowReferenceDto flow;
        using (actorScope.Push(Actor([McopConstants.PlatformAdministratorRole])))
        {
            flow = await service.ConnectProviderAsync(
                "graph",
                request,
                "provider-platform-start",
                CancellationToken.None);
        }

        using (actorScope.Push(Actor(
                   [McopConstants.PlatformAdministratorRole],
                   authenticationMethod: "demo")))
        {
            var denied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.CompleteProviderConnectionAsync(
                    "graph",
                    ReadQuery(flow.AuthorizationUrl!, "state"),
                    "mock-success",
                    null,
                    "provider-demo-revalidation",
                    CancellationToken.None));
            Assert.Equal("demo.readOnly", denied.Code);
        }

        using (actorScope.Push(Actor([McopConstants.CloudAdministratorRole])))
        {
            var denied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.CompleteProviderConnectionAsync(
                    "graph",
                    ReadQuery(flow.AuthorizationUrl!, "state"),
                    "mock-success",
                    null,
                    "provider-role-revalidation",
                    CancellationToken.None));
            Assert.Equal("authorization.providerConfigureRequired", denied.Code);
        }

        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.Equal(
            "pending",
            (await database.ProviderAuthFlows.AsNoTracking().SingleAsync(item => item.Id == flow.FlowId)).Status);
    }

    [Fact]
    public async Task ExportStatusTokenAndDownload_ReauthorizeRequesterDatasetRoleAndClassification()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var secondActorId = Guid.NewGuid();
        database.PlatformUsers.Add(new PlatformUser
        {
            Id = secondActorId,
            TenantId = McopConstants.MockTenantId,
            DisplayName = "Second Cloud Operator",
            Email = "second-cloud@example.invalid",
            DirectoryExternalId = $"second-cloud-{secondActorId:N}",
            RolesJson = JsonSerializer.Serialize(new[] { McopConstants.CloudAdministratorRole }, JsonOptions)
        });
        database.TenantAccessGrants.Add(Grant(secondActorId));
        var jobExport = Export("jobs", "internal", McopConstants.MockActorId);
        var badClassification = Export("jobs", "confidential", McopConstants.MockActorId);
        var supportBundle = Export("supportBundle", "confidential", McopConstants.MockActorId, "zip");
        database.OperationalExports.AddRange(jobExport, badClassification, supportBundle);
        await database.SaveChangesAsync();

        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<M9OperationsService>();
        using (actorScope.Push(Actor([McopConstants.AuditorRole])))
        {
            await AssertForbiddenAsync(() => service.GetExportAsync(jobExport.Id, CancellationToken.None));
            await AssertForbiddenAsync(() => service.CreateDownloadTokenAsync(
                jobExport.Id, "export-auditor-token", CancellationToken.None));
            await AssertForbiddenAsync(() => service.DownloadAsync(
                jobExport.Id, "not-a-real-grant", "export-auditor-download", CancellationToken.None));
        }

        using (actorScope.Push(Actor([McopConstants.CloudAdministratorRole])))
        {
            Assert.Equal(jobExport.Id, (await service.GetExportAsync(jobExport.Id, CancellationToken.None)).Id);
            await AssertForbiddenAsync(() => service.GetExportAsync(badClassification.Id, CancellationToken.None));
            await AssertForbiddenAsync(() => service.GetExportAsync(supportBundle.Id, CancellationToken.None));
        }

        using (actorScope.Push(Actor(
                   [McopConstants.CloudAdministratorRole],
                   secondActorId,
                   $"second-cloud-{secondActorId:N}")))
        {
            await AssertNotFoundAsync(() => service.GetExportAsync(jobExport.Id, CancellationToken.None));
            await AssertNotFoundAsync(() => service.CreateDownloadTokenAsync(
                jobExport.Id, "export-second-token", CancellationToken.None));
            await AssertNotFoundAsync(() => service.DownloadAsync(
                jobExport.Id, "not-a-real-grant", "export-second-download", CancellationToken.None));
        }

        using (actorScope.Push(Actor([McopConstants.PlatformAdministratorRole])))
        {
            Assert.Equal(
                supportBundle.Id,
                (await service.GetExportAsync(supportBundle.Id, CancellationToken.None)).Id);
        }
    }

    [Fact]
    public async Task PlatformAdministrator_CannotCreateIncidentsOrCaptureEvidence()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<SecurityOperationsService>();
        using var pushed = actorScope.Push(Actor([McopConstants.PlatformAdministratorRole]));

        await AssertForbiddenAsync(() => service.CreateIncidentAsync(
            new SecurityIncidentCreateDto(
                "Platform role must not write",
                "high",
                "Platform configuration privilege is not a Security Operations business write grant.",
                "manual",
                null,
                [],
                []),
            "security-platform-incident-denied",
            CancellationToken.None));
        await AssertForbiddenAsync(() => service.CaptureEvidenceAsync(
            Guid.NewGuid(),
            new SecurityEvidenceCaptureDto(
                null,
                "Platform role must not capture business evidence.",
                DateTimeOffset.UtcNow.AddDays(7),
                false),
            "security-platform-evidence-denied",
            CancellationToken.None));
    }

    [Fact]
    public async Task BulkImport_RequiresCloudLicenseWriteAndEnforcesActorQuota()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<BulkLicensingService>();
        var request = new BulkLicenseImportRequestDto(
            "bounded.csv",
            "user,operation,skuId,reason\nuser@example.invalid,assign,sku,Bounded import test");
        using (actorScope.Push(Actor([McopConstants.PlatformAdministratorRole])))
        {
            var denied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.ImportAsync(request, "bulk-platform-denied", CancellationToken.None));
            Assert.Equal("authorization.cloudAdministratorRequired", denied.Code);
        }

        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var actorWithoutCapability = Guid.NewGuid();
        var actorWithoutCapabilityExternalId = $"bulk-no-capability-{actorWithoutCapability:N}";
        database.PlatformUsers.Add(new PlatformUser
        {
            Id = actorWithoutCapability,
            TenantId = McopConstants.MockTenantId,
            DisplayName = "Cloud Operator Without License Capability",
            Email = "bulk-no-capability@example.invalid",
            DirectoryExternalId = actorWithoutCapabilityExternalId,
            RolesJson = JsonSerializer.Serialize(new[] { McopConstants.CloudAdministratorRole }, JsonOptions)
        });
        database.TenantAccessGrants.Add(Grant(actorWithoutCapability));
        await database.SaveChangesAsync();
        using (actorScope.Push(Actor(
                   [McopConstants.CloudAdministratorRole],
                   actorWithoutCapability,
                   actorWithoutCapabilityExternalId)))
        {
            var denied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.ImportAsync(request, "bulk-capability-denied", CancellationToken.None));
            Assert.Equal("capability.licenseWriteUnavailable", denied.Code);
        }

        var now = DateTimeOffset.UtcNow;
        var actorQuotaRuns = Enumerable.Range(0, 20).Select(index =>
            BulkRun(McopConstants.MockActorId, now.AddSeconds(-index), $"quota-{index}"));
        database.BulkLicenseRuns.AddRange(actorQuotaRuns);
        await database.SaveChangesAsync();
        using (actorScope.Push(Actor([McopConstants.CloudAdministratorRole])))
        {
            var denied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.ImportAsync(request, "bulk-quota-denied", CancellationToken.None));
            Assert.Equal(429, denied.Status);
            Assert.Equal("bulk.importQuotaExceeded", denied.Code);
        }

        database.BulkLicenseRuns.RemoveRange(await database.BulkLicenseRuns
            .Where(item => item.CorrelationId.StartsWith("bulk-quota-"))
            .ToListAsync());
        database.BulkLicenseRuns.AddRange(Enumerable.Range(0, 100).Select(index =>
            BulkRun(Guid.NewGuid(), now.AddSeconds(-index), $"tenant-quota-{index}")));
        await database.SaveChangesAsync();
        using (actorScope.Push(Actor([McopConstants.CloudAdministratorRole])))
        {
            var denied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.ImportAsync(request, "bulk-tenant-quota-denied", CancellationToken.None));
            Assert.Equal(429, denied.Status);
            Assert.Equal("bulk.importQuotaExceeded", denied.Code);
        }
    }

    [Fact]
    public async Task BulkImport_PrunesExpiredTerminalRunsAndAuditsRetention()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var expired = BulkRun(
            McopConstants.MockActorId,
            DateTimeOffset.UtcNow.AddDays(-8),
            "expired-retention",
            "completed");
        database.BulkLicenseRuns.Add(expired);
        database.BulkLicenseRows.Add(BulkRow(expired.Id));
        await database.SaveChangesAsync();

        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<BulkLicensingService>();
        using (actorScope.Push(Actor([McopConstants.CloudAdministratorRole])))
        {
            await service.ImportAsync(
                new BulkLicenseImportRequestDto(
                    "retention.csv",
                    "user,operation,skuId,reason\nuser@example.invalid,assign,sku,Retention test"),
                "bulk-retention-test",
                CancellationToken.None);
        }

        Assert.False(await database.BulkLicenseRuns.AnyAsync(item => item.Id == expired.Id));
        Assert.False(await database.BulkLicenseRows.AnyAsync(item => item.BulkRunId == expired.Id));
        Assert.True(await database.AuditEvents.AnyAsync(item =>
            item.TenantId == McopConstants.MockTenantId
            && item.EventType == "BulkLicenseRetentionPruned"));
    }

    private static ActorContext Actor(
        IReadOnlyList<string> roles,
        Guid? actorId = null,
        string? directoryExternalId = null,
        string? authenticationMethod = null) =>
        new(
            actorId ?? McopConstants.MockActorId,
            directoryExternalId ?? McopConstants.MockActorDirectoryExternalId,
            "Authorization Test Actor",
            "authorization-test@example.invalid",
            roles,
            AuthenticationMethod: authenticationMethod);

    private static ManagedObject ManagedObject(string objectType, string displayName) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = McopConstants.MockTenantId,
        ProviderCode = McopConstants.MockProviderCode,
        ExternalId = $"authorization-{Guid.NewGuid():N}",
        ObjectType = objectType,
        DisplayName = displayName,
        CanonicalName = displayName,
        Status = "active",
        SourceOfAuthority = "cloud",
        AccountEnabled = true,
        PropertiesJson = "{}",
        ProviderVersion = 1,
        InventoryVersion = 1,
        CollectedAt = DateTimeOffset.UtcNow,
        FreshUntil = DateTimeOffset.UtcNow.AddMinutes(30)
    };

    private static ActionRun ActionRun(Guid actorId, string suffix) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = McopConstants.MockTenantId,
        PreviewId = Guid.NewGuid(),
        ActorId = actorId,
        TargetId = Guid.NewGuid(),
        ActionCode = McopConstants.DisableUserActionCode,
        ActionVersion = 1,
        Status = "queued",
        IdempotencyKey = $"authorization-run-{suffix}-{Guid.NewGuid():N}",
        IntentHash = new string('a', 64),
        CorrelationId = $"authorization-run-{suffix}",
        TargetResultsJson = "[]",
        ValidationJson = "{}",
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static Job Job(ActionRun run, string suffix) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = run.TenantId,
        ActionRunId = run.Id,
        JobType = "action",
        Status = "queued",
        Provider = McopConstants.MockProviderCode,
        OperationCode = McopConstants.MockDisableUserOperationCode,
        OperationVersion = 1,
        ParametersJson = "{}",
        IdempotencyKey = $"authorization-job-{suffix}-{Guid.NewGuid():N}",
        ProgressJson = "{}",
        CorrelationId = run.CorrelationId,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static OperationalExport Export(
        string dataset,
        string classification,
        Guid requestedBy,
        string format = "csv") => new()
    {
        Id = Guid.NewGuid(),
        TenantId = McopConstants.MockTenantId,
        RequestedBy = requestedBy,
        Dataset = dataset,
        Format = format,
        Purpose = "Authorization revalidation acceptance",
        SelectionJson = JsonSerializer.Serialize(new { dataset }, JsonOptions),
        FieldsJson = "[]",
        Classification = classification,
        RedactionProfile = dataset == "supportBundle" ? "support-safe-v1" : "operational-v1",
        Status = "queued",
        CorrelationId = $"export-authorization-{Guid.NewGuid():N}",
        IdempotencyKey = $"export-authorization-{Guid.NewGuid():N}",
        IntentHash = new string('b', 64),
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15)
    };

    private static BulkLicenseRun BulkRun(
        Guid actorId,
        DateTimeOffset createdAt,
        string suffix,
        string status = "mapped") => new()
    {
        Id = Guid.NewGuid(),
        TenantId = McopConstants.MockTenantId,
        ActorId = actorId,
        Status = status,
        SourceName = $"{suffix}.csv",
        SourceHash = new string('c', 64),
        MappingJson = "{}",
        OptionsJson = "{}",
        CountsJson = "{}",
        CreatedAt = createdAt,
        UpdatedAt = createdAt,
        CorrelationId = $"bulk-{suffix}"
    };

    private static TenantAccessGrant Grant(Guid actorId)
    {
        var now = DateTimeOffset.UtcNow;
        return new TenantAccessGrant
        {
            Id = Guid.NewGuid(),
            ActorId = actorId,
            TenantId = McopConstants.MockTenantId,
            Status = "active",
            DelegationModel = "direct",
            DomainScopesJson = JsonSerializer.Serialize(new[] { "tenant" }, JsonOptions),
            ActionScopesJson = JsonSerializer.Serialize(
                new[] { "read", "compare", "plan", "execute" },
                JsonOptions),
            ResourceScopesJson = JsonSerializer.Serialize(new[] { "tenant" }, JsonOptions),
            CustomerApprovedAt = now,
            ExpiresAt = now.AddHours(1),
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static BulkLicenseRow BulkRow(Guid runId) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = McopConstants.MockTenantId,
        BulkRunId = runId,
        RowNumber = 2,
        InputJson = "{}",
        Operation = "assign",
        DisabledPlanIdsJson = "[]",
        CurrentStateJson = "{}",
        ProposedStateJson = "{}",
        ImpactJson = "{}",
        WarningsJson = "[]",
        BlockersJson = "[]",
        Fingerprint = string.Empty,
        Status = "completed",
        UpdatedAt = DateTimeOffset.UtcNow.AddDays(-8)
    };

    private static async Task AssertNotFoundAsync(Func<Task> action)
    {
        var problem = await Assert.ThrowsAsync<McopProblemException>(action);
        Assert.Equal(404, problem.Status);
    }

    private static async Task AssertForbiddenAsync(Func<Task> action)
    {
        var problem = await Assert.ThrowsAsync<McopProblemException>(action);
        Assert.Equal(403, problem.Status);
    }

    private static string ReadQuery(string url, string key)
    {
        foreach (var item in new Uri(url).Query.TrimStart('?')
                     .Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split('=', 2);
            if (Uri.UnescapeDataString(parts[0]) == key)
            {
                return Uri.UnescapeDataString(parts[1]);
            }
        }

        throw new Xunit.Sdk.XunitException($"Queryparameter {key} ontbreekt.");
    }
}
