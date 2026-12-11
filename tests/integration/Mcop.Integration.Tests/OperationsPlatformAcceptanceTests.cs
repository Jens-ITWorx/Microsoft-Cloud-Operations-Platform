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

public sealed class OperationsPlatformAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task NonCanonicalTenantMode_FailsClosedForOperationalConfiguration()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var tenant = await database.Tenants.SingleAsync(
                item => item.Id == McopConstants.MockTenantId);
            tenant.Mode = "readOnly";
            await database.SaveChangesAsync();
        }

        using var request = WriteRequest(
            HttpMethod.Post,
            "/api/v1/operations/maintenance-windows",
            csrf,
            new
            {
                name = "Restore mode fail-closed",
                startsAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                endsAt = DateTimeOffset.UtcNow.AddHours(1),
                timeZone = "Europe/Brussels",
                appliesTo = new[] { McopConstants.HealthWorkflowCode },
                reason = "Niet-canonieke restoremodus mag geen configuratiewrite toestaan"
            });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemBody>(JsonOptions);
        Assert.Equal("mode.planningRequired", problem!.Code);
        using var verificationScope = factory.Services.CreateScope();
        var verificationDatabase = verificationScope.ServiceProvider
            .GetRequiredService<McopDbContext>();
        Assert.False(await verificationDatabase.MaintenanceWindows.AnyAsync(
            item => item.Name == "Restore mode fail-closed"));
    }

    [Fact]
    public async Task HealthSchedule_IsDurableAcrossRestartAndUsesExistingWorkflowEngine()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"mcop-operations-restart-{Guid.NewGuid():N}.db");
        try
        {
            Guid scheduleId;
            using (var first = new McopWebApplicationFactory(
                       "healthy",
                       databasePath,
                       autoBootstrapMock: true))
            {
                using var client = first.CreateClient();
                var csrf = await SessionAsync(client);
                await SetModeAsync(client, csrf, "planning");
                var schedule = await CreateScheduleAsync(
                    client,
                    csrf,
                    new
                    {
                        name = "Persistente healthcheck",
                        scheduleType = "healthScan",
                        targetCode = McopConstants.HealthWorkflowCode,
                        targetVersion = McopConstants.HealthWorkflowVersion,
                        targetId = (Guid?)null,
                        input = new
                        {
                            scope = new[] { "identity", "groups", "platform" },
                            forceRefresh = false
                        },
                        timingKind = "once",
                        runAt = DateTimeOffset.UtcNow.AddMinutes(5),
                        repeatEveryMinutes = (int?)null,
                        timeZone = "Europe/Brussels",
                        maintenanceWindowId = (Guid?)null,
                        requiresApproval = false,
                        reason = "Restartduurzaamheid aantonen",
                        confirmationText = "SCHEDULE Persistente healthcheck"
                    });
                scheduleId = schedule.Id;
            }

            using (var second = new McopWebApplicationFactory(
                       "healthy",
                       databasePath,
                       autoBootstrapMock: true))
            {
                using var client = second.CreateClient();
                var csrf = await SessionAsync(client);
                await SetModeAsync(client, csrf, "planning");
                using var trigger = WriteRequest(
                    HttpMethod.Post,
                    $"/api/v1/operations/schedules/{scheduleId:D}/trigger",
                    csrf,
                    new { reason = "Na restart direct uitvoeren" });
                using var response = await client.SendAsync(trigger);
                response.EnsureSuccessStatusCode();
                var snapshot = await WaitForAsync(
                    client,
                    value => value.Occurrences.Any(item =>
                        item.ScheduleId == scheduleId && item.Status == "succeeded"));
                var occurrence = snapshot.Occurrences.Single(item =>
                    item.ScheduleId == scheduleId && item.Status == "succeeded");
                Assert.NotNull(occurrence.WorkflowRunId);
                Assert.Null(occurrence.ActionRunId);
                Assert.Null(occurrence.FailureCode);
                Assert.Contains(snapshot.Schedules, item =>
                    item.Id == scheduleId && item.Status == "completed" && !item.Enabled);

                using var scope = second.Services.CreateScope();
                var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
                var audit = await database.AuditEvents.SingleAsync(item =>
                    item.TargetId == occurrence.Id.ToString("D")
                    && item.EventType == "ScheduleOccurrenceAccepted");
                Assert.DoesNotContain("token", audit.PayloadJson, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("\"directProviderCall\":false", audit.PayloadJson, StringComparison.Ordinal);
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
    public async Task Approval_IsExactExpiringAndRequiresIndependentActor()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        await SetModeAsync(client, csrf, "planning");
        var window = await CreateWindowAsync(client, csrf, McopConstants.OffboardingWorkflowCode);
        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            userId = await database.ManagedObjects
                .Where(item => item.TenantId == McopConstants.MockTenantId
                    && item.ObjectType == "identity.user"
                    && item.Id != McopConstants.MockActorId)
                .Select(item => item.Id)
                .FirstAsync();
        }
        var schedule = await CreateScheduleAsync(
            client,
            csrf,
            new
            {
                name = "Goedgekeurde offboarding",
                scheduleType = "workflow",
                targetCode = McopConstants.OffboardingWorkflowCode,
                targetVersion = McopConstants.WorkflowVersion,
                targetId = (Guid?)null,
                input = new
                {
                    userObjectId = userId,
                    reason = "Onderhoud met onafhankelijke goedkeuring",
                    convertMailbox = false,
                    configureForwarding = false,
                    configureAutoReply = false
                },
                timingKind = "once",
                runAt = DateTimeOffset.UtcNow.AddMinutes(10),
                repeatEveryMinutes = (int?)null,
                timeZone = "Europe/Brussels",
                maintenanceWindowId = window.Id,
                requiresApproval = true,
                reason = "Onderhoudsvenster VM-restart",
                confirmationText = "SCHEDULE Goedgekeurde offboarding"
            });
        var snapshot = await client.GetFromJsonAsync<OperationsPlatformSnapshotDto>(
            "/api/v1/operations/platform",
            JsonOptions);
        var approval = Assert.Single(snapshot!.Approvals, item =>
            item.TargetId == schedule.Id && item.Status == "pending");

        using (var selfDecision = WriteRequest(
                   HttpMethod.Post,
                   $"/api/v1/operations/approvals/{approval.Id:D}/decision",
                   csrf,
                   new { decision = "approved", reason = "Zelf goedkeuren mag niet" }))
        using (var selfResponse = await client.SendAsync(selfDecision))
        {
            Assert.Equal(HttpStatusCode.Forbidden, selfResponse.StatusCode);
            var problem = await selfResponse.Content.ReadFromJsonAsync<ProblemBody>(JsonOptions);
            Assert.Equal("approval.separationRequired", problem!.Code);
        }

        var approverId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            database.PlatformUsers.Add(new PlatformUser
            {
                Id = approverId,
                TenantId = McopConstants.MockTenantId,
                DisplayName = "Dana Approver",
                Email = "dana.approver@northwind.example",
                DirectoryExternalId = "mock-directory-dana-approver",
                RolesJson = JsonSerializer.Serialize(new[] { McopConstants.CloudAdministratorRole })
            });
            database.TenantAccessGrants.Add(TenantGrantTestData.Create(
                approverId,
                ["configuration"],
                ["read", "execute"]));
            await database.SaveChangesAsync();
            var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
            var service = scope.ServiceProvider.GetRequiredService<OperationsPlatformService>();
            using (actorScope.Push(new ActorContext(
                       approverId,
                       "mock-directory-dana-approver",
                       "Dana Approver",
                       "dana.approver@northwind.example",
                       [McopConstants.CloudAdministratorRole])))
            {
                var approved = await service.DecideApprovalAsync(
                    approval.Id,
                    new ApprovalDecisionDto("approved", "Gecontroleerd maintenanceplan"),
                    "ops-independent-approval",
                    CancellationToken.None);
                Assert.Equal("approved", approved.Status);
                Assert.Equal(approverId, approved.ApproverId);
            }

            var persistedSchedule = await database.OperationalSchedules.SingleAsync(item =>
                item.Id == schedule.Id);
            persistedSchedule.IntentHash = new string('f', 64);
            await database.SaveChangesAsync();
        }

        using (var trigger = WriteRequest(
                   HttpMethod.Post,
                   $"/api/v1/operations/schedules/{schedule.Id:D}/trigger",
                   csrf,
                   new { reason = "Gewijzigde intent moet approval invalideren" }))
        using (var triggerResponse = await client.SendAsync(trigger))
        {
            triggerResponse.EnsureSuccessStatusCode();
        }
        var invalidated = await WaitForAsync(
            client,
            value => value.Approvals.Any(item =>
                    item.Id == approval.Id && item.Status == "invalidated")
                && value.Occurrences.Any(item =>
                    item.ScheduleId == schedule.Id && item.Status == "waitingApproval"));
        var replacement = Assert.Single(invalidated.Approvals, item =>
            item.TargetId == schedule.Id && item.Status == "pending");
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var persisted = await database.ApprovalRequests.SingleAsync(item => item.Id == replacement.Id);
            persisted.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await database.SaveChangesAsync();
            var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
            var service = scope.ServiceProvider.GetRequiredService<OperationsPlatformService>();
            using (actorScope.Push(new ActorContext(
                       approverId,
                       "mock-directory-dana-approver",
                       "Dana Approver",
                       "dana.approver@northwind.example",
                       [McopConstants.CloudAdministratorRole])))
            {
                var expired = await Assert.ThrowsAsync<McopProblemException>(() =>
                    service.DecideApprovalAsync(
                        replacement.Id,
                        new ApprovalDecisionDto("approved", "Deze approval is te laat"),
                        "ops-expired-approval",
                        CancellationToken.None));
                Assert.Equal("approval.expired", expired.Code);
            }
        }
    }

    [Fact]
    public async Task MaintenanceWindow_GatesOccurrenceAndApprovalDoesNotGrantChangeMode()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        await SetModeAsync(client, csrf, "planning");
        var futureWindow = await CreateWindowAsync(
            client,
            csrf,
            McopConstants.OffboardingWorkflowCode,
            DateTimeOffset.UtcNow.AddMinutes(30),
            DateTimeOffset.UtcNow.AddMinutes(90));
        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            userId = await database.ManagedObjects
                .Where(item => item.TenantId == McopConstants.MockTenantId
                    && item.ObjectType == "identity.user"
                    && item.Id != McopConstants.MockActorId)
                .Select(item => item.Id)
                .FirstAsync();
        }
        var schedule = await CreateScheduleAsync(
            client,
            csrf,
            new
            {
                name = "Window gated offboarding",
                scheduleType = "workflow",
                targetCode = McopConstants.OffboardingWorkflowCode,
                targetVersion = McopConstants.WorkflowVersion,
                targetId = (Guid?)null,
                input = new
                {
                    userObjectId = userId,
                    reason = "Window gating testen",
                    convertMailbox = false,
                    configureForwarding = false,
                    configureAutoReply = false
                },
                timingKind = "once",
                runAt = DateTimeOffset.UtcNow.AddSeconds(1),
                repeatEveryMinutes = (int?)null,
                timeZone = "Europe/Brussels",
                maintenanceWindowId = futureWindow.Id,
                requiresApproval = true,
                reason = "Alleen binnen het maintenance window",
                confirmationText = "SCHEDULE Window gated offboarding"
            });
        var waiting = await WaitForAsync(
            client,
            value => value.Occurrences.Any(item =>
                item.ScheduleId == schedule.Id && item.Status == "waitingWindow"));
        var occurrence = waiting.Occurrences.Single(item =>
            item.ScheduleId == schedule.Id && item.Status == "waitingWindow");
        Assert.Equal("schedule.windowNotOpen", occurrence.FailureCode);
        Assert.Null(occurrence.ActionRunId);

        var pendingApproval = Assert.Single(waiting.Approvals, item =>
            item.TargetId == schedule.Id && item.Status == "pending");
        var approverId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            database.PlatformUsers.Add(new PlatformUser
            {
                Id = approverId,
                TenantId = McopConstants.MockTenantId,
                DisplayName = "Morgan Approver",
                Email = "morgan.approver@northwind.example",
                DirectoryExternalId = "mock-directory-morgan-approver",
                RolesJson = JsonSerializer.Serialize(new[] { McopConstants.CloudAdministratorRole })
            });
            database.TenantAccessGrants.Add(TenantGrantTestData.Create(
                approverId,
                ["configuration"],
                ["read", "execute"]));
            var persistedWindow = await database.MaintenanceWindows.SingleAsync(item =>
                item.Id == futureWindow.Id);
            persistedWindow.StartsAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            persistedWindow.EndsAt = DateTimeOffset.UtcNow.AddMinutes(30);
            await database.SaveChangesAsync();
            var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
            var service = scope.ServiceProvider.GetRequiredService<OperationsPlatformService>();
            using (actorScope.Push(new ActorContext(
                       approverId,
                       "mock-directory-morgan-approver",
                       "Morgan Approver",
                       "morgan.approver@northwind.example",
                       [McopConstants.CloudAdministratorRole])))
            {
                var approved = await service.DecideApprovalAsync(
                    pendingApproval.Id,
                    new ApprovalDecisionDto("approved", "Window en intent gecontroleerd"),
                    "ops-mode-does-not-follow-approval",
                    CancellationToken.None);
                Assert.Equal("approved", approved.Status);
            }
        }
        var blockedByMode = await WaitForAsync(
            client,
            value => value.Occurrences.Any(item =>
                item.Id == occurrence.Id
                && item.Status == "blocked"
                && item.FailureCode == "mode.changeRequired"));
        Assert.Contains(blockedByMode.Tasks, item =>
            item.SourceId == occurrence.Id && item.Status == "open");

        using var verificationScope = factory.Services.CreateScope();
        var verificationDatabase = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.False(await verificationDatabase.ActionRuns.AnyAsync(item =>
            item.CorrelationId == occurrence.CorrelationId));
        Assert.False(await verificationDatabase.WorkflowRuns.AnyAsync(item =>
            item.CorrelationId == occurrence.CorrelationId));
    }

    [Fact]
    public async Task LifecycleRun_CreatesOnlyDeduplicatedReviewWork()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        await SetModeAsync(client, csrf, "planning");
        Guid candidateId;
        int actionCountBefore;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var candidate = await database.ManagedObjects.FirstAsync(item =>
                item.TenantId == McopConstants.MockTenantId
                && item.ObjectType == "identity.user"
                && item.Id != McopConstants.MockActorId);
            candidate.AccountEnabled = false;
            candidate.CollectedAt = DateTimeOffset.UtcNow.AddDays(-60);
            candidateId = candidate.Id;
            actionCountBefore = await database.ActionRuns.CountAsync();
            await database.SaveChangesAsync();
        }

        using (var create = WriteRequest(
                   HttpMethod.Post,
                   "/api/v1/operations/lifecycle-policies",
                   csrf,
                   new
                   {
                       name = "Inactieve gebruikersreview",
                       scope = "identity.users",
                       inactiveDays = 30,
                       repeatEveryMinutes = 60,
                       firstRunAt = DateTimeOffset.UtcNow
                   }))
        using (var response = await client.SendAsync(create))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var snapshot = await WaitForAsync(
            client,
            value => value.LifecycleRuns.Any(item => item.Status == "succeeded")
                && value.Tasks.Any(item => item.SourceType == "lifecycle"));
        var run = snapshot.LifecycleRuns.First(item => item.Status == "succeeded");
        Assert.Equal(0, Assert.IsType<JsonElement>(run.Counts["providerWrites"]).GetInt32());
        Assert.Equal(0, Assert.IsType<JsonElement>(run.Counts["destructiveActions"]).GetInt32());
        Assert.Contains(snapshot.Tasks, item =>
            item.SourceType == "lifecycle"
            && item.ActionUrl == $"/people/users/{candidateId:D}");

        using var verificationScope = factory.Services.CreateScope();
        var verificationDatabase = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.Equal(actionCountBefore, await verificationDatabase.ActionRuns.CountAsync());
        var sourceKeys = await verificationDatabase.OperationalTasks
            .Where(item => item.TenantId == McopConstants.MockTenantId
                && item.SourceType == "lifecycle")
            .Select(item => item.SourceKey)
            .ToListAsync();
        Assert.Equal(sourceKeys.Count, sourceKeys.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task NotificationsSavedViewsAndSnapshot_RejectSecretsAndForeignTenantData()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        await SetModeAsync(client, csrf, "planning");

        using (var unsafeNotification = WriteRequest(
                   HttpMethod.Post,
                   "/api/v1/operations/notifications",
                   csrf,
                   new
                   {
                       templateCode = "OPS_MANUAL_NOTICE_V1",
                       sourceType = "test",
                       sourceId = Guid.NewGuid(),
                       severity = "info",
                       values = new { accessToken = "must-never-persist", message = "test" }
                   }))
        using (var response = await client.SendAsync(unsafeNotification))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<ProblemBody>(JsonOptions);
            Assert.Equal("notification.valuesInvalid", problem!.Code);
        }

        using (var validNotification = WriteRequest(
                   HttpMethod.Post,
                   "/api/v1/operations/notifications",
                   csrf,
                   new
                   {
                       templateCode = "OPS_MANUAL_NOTICE_V1",
                       sourceType = "test",
                       sourceId = Guid.NewGuid(),
                       severity = "attention",
                       values = new { message = "Veilige operationele melding" }
                   }))
        using (var response = await client.SendAsync(validNotification))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        using (var invalidView = WriteRequest(
                   HttpMethod.Post,
                   "/api/v1/operations/saved-views",
                   csrf,
                   new
                   {
                       domainCode = "tasks",
                       name = "Ongeldige view",
                       filters = new { status = "open" },
                       columns = new[] { "accessToken" },
                       sort = new[] { "createdAt:desc" },
                       isShared = false
                   }))
        using (var response = await client.SendAsync(invalidView))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        using (var validView = WriteRequest(
                   HttpMethod.Post,
                   "/api/v1/operations/saved-views",
                   csrf,
                   new
                   {
                       domainCode = "tasks",
                       name = "Open hoge prioriteit",
                       filters = new { status = "open", priority = "high" },
                       columns = new[] { "name", "status", "priority", "dueAt" },
                       sort = new[] { "dueAt:asc" },
                       isShared = false
                   }))
        using (var response = await client.SendAsync(validView))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var foreignTenantId = Guid.NewGuid();
        var foreignNotificationId = Guid.NewGuid();
        var foreignTaskId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            database.Tenants.Add(new Tenant
            {
                Id = foreignTenantId,
                ExternalTenantId = $"foreign-ops-{foreignTenantId:N}",
                DisplayName = "Foreign operations tenant",
                PrimaryDomain = "foreign-ops.invalid",
                Environment = "test",
                Mode = "planning",
                Cloud = "public",
                CreatedAt = DateTimeOffset.UtcNow,
                ConcurrencyVersion = 1
            });
            database.OperationalNotifications.Add(new OperationalNotification
            {
                Id = foreignNotificationId,
                TenantId = foreignTenantId,
                TemplateCode = "OPS_MANUAL_NOTICE_V1",
                TemplateVersion = 1,
                AudienceJson = """{"kind":"tenantOperators"}""",
                SourceType = "test",
                SourceId = Guid.NewGuid(),
                DedupeKey = "foreign-notification",
                Severity = "critical",
                Title = "Foreign",
                Message = "Must remain invisible",
                Status = "unread",
                CreatedAt = DateTimeOffset.UtcNow
            });
            database.OperationalTasks.Add(new OperationalTask
            {
                Id = foreignTaskId,
                TenantId = foreignTenantId,
                SourceType = "test",
                SourceId = Guid.NewGuid(),
                SourceKey = "foreign-task",
                Title = "Foreign task",
                Description = "Must remain invisible",
                Priority = "critical",
                Status = "open",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await database.SaveChangesAsync();
        }

        var snapshot = await client.GetFromJsonAsync<OperationsPlatformSnapshotDto>(
            "/api/v1/operations/platform",
            JsonOptions);
        Assert.NotNull(snapshot);
        Assert.DoesNotContain(snapshot.Notifications, item => item.Id == foreignNotificationId);
        Assert.DoesNotContain(snapshot.Tasks, item => item.Id == foreignTaskId);
        Assert.Contains(snapshot.Notifications, item => item.Message == "Veilige operationele melding");
        Assert.Contains(snapshot.SavedViews, item => item.Name == "Open hoge prioriteit");

        using var verificationScope = factory.Services.CreateScope();
        var verificationDatabase = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        var serialized = string.Join(
            '\n',
            await verificationDatabase.OperationalNotifications
                .Where(item => item.TenantId == McopConstants.MockTenantId)
                .Select(item => item.Message + item.AudienceJson)
                .ToListAsync());
        Assert.DoesNotContain("must-never-persist", serialized, StringComparison.Ordinal);
    }

    private static async Task<string> SessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task SetModeAsync(HttpClient client, string csrf, string mode)
    {
        using var request = WriteRequest(
            HttpMethod.Put,
            "/api/v1/context/mode",
            csrf,
            new { mode, reason = mode == "change" ? "Operationsplatform acceptancetest" : null });
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<ScheduleDto> CreateScheduleAsync(
        HttpClient client,
        string csrf,
        object payload)
    {
        using var request = WriteRequest(
            HttpMethod.Post,
            "/api/v1/operations/schedules",
            csrf,
            payload);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.Created,
            $"Expected 201 but received {(int)response.StatusCode}: {body}");
        return (await response.Content.ReadFromJsonAsync<ScheduleDto>(JsonOptions))!;
    }

    private static async Task<MaintenanceWindowDto> CreateWindowAsync(
        HttpClient client,
        string csrf,
        string targetCode,
        DateTimeOffset? startsAt = null,
        DateTimeOffset? endsAt = null)
    {
        using var request = WriteRequest(
            HttpMethod.Post,
            "/api/v1/operations/maintenance-windows",
            csrf,
            new
            {
                name = $"Window {Guid.NewGuid():N}",
                startsAt = startsAt ?? DateTimeOffset.UtcNow.AddMinutes(-5),
                endsAt = endsAt ?? DateTimeOffset.UtcNow.AddHours(1),
                timeZone = "Europe/Brussels",
                appliesTo = new[] { targetCode },
                reason = "Operationsplatform acceptancetest"
            });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MaintenanceWindowDto>(JsonOptions))!;
    }

    private static HttpRequestMessage WriteRequest(
        HttpMethod method,
        string path,
        string csrf,
        object payload)
    {
        var request = new HttpRequestMessage(method, path)
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        return request;
    }

    private static async Task<OperationsPlatformSnapshotDto> WaitForAsync(
        HttpClient client,
        Func<OperationsPlatformSnapshotDto, bool> predicate)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            using var response = await client.GetAsync("/api/v1/operations/platform");
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"Snapshot failed with {(int)response.StatusCode}: {body}");
            var snapshot = JsonSerializer.Deserialize<OperationsPlatformSnapshotDto>(body, JsonOptions);
            if (snapshot is not null && predicate(snapshot))
            {
                return snapshot;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException("Operationsplatform state did not reach the expected condition.");
    }

    private sealed record ProblemBody(string Code);
}
