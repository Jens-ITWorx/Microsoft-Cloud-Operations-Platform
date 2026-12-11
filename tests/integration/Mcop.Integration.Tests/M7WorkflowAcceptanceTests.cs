using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class M7WorkflowAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Onboarding_UsesPersistentActionsRetryAndTechnicalReportWithoutSecrets()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = NoRedirect(factory);
        var csrf = await PrepareChangeAsync(client);
        await ReconnectGraphWithWorkflowPermissionsAsync(client, csrf);
        await ConnectExchangeAsync(client, csrf);
        await EnsureLicenseInventoryAsync(client, csrf);
        Guid groupId;
        string skuId;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            groupId = await database.ManagedObjects
                .Where(item => item.TenantId == McopConstants.MockTenantId
                    && item.ExternalId == "mock-group-001")
                .Select(item => item.Id)
                .SingleAsync();
            skuId = await database.LicenseSkus
                .Where(item => item.TenantId == McopConstants.MockTenantId
                    && item.SkuPartNumber == "MCOP_M365_E3")
                .Select(item => item.ExternalSkuId)
                .SingleAsync();
        }

        var input = new
        {
            displayName = "M7 Workflow User",
            userPrincipalName = "m7.workflow.user@northwind.example",
            mailNickname = "m7.workflow.user",
            usageLocation = "BE",
            department = "Cloud Operations",
            jobTitle = "Workflow validation",
            groupObjectIds = new[] { groupId },
            licenseSkuIds = new[] { skuId },
            provisionMailbox = true,
            simulation = "temporaryLicenseFailure",
            reason = "Aantoonbare M7 onboarding acceptance"
        };
        var preview = await PreviewAsync(client, csrf, McopConstants.OnboardingWorkflowCode, input);
        Assert.Equal("ready", preview.Status);
        Assert.Contains(preview.StepPlan, item => JsonString(item, "actionCode") == McopConstants.CreateUserActionCode);

        var run = await StartAsync(
            client,
            csrf,
            preview,
            input,
            "M7 Workflow User",
            "m7-onboarding-happy");
        run = await WaitTerminalAsync(client, run.Id, "succeeded");
        Assert.All(run.Steps, step => Assert.Contains(step.Status, new[] { "succeeded", "skipped" }));
        Assert.True(run.Steps.Single(step => step.Id == "assign-licenses").Attempt >= 2);
        Assert.NotNull(run.ReportUrl);

        var report = await client.GetFromJsonAsync<WorkflowReportDto>(run.ReportUrl!, JsonOptions);
        Assert.NotNull(report);
        Assert.Equal("succeeded", report.Status);
        Assert.Equal(64, report.ReportHash.Length);
        Assert.Empty(report.UnresolvedItems);
        var body = JsonSerializer.Serialize(report, JsonOptions);
        Assert.DoesNotContain("password", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("access_token", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh_token", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("client_secret", body, StringComparison.OrdinalIgnoreCase);

        using var verificationScope = factory.Services.CreateScope();
        var verificationDatabase = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        var user = await verificationDatabase.ManagedObjects.SingleAsync(
            item => item.TenantId == McopConstants.MockTenantId
                && item.ObjectType == "identity.user"
                && item.CanonicalName == "m7.workflow.user@northwind.example");
        Assert.True(user.AccountEnabled);
        Assert.Contains(
            await verificationDatabase.UserLicenseAssignments
                .Where(item => item.UserObjectId == user.Id && item.DeletedAt == null)
                .Select(item => item.ExternalSkuId)
                .ToListAsync(),
            item => item == skuId);
        Assert.True(await verificationDatabase.MockProviderMemberships.AnyAsync(
            item => item.GroupObjectId == groupId && item.MemberObjectId == user.Id));
        Assert.True(await verificationDatabase.ManagedRelationships.AnyAsync(
            item => item.SourceObjectId == user.Id
                && item.RelationshipType == "HAS_MAILBOX"
                && item.DeletedAt == null));
        Assert.Contains(
            await verificationDatabase.ChangeRecords
                .Where(item => item.CorrelationId == run.CorrelationId)
                .Select(item => item.ActionCode)
                .ToListAsync(),
            item => item == McopConstants.CreateUserActionCode);
        Assert.All(
            await verificationDatabase.WorkflowStepAttempts
                .Where(item => item.WorkflowRunId == run.Id)
                .ToListAsync(),
            attempt =>
            {
                Assert.DoesNotContain("password", attempt.EvidenceJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("token", attempt.EvidenceJson, StringComparison.OrdinalIgnoreCase);
            });
    }

    [Fact]
    public async Task GraphOnlyOnboarding_RemainsAvailableWithoutExchange()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = NoRedirect(factory);
        var csrf = await PrepareChangeAsync(client);
        var input = new
        {
            displayName = "Graph Only Workflow User",
            userPrincipalName = "m7.graph.only@northwind.example",
            mailNickname = "m7.graph.only",
            usageLocation = "BE",
            groupObjectIds = Array.Empty<Guid>(),
            licenseSkuIds = Array.Empty<string>(),
            provisionMailbox = false,
            reason = "M7 provider-isolation acceptance"
        };

        var preview = await PreviewAsync(
            client,
            csrf,
            McopConstants.OnboardingWorkflowCode,
            input);
        Assert.Equal("ready", preview.Status);
        var run = await StartAsync(
            client,
            csrf,
            preview,
            input,
            "Graph Only Workflow User",
            "m7-graph-only-onboarding");
        run = await WaitTerminalAsync(client, run.Id, "succeeded");

        Assert.Equal(
            "skipped",
            run.Steps.Single(item => item.Id == "wait-mailbox").Status);
        var exchange = await client.GetFromJsonAsync<ProviderHealthDto>(
            "/api/v1/providers/exchange",
            JsonOptions);
        Assert.Equal("notConfigured", exchange!.Status);
    }

    [Fact]
    public async Task Offboarding_BlocksProtectedUserAndCompletesContainmentWithoutDeleteOrContent()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = NoRedirect(factory);
        var csrf = await PrepareChangeAsync(client);
        await ConnectExchangeAsync(client, csrf);
        Guid protectedUser;
        Guid targetUser;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            protectedUser = DeterministicGuid.Create("mcop:user:mock-breakglass-01");
            targetUser = DeterministicGuid.Create("mcop:user:mock-user-006");
            Assert.True(await database.ManagedRelationships.AnyAsync(
                item => item.SourceObjectId == targetUser && item.RelationshipType == "HAS_MAILBOX"));
        }

        var blockedInput = new
        {
            userObjectId = protectedUser,
            convertMailbox = true,
            configureForwarding = false,
            configureAutoReply = false,
            reason = "Negatieve protected offboardingtest"
        };
        var blocked = await PreviewAsync(client, csrf, McopConstants.OffboardingWorkflowCode, blockedInput);
        Assert.Equal("blocked", blocked.Status);
        Assert.Contains(
            "workflow.protectedObject",
            JsonSerializer.Serialize(blocked.Guardrails, JsonOptions),
            StringComparison.Ordinal);

        var input = new
        {
            userObjectId = targetUser,
            convertMailbox = true,
            configureForwarding = true,
            forwardingTarget = "mock-user-020",
            deliverToMailboxAndForward = false,
            configureAutoReply = true,
            autoReplyTemplateId = "offboarding-standard-v1",
            reason = "Aantoonbare M7 offboarding acceptance"
        };
        var preview = await PreviewAsync(client, csrf, McopConstants.OffboardingWorkflowCode, input);
        Assert.Equal("ready", preview.Status);
        var run = await StartAsync(
            client,
            csrf,
            preview,
            input,
            $"OFFBOARD {targetUser:D}",
            "m7-offboarding-happy");
        run = await WaitTerminalAsync(client, run.Id, "succeeded");

        using var verificationScope = factory.Services.CreateScope();
        var databaseVerification = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        var user = await databaseVerification.ManagedObjects.SingleAsync(item => item.Id == targetUser);
        Assert.False(user.AccountEnabled);
        Assert.Null(user.DeletedAt);
        Assert.False(await databaseVerification.UserLicenseAssignments.AnyAsync(
            item => item.UserObjectId == targetUser && item.IsDirect && item.DeletedAt == null));
        Assert.False(await databaseVerification.MockProviderMemberships.AnyAsync(
            item => item.MemberObjectId == targetUser && item.Direct));
        var mailboxId = await databaseVerification.ManagedRelationships
            .Where(item => item.SourceObjectId == targetUser && item.RelationshipType == "HAS_MAILBOX")
            .Select(item => item.TargetObjectId)
            .SingleAsync();
        var mailbox = await databaseVerification.ManagedObjects.SingleAsync(item => item.Id == mailboxId);
        // PostgreSQL slaat deze kolom als jsonb op en normaliseert daarbij witruimte
        // en sleutelvolgorde. Alleen de audit-payload is bewust text, omdat daar de
        // exacte tekst wordt gehasht. Vergelijk hier dus waarden, geen tekstvorm.
        using var mailboxProperties = JsonDocument.Parse(mailbox.PropertiesJson);
        Assert.Equal(
            "SharedMailbox",
            mailboxProperties.RootElement.GetProperty("mailboxType").GetString());
        Assert.False(mailboxProperties.RootElement.GetProperty("externalForwarding").GetBoolean());
        Assert.Equal(
            "offboarding-standard-v1",
            mailboxProperties.RootElement.GetProperty("autoReplyTemplateId").GetString());
        Assert.DoesNotContain("internalMessage", mailbox.PropertiesJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("externalMessage", mailbox.PropertiesJson, StringComparison.OrdinalIgnoreCase);
        Assert.Null(mailbox.DeletedAt);
        var changeCodes = await databaseVerification.ChangeRecords
            .Where(item => item.CorrelationId == run.CorrelationId)
            .Select(item => item.ActionCode)
            .ToListAsync();
        Assert.Contains(McopConstants.DisableUserActionCode, changeCodes);
        Assert.Contains("ACT-MBX-010", changeCodes);
        Assert.Contains(McopConstants.ConfigureMailboxForwardingActionCode, changeCodes);
        Assert.Contains(McopConstants.ConfigureMailboxAutoReplyActionCode, changeCodes);
    }

    [Fact]
    public async Task CancellationTenantIsolationAndSensitiveInput_AreEnforcedServerSide()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = NoRedirect(factory);
        var csrf = await PrepareChangeAsync(client);
        await ConnectExchangeAsync(client, csrf);

        using (var unsafeRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/workflows/{McopConstants.OnboardingWorkflowCode}/preview")
        {
            Content = JsonContent.Create(new
            {
                version = 1,
                input = new
                {
                    displayName = "Unsafe",
                    userPrincipalName = "unsafe@northwind.example",
                    mailNickname = "unsafe",
                    usageLocation = "BE",
                    reason = "Sensitive input negative test",
                    password = "must-never-persist"
                }
            })
        })
        {
            unsafeRequest.Headers.Add("X-CSRF-Token", csrf);
            var response = await client.SendAsync(unsafeRequest);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal("workflow.sensitiveInputRejected", problem.GetProperty("code").GetString());
        }

        var input = new
        {
            displayName = "Cancellation User",
            userPrincipalName = "m7.cancel.user@northwind.example",
            mailNickname = "m7.cancel.user",
            usageLocation = "BE",
            groupObjectIds = Array.Empty<Guid>(),
            licenseSkuIds = Array.Empty<string>(),
            provisionMailbox = false,
            simulation = "persistentWait",
            reason = "M7 gecontroleerde cancellationtest"
        };
        var preview = await PreviewAsync(client, csrf, McopConstants.OnboardingWorkflowCode, input);
        var run = await StartAsync(
            client,
            csrf,
            preview,
            input,
            "Cancellation User",
            "m7-cancellation");
        _ = await WaitForStatusAsync(client, run.Id, "waiting");
        using (var cancel = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/workflow-runs/{run.Id:D}/cancel"))
        {
            cancel.Headers.Add("X-CSRF-Token", csrf);
            cancel.Headers.Add("X-Reason", "Operator annuleert M7 acceptance run");
            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(cancel)).StatusCode);
        }

        var cancelled = await WaitTerminalAsync(client, run.Id, "cancelled");
        Assert.Equal("cancelled", cancelled.Status);
        var cancellationReport = await client.GetFromJsonAsync<WorkflowReportDto>(
            cancelled.ReportUrl!,
            JsonOptions);
        Assert.NotNull(cancellationReport);
        Assert.True(cancellationReport.Summary.ContainsKey("permanentSteps"));
        Assert.True(cancellationReport.Summary.ContainsKey("compensationCandidates"));
        Assert.True(cancellationReport.Summary.ContainsKey("remainingSteps"));
        using (var invalidResume = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/workflow-runs/{run.Id:D}/resume")
        {
            Content = JsonContent.Create(new
            {
                checkpointInput = new { },
                reason = "Terminale run mag niet muteren"
            })
        })
        {
            invalidResume.Headers.Add("X-CSRF-Token", csrf);
            Assert.Equal(
                HttpStatusCode.Conflict,
                (await client.SendAsync(invalidResume)).StatusCode);
        }

        var foreignRun = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var foreignTenant = Guid.NewGuid();
            var foreignActor = Guid.NewGuid();
            var definition = await database.WorkflowDefinitions.SingleAsync(
                item => item.Code == McopConstants.OnboardingWorkflowCode && item.Version == 1);
            database.Tenants.Add(new Tenant
            {
                Id = foreignTenant,
                ExternalTenantId = "foreign-workflow.example",
                DisplayName = "Foreign workflow tenant",
                PrimaryDomain = "foreign.example",
                Environment = "sandbox",
                Mode = "change",
                Cloud = "public",
                CreatedAt = DateTimeOffset.UtcNow,
                ConcurrencyVersion = 1
            });
            database.PlatformUsers.Add(new PlatformUser
            {
                Id = foreignActor,
                TenantId = foreignTenant,
                DirectoryExternalId = "foreign-actor",
                DisplayName = "Foreign Actor",
                Email = "foreign@foreign.example",
                RolesJson = "[]"
            });
            var foreignPreview = Guid.NewGuid();
            database.WorkflowPreviews.Add(new WorkflowPreview
            {
                Id = foreignPreview,
                TenantId = foreignTenant,
                ActorId = foreignActor,
                WorkflowDefinitionId = definition.Id,
                InputJson = "{}",
                SnapshotJson = "{}",
                StepPlanJson = "[]",
                ImpactJson = "{}",
                WarningsJson = "[]",
                GuardrailsJson = "{}",
                Fingerprint = new string('a', 64),
                Status = "consumed",
                CorrelationId = "foreign-correlation",
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
                ConsumedAt = DateTimeOffset.UtcNow
            });
            database.WorkflowRuns.Add(new WorkflowRun
            {
                Id = foreignRun,
                TenantId = foreignTenant,
                ActorId = foreignActor,
                WorkflowDefinitionId = definition.Id,
                PreviewId = foreignPreview,
                Status = "succeeded",
                InputJson = "{}",
                StateJson = "{}",
                IdempotencyKey = "foreign-idempotency",
                IntentHash = new string('b', 64),
                CorrelationId = "foreign-correlation",
                ReportJson = "{}",
                ReportHash = new string('c', 64),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RowVersion = 1
            });
            await database.SaveChangesAsync();
        }

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/v1/workflow-runs/{foreignRun:D}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/v1/workflow-runs/{foreignRun:D}/report")).StatusCode);
    }

    [Fact]
    public async Task WorkflowRun_SurvivesApplicationRestartAndResumesWithoutDuplicateUser()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"mcop-m7-restart-{Guid.NewGuid():N}.db");
        Guid runId;
        try
        {
            using (var firstFactory = new McopWebApplicationFactory("healthy", databasePath))
            using (var firstClient = NoRedirect(firstFactory))
            {
                var csrf = await PrepareChangeAsync(firstClient);
                await ConnectExchangeAsync(firstClient, csrf);
                var input = new
                {
                    displayName = "Restart Safe User",
                    userPrincipalName = "m7.restart.safe@northwind.example",
                    mailNickname = "m7.restart.safe",
                    usageLocation = "BE",
                    groupObjectIds = Array.Empty<Guid>(),
                    licenseSkuIds = Array.Empty<string>(),
                    provisionMailbox = false,
                    simulation = "restartCheckpoint",
                    reason = "M7 restart-resume acceptance"
                };
                var preview = await PreviewAsync(
                    firstClient,
                    csrf,
                    McopConstants.OnboardingWorkflowCode,
                    input);
                var run = await StartAsync(
                    firstClient,
                    csrf,
                    preview,
                    input,
                    "Restart Safe User",
                    "m7-restart-safe");
                runId = run.Id;
                _ = await WaitTerminalAsync(firstClient, runId, "waiting");
            }

            using (var secondFactory = new McopWebApplicationFactory("healthy", databasePath))
            using (var secondClient = NoRedirect(secondFactory))
            {
                using var session = await secondClient.GetAsync("/api/v1/session");
                session.EnsureSuccessStatusCode();
                var csrf = session.Headers.GetValues("X-CSRF-Token").Single();
                using var resume = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"/api/v1/workflow-runs/{runId:D}/resume")
                {
                    Content = JsonContent.Create(new
                    {
                        checkpointInput = new { restartValidated = true },
                        reason = "Applicatierestart aantoonbaar voltooid"
                    })
                };
                resume.Headers.Add("X-CSRF-Token", csrf);
                Assert.Equal(HttpStatusCode.Accepted, (await secondClient.SendAsync(resume)).StatusCode);
                var completed = await WaitTerminalAsync(secondClient, runId, "succeeded");
                Assert.True(completed.Steps.Single(item => item.Id == "create-user").Attempt >= 2);

                using var scope = secondFactory.Services.CreateScope();
                var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
                Assert.Equal(
                    1,
                    await database.ManagedObjects.CountAsync(item =>
                        item.TenantId == McopConstants.MockTenantId
                        && item.ObjectType == "identity.user"
                        && item.CanonicalName == "m7.restart.safe@northwind.example"));
                Assert.Contains(
                    await database.WorkflowStepAttempts
                        .Where(item => item.WorkflowRunId == runId)
                        .Select(item => item.Status)
                        .ToListAsync(),
                    item => item == "paused");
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
    public async Task BulkLicensingWorkflow_ComposesExistingPersistentBulkEngine()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = NoRedirect(factory);
        var csrf = await PrepareChangeAsync(client);
        var bulkRunId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            database.BulkLicenseRuns.Add(new BulkLicenseRun
            {
                Id = bulkRunId,
                TenantId = McopConstants.MockTenantId,
                ActorId = McopConstants.MockActorId,
                Status = "previewed",
                SourceName = "workflow-empty-bulk.csv",
                SourceHash = new string('a', 64),
                MappingJson = "{}",
                OptionsJson = "{}",
                PreviewFingerprint = new string('b', 64),
                CountsJson = "{}",
                NextRowNumber = 0,
                CanarySize = 1,
                ChunkSize = 10,
                StopFailureThreshold = 1,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                CorrelationId = "m7-bulk-workflow"
            });
            await database.SaveChangesAsync();
        }

        var input = new
        {
            bulkRunId,
            reason = "M7 bulk-subworkflow acceptance"
        };
        var preview = await PreviewAsync(client, csrf, McopConstants.BulkLicensingWorkflowCode, input);
        Assert.Equal("ready", preview.Status);
        var run = await StartAsync(
            client,
            csrf,
            preview,
            input,
            $"EXECUTE {bulkRunId:D}",
            "m7-bulk-workflow");
        run = await WaitTerminalAsync(client, run.Id, "succeeded");
        Assert.Contains(run.Steps, item => item.Id == "execute-batches" && item.Status == "succeeded");

        using var verificationScope = factory.Services.CreateScope();
        var verificationDatabase = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.Equal(
            "completed",
            (await verificationDatabase.BulkLicenseRuns.SingleAsync(item => item.Id == bulkRunId)).Status);
    }

    private static HttpClient NoRedirect(McopWebApplicationFactory factory) =>
        factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

    private static async Task<string> PrepareChangeAsync(HttpClient client)
    {
        using var session = await client.GetAsync("/api/v1/session");
        session.EnsureSuccessStatusCode();
        var csrf = session.Headers.GetValues("X-CSRF-Token").Single();
        using var mode = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
        {
            Content = JsonContent.Create(new { mode = "change", reason = "M7 workflow acceptance" })
        };
        mode.Headers.Add("X-CSRF-Token", csrf);
        (await client.SendAsync(mode)).EnsureSuccessStatusCode();
        return csrf;
    }

    private static async Task ConnectExchangeAsync(HttpClient client, string csrf)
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
        var flow = (await response.Content.ReadFromJsonAsync<AuthFlowReferenceDto>(JsonOptions))!;
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync(new Uri(flow.AuthorizationUrl).PathAndQuery)).StatusCode);
    }

    private static async Task ReconnectGraphWithWorkflowPermissionsAsync(
        HttpClient client,
        string csrf)
    {
        using (var disconnect = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/providers/graph/disconnect"))
        {
            disconnect.Headers.Add("X-CSRF-Token", csrf);
            disconnect.Headers.Add("X-Reason", "M7 reconnect permission regression");
            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(disconnect)).StatusCode);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/providers/graph/connect")
        {
            Content = JsonContent.Create(new
            {
                authMode = "delegated",
                requestedCapabilityGroups = new[]
                {
                    "identity-read",
                    "identity-user-write",
                    "identity-group-write",
                    "licensing-read",
                    "licensing-write"
                },
                returnUrl = "/settings/providers"
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var flow = (await response.Content.ReadFromJsonAsync<AuthFlowReferenceDto>(JsonOptions))!;
        Assert.Equal(
            HttpStatusCode.Redirect,
            (await client.GetAsync(new Uri(flow.AuthorizationUrl).PathAndQuery)).StatusCode);

        var capabilities = await client.GetFromJsonAsync<CapabilityDto[]>(
            "/api/v1/capabilities",
            JsonOptions);
        Assert.Equal(
            "available",
            capabilities!.Single(item => item.Code == "user.create").Availability);
    }

    private static async Task EnsureLicenseInventoryAsync(HttpClient client, string csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sync-runs")
        {
            Content = JsonContent.Create(new
            {
                provider = McopConstants.GraphProviderCode,
                mode = "full",
                scope = McopConstants.LicenseInventoryScope
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var operation = (await response.Content.ReadFromJsonAsync<OperationReferenceDto>(JsonOptions))!;
        SyncRunDto? latest = null;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            latest = await client.GetFromJsonAsync<SyncRunDto>(
                $"/api/v1/sync-runs/{operation.Id:D}",
                JsonOptions);
            if (latest!.Status == "succeeded")
            {
                return;
            }

            if (latest.Status is "failed" or "partiallySucceeded" or "cancelled")
            {
                break;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"Licentie-inventory bereikte succeeded niet; laatste status {latest?.Status}.");
    }

    private static async Task<WorkflowPreviewDto> PreviewAsync(
        HttpClient client,
        string csrf,
        string code,
        object input)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/workflows/{code}/preview")
        {
            Content = JsonContent.Create(new { version = 1, input })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<WorkflowPreviewDto>(JsonOptions))!;
    }

    private static async Task<WorkflowRunDto> StartAsync(
        HttpClient client,
        string csrf,
        WorkflowPreviewDto preview,
        object input,
        string confirmationText,
        string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/workflow-runs")
        {
            Content = JsonContent.Create(new
            {
                workflowCode = preview.WorkflowCode,
                workflowVersion = preview.WorkflowVersion,
                input,
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmation = new { confirmed = true, confirmationText }
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<WorkflowRunDto>(JsonOptions))!;
    }

    private static async Task<WorkflowRunDto> WaitTerminalAsync(
        HttpClient client,
        Guid runId,
        string expected,
        bool allowSucceededRace = false)
    {
        WorkflowRunDto? latest = null;
        for (var attempt = 0; attempt < 500; attempt++)
        {
            latest = await client.GetFromJsonAsync<WorkflowRunDto>(
                $"/api/v1/workflow-runs/{runId:D}",
                JsonOptions);
            if (latest!.Status == expected || allowSucceededRace && latest.Status == "succeeded")
            {
                return latest;
            }

            if (latest.Status is "failed" or "partiallySucceeded" or "needsManualIntervention")
            {
                break;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"Workflow {runId:D} bereikte {expected} niet; laatste status {latest?.Status}; "
            + $"stappen {string.Join(",", latest?.Steps.Select(item => $"{item.Id}:{item.Status}:{item.ErrorCode}") ?? [])}.");
    }

    private static async Task<WorkflowRunDto> WaitForStatusAsync(
        HttpClient client,
        Guid runId,
        string expected)
    {
        WorkflowRunDto? latest = null;
        for (var attempt = 0; attempt < 300; attempt++)
        {
            latest = await client.GetFromJsonAsync<WorkflowRunDto>(
                $"/api/v1/workflow-runs/{runId:D}",
                JsonOptions);
            if (latest!.Status == expected)
            {
                return latest;
            }

            if (latest.Status is "failed" or "partiallySucceeded" or "succeeded" or "cancelled")
            {
                break;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"Workflow {runId:D} bereikte status {expected} niet; laatste status {latest?.Status}.");
    }

    private static string? JsonString(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value)
            ? value is JsonElement element && element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : value?.ToString()
            : null;
}
