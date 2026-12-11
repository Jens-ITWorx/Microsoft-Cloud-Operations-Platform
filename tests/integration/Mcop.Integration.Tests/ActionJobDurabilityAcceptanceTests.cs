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

public sealed class ActionJobDurabilityAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("leased", "queued", "queued", "JobLeaseExpiredBeforeExecution", "diagnostic")]
    [InlineData("running", "deadLetter", "validationUnknown", "ActionOutcomeUnknown", "error")]
    public async Task InProcessRecovery_DistinguishesPreCallFromPossiblyAppliedProviderEffects(
        string interruptedJobStatus,
        string expectedJobStatus,
        string expectedRunStatus,
        string expectedAuditType,
        string expectedEventKind)
    {
        using var factory = new McopWebApplicationFactory(
            "healthy",
            disableIdentityActionWorker: true);
        using var client = factory.CreateClient();
        var queued = await QueueDisableUserAsync(client, $"recovery-{interruptedJobStatus}");
        var now = DateTimeOffset.UtcNow;
        var lease = await PrepareInternalLeaseAsync(
            factory,
            queued,
            interruptedJobStatus,
            attempts: 1,
            now.AddMinutes(-1));

        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
        await store.RecoverInterruptedIdentityActionJobsAsync(now, CancellationToken.None);

        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        database.ChangeTracker.Clear();
        var job = await database.Jobs.AsNoTracking().SingleAsync(item => item.Id == lease.JobId);
        var run = await database.ActionRuns.AsNoTracking().SingleAsync(item => item.Id == queued.Run.Id);
        Assert.Equal(expectedJobStatus, job.Status);
        Assert.Equal(expectedRunStatus, run.Status);
        Assert.True(await database.AuditEvents.AsNoTracking().AnyAsync(item =>
            item.CorrelationId == run.CorrelationId && item.EventType == expectedAuditType));
        Assert.True(await database.JobEvents.AsNoTracking().AnyAsync(item =>
            item.JobId == job.Id && item.Kind == expectedEventKind));

        if (interruptedJobStatus == "leased")
        {
            Assert.Null(job.LeaseId);
            Assert.Null(job.LeaseExpiresAt);
            return;
        }

        Assert.Equal(lease.LeaseId, job.LeaseId);
        Assert.Null(job.LeaseExpiresAt);
        using var validation = JsonDocument.Parse(run.ValidationJson);
        Assert.Equal("validationUnknown", validation.RootElement.GetProperty("state").GetString());
        Assert.True(validation.RootElement.GetProperty("automaticRetryBlocked").GetBoolean());
        using var targetResults = JsonDocument.Parse(run.TargetResultsJson);
        Assert.Equal(
            "needsManualIntervention",
            targetResults.RootElement[0].GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("actor", "authorization.roleChanged")]
    [InlineData("grant", "tenancy.grantChanged")]
    [InlineData("capability", "capability.changed")]
    [InlineData("mode", "mode.changeRequired")]
    [InlineData("protection", "protected.objectChanged")]
    [InlineData("intent", "action.intentBindingInvalid")]
    public async Task InProcessProviderBoundary_ReauthorizesCurrentExecutionContext(
        string changedControl,
        string expectedCode)
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var queued = await QueueDisableUserAsync(client, $"reauthorize-{changedControl}");
        var now = DateTimeOffset.UtcNow;
        var lease = await PrepareInternalLeaseAsync(
            factory,
            queued,
            "leased",
            attempts: 1,
            now.AddMinutes(5));

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var run = await database.ActionRuns.SingleAsync(item => item.Id == queued.Run.Id);
        switch (changedControl)
        {
            case "actor":
                (await database.PlatformUsers.SingleAsync(item => item.Id == run.ActorId)).RolesJson = "[]";
                break;
            case "grant":
                (await database.TenantAccessGrants.SingleAsync(item =>
                    item.TenantId == run.TenantId && item.ActorId == run.ActorId)).Status = "revoked";
                break;
            case "capability":
                (await database.Capabilities.SingleAsync(item =>
                    item.TenantId == run.TenantId
                    && item.ActorId == run.ActorId
                    && item.Code == McopConstants.DisableUserCapability)).Availability = "unavailable";
                break;
            case "mode":
                (await database.Tenants.SingleAsync(item => item.Id == run.TenantId)).Mode = "read-only";
                break;
            case "protection":
                database.ProtectedObjects.Add(new ProtectedObject
                {
                    Id = Guid.NewGuid(),
                    TenantId = run.TenantId,
                    ObjectId = run.TargetId,
                    ProtectionLevel = "BlockWrite",
                    Reason = "Durability boundary regression test",
                    BlockedActionsJson = JsonSerializer.Serialize(
                        new[] { McopConstants.DisableUserActionCode },
                        JsonOptions),
                    Immutable = false
                });
                break;
            case "intent":
                run.IntentHash = new string('0', 64);
                break;
            default:
                throw new InvalidOperationException($"Unsupported control {changedControl}.");
        }

        await database.SaveChangesAsync();
        var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
        var error = await Assert.ThrowsAsync<McopProblemException>(() =>
            store.MarkIdentityActionProviderCallStartedAsync(
                lease.JobId,
                lease.LeaseId,
                McopConstants.DisableUserCapability,
                mutating: true,
                lease.ProviderVersion,
                now,
                CancellationToken.None));

        Assert.Equal(expectedCode, error.Code);
        database.ChangeTracker.Clear();
        var unchangedJob = await database.Jobs.AsNoTracking().SingleAsync(item => item.Id == lease.JobId);
        Assert.Equal("leased", unchangedJob.Status);
        Assert.Null(unchangedJob.CompletedAt);
    }

    [Fact]
    public async Task ExternalCompletion_IsIdempotentAndLateFailureCannotOverwriteSuccess()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var queued = await QueueDisableUserAsync(client, "idempotent-external-completion");
        long providerVersionBefore;
        using (var scope = factory.Services.CreateScope())
        {
            providerVersionBefore = await scope.ServiceProvider.GetRequiredService<McopDbContext>()
                .MockProviderUsers
                .Where(item => item.ObjectId == queued.Target.Id)
                .Select(item => item.Version)
                .SingleAsync();
        }

        var worker = new SignedWorkerClient(
            client,
            McopWebApplicationFactory.WorkerSecret,
            $"terminal-worker-{Guid.NewGuid():N}");
        await worker.RegisterAsync();
        var claim = Assert.IsType<JobLeaseDto>(await worker.ClaimAsync());
        await HeartbeatJobAsync(worker, claim);
        var completion = Completion(claim, queued.Target.Id);

        using (var first = await worker.SendSignedAsync(
                   HttpMethod.Post,
                   $"/internal/v1/jobs/{claim.JobId:D}/complete",
                   completion))
        {
            Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        }

        using (var responseLostRetry = await worker.SendSignedAsync(
                   HttpMethod.Post,
                   $"/internal/v1/jobs/{claim.JobId:D}/complete",
                   completion))
        {
            Assert.Equal(HttpStatusCode.NoContent, responseLostRetry.StatusCode);
        }

        using var lateFailure = await worker.SendSignedAsync(
            HttpMethod.Post,
            $"/internal/v1/jobs/{claim.JobId:D}/fail",
            Failure(claim));
        Assert.Equal(HttpStatusCode.Conflict, lateFailure.StatusCode);
        var problem = await lateFailure.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("job.terminalImmutable", problem.GetProperty("code").GetString());

        using var verificationScope = factory.Services.CreateScope();
        var database = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.Equal(
            "succeeded",
            (await database.Jobs.AsNoTracking().SingleAsync(item => item.Id == claim.JobId)).Status);
        Assert.Equal(
            providerVersionBefore + 1,
            await database.MockProviderUsers
                .Where(item => item.ObjectId == queued.Target.Id)
                .Select(item => item.Version)
                .SingleAsync());
        Assert.Equal(1, await database.ChangeRecords.CountAsync(item => item.ActionRunId == queued.Run.Id));
        Assert.Equal(1, await database.AuditEvents.CountAsync(item =>
            item.CorrelationId == queued.Run.CorrelationId && item.EventType == "ActionExecuted"));
    }

    [Fact]
    public async Task ExternalExpiredPreCallLease_IsReclaimedAndOldLeaseIsRejected()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var queued = await QueueDisableUserAsync(client, "external-lease-reclaim");
        var firstWorker = new SignedWorkerClient(
            client,
            McopWebApplicationFactory.WorkerSecret,
            $"reclaim-old-{Guid.NewGuid():N}");
        await firstWorker.RegisterAsync();
        var firstClaim = Assert.IsType<JobLeaseDto>(await firstWorker.ClaimAsync());

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var job = await database.Jobs.SingleAsync(item => item.Id == firstClaim.JobId);
            job.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await database.SaveChangesAsync();
        }

        var secondWorker = new SignedWorkerClient(
            client,
            McopWebApplicationFactory.WorkerSecret,
            $"reclaim-new-{Guid.NewGuid():N}");
        await secondWorker.RegisterAsync();
        var secondClaim = Assert.IsType<JobLeaseDto>(await secondWorker.ClaimAsync());
        Assert.Equal(firstClaim.JobId, secondClaim.JobId);
        Assert.NotEqual(firstClaim.LeaseId, secondClaim.LeaseId);

        using (var staleCompletion = await firstWorker.SendSignedAsync(
                   HttpMethod.Post,
                   $"/internal/v1/jobs/{firstClaim.JobId:D}/complete",
                   Completion(firstClaim, queued.Target.Id)))
        {
            Assert.Equal(HttpStatusCode.Conflict, staleCompletion.StatusCode);
        }

        await HeartbeatJobAsync(secondWorker, secondClaim);
        using (var currentCompletion = await secondWorker.SendSignedAsync(
                   HttpMethod.Post,
                   $"/internal/v1/jobs/{secondClaim.JobId:D}/complete",
                   Completion(secondClaim, queued.Target.Id)))
        {
            Assert.Equal(HttpStatusCode.NoContent, currentCompletion.StatusCode);
        }

        using var verificationScope = factory.Services.CreateScope();
        var verification = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        var completed = await verification.Jobs.AsNoTracking().SingleAsync(item => item.Id == secondClaim.JobId);
        Assert.Equal(2, completed.Attempts);
        Assert.Equal("succeeded", completed.Status);
        Assert.True(await verification.AuditEvents.AnyAsync(item =>
            item.CorrelationId == queued.Run.CorrelationId
            && item.EventType == "JobLeaseExpiredBeforeExecution"));
    }

    [Fact]
    public async Task ExternalCancellation_StopsBeforeProviderWriteAndIsIdempotent()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var queued = await QueueDisableUserAsync(client, "external-cancellation");
        var worker = new SignedWorkerClient(
            client,
            McopWebApplicationFactory.WorkerSecret,
            $"cancel-worker-{Guid.NewGuid():N}");
        await worker.RegisterAsync();
        var claim = Assert.IsType<JobLeaseDto>(await worker.ClaimAsync());
        await HeartbeatJobAsync(worker, claim);

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            (await database.Jobs.SingleAsync(item => item.Id == claim.JobId)).Status = "cancelRequested";
            (await database.ActionRuns.SingleAsync(item => item.Id == queued.Run.Id)).Status = "cancelRequested";
            await database.SaveChangesAsync();
        }

        var query = $"/internal/v1/jobs/{claim.JobId:D}/cancellation"
            + $"?leaseId={Uri.EscapeDataString(claim.LeaseId)}"
            + $"&executionGrant={Uri.EscapeDataString(claim.ExecutionGrant)}";
        using (var cancellationResponse = await worker.SendSignedAsync(HttpMethod.Get, query, new { }))
        {
            cancellationResponse.EnsureSuccessStatusCode();
            var state = await cancellationResponse.Content.ReadFromJsonAsync<CancellationStateDto>(JsonOptions);
            Assert.NotNull(state);
            Assert.True(state.Requested);
        }

        var cancelled = new
        {
            leaseId = claim.LeaseId,
            executionGrant = claim.ExecutionGrant,
            status = "cancelled",
            result = new { },
            providerRequestIds = Array.Empty<string>(),
            validationHints = new { providerCallWasStarted = false },
            redactionApplied = true
        };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await worker.SendSignedAsync(
                HttpMethod.Post,
                $"/internal/v1/jobs/{claim.JobId:D}/complete",
                cancelled);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        using var verificationScope = factory.Services.CreateScope();
        var verification = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.Equal(
            "cancelled",
            (await verification.Jobs.AsNoTracking().SingleAsync(item => item.Id == claim.JobId)).Status);
        var run = await verification.ActionRuns.AsNoTracking().SingleAsync(item => item.Id == queued.Run.Id);
        Assert.Equal("cancelled", run.Status);
        using var validation = JsonDocument.Parse(run.ValidationJson);
        Assert.Equal("notRun", validation.RootElement.GetProperty("state").GetString());
        Assert.True(await verification.MockProviderUsers
            .Where(item => item.ObjectId == queued.Target.Id)
            .Select(item => item.AccountEnabled)
            .SingleAsync());
    }

    private static async Task HeartbeatJobAsync(SignedWorkerClient worker, JobLeaseDto claim)
    {
        using var response = await worker.SendSignedAsync(
            HttpMethod.Post,
            $"/internal/v1/jobs/{claim.JobId:D}/heartbeat",
            new
            {
                leaseId = claim.LeaseId,
                executionGrant = claim.ExecutionGrant,
                progress = new
                {
                    phase = "pre-execution-authorized",
                    percentage = 15,
                    heartbeatAt = DateTimeOffset.UtcNow
                }
            });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static object Completion(JobLeaseDto claim, Guid targetId) => new
    {
        leaseId = claim.LeaseId,
        executionGrant = claim.ExecutionGrant,
        status = "succeeded",
        result = new
        {
            targetId,
            accountEnabled = false,
            status = "succeeded"
        },
        providerRequestIds = new[] { $"mock-{claim.JobId:D}" },
        validationHints = new { assertion = "accountEnabled == false" },
        redactionApplied = true
    };

    private static object Failure(JobLeaseDto claim) => new
    {
        leaseId = claim.LeaseId,
        executionGrant = claim.ExecutionGrant,
        error = new
        {
            category = "Validation",
            code = "mock.lateFailure",
            safeMessage = "Een late, veilige testfailure.",
            retryable = false,
            retryAfterSeconds = (int?)null,
            providerCode = (string?)null,
            technicalReference = "durability-test"
        },
        providerRequestIds = Array.Empty<string>(),
        redactionApplied = true
    };

    private static async Task<InternalLease> PrepareInternalLeaseAsync(
        McopWebApplicationFactory factory,
        QueuedDisable queued,
        string status,
        int attempts,
        DateTimeOffset leaseExpiresAt)
    {
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var job = await database.Jobs.SingleAsync(item => item.ActionRunId == queued.Run.Id);
        var run = await database.ActionRuns.SingleAsync(item => item.Id == queued.Run.Id);
        var target = await database.ManagedObjects.SingleAsync(item => item.Id == queued.Target.Id);
        var leaseId = Guid.NewGuid().ToString("N");
        job.JobType = "dotnetProviderOperation";
        job.Status = status;
        job.Attempts = attempts;
        job.LeaseId = leaseId;
        job.LeaseExpiresAt = leaseExpiresAt;
        job.WorkerId = "durability-test-worker";
        job.ExecutionGrantHash = null;
        job.ParametersJson = JsonSerializer.Serialize(new
        {
            actionCode = run.ActionCode,
            targetExternalId = target.ExternalId,
            targetObjectType = target.ObjectType,
            parameters = new { reason = "Durability boundary regression test" },
            expectedProviderVersion = target.ProviderVersion,
            actorId = run.ActorId
        }, JsonOptions);
        run.Status = "running";
        await database.SaveChangesAsync();
        return new InternalLease(job.Id, leaseId, target.ProviderVersion);
    }

    private static async Task<QueuedDisable> QueueDisableUserAsync(HttpClient client, string reason)
    {
        using var sessionRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/session");
        using var sessionResponse = await client.SendAsync(sessionRequest);
        sessionResponse.EnsureSuccessStatusCode();
        var csrfToken = sessionResponse.Headers.GetValues("X-CSRF-Token").Single();

        using var modeRequest = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
        {
            Content = JsonContent.Create(new { mode = "change", reason = "Durability regressietest" })
        };
        modeRequest.Headers.Add("X-CSRF-Token", csrfToken);
        using var modeResponse = await client.SendAsync(modeRequest);
        modeResponse.EnsureSuccessStatusCode();

        var search = await client.GetFromJsonAsync<ObjectCollectionDto>(
            "/api/v1/search?q=mock-user-074",
            JsonOptions);
        var target = Assert.Single(search!.Items, item => item.ExternalId == "mock-user-074");
        using var previewRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/actions/preview")
        {
            Content = JsonContent.Create(new
            {
                actionCode = McopConstants.DisableUserActionCode,
                actionVersion = McopConstants.DisableUserActionVersion,
                targetIds = new[] { target.Id },
                parameters = new { reason }
            })
        };
        previewRequest.Headers.Add("X-CSRF-Token", csrfToken);
        using var previewResponse = await client.SendAsync(previewRequest);
        previewResponse.EnsureSuccessStatusCode();
        var preview = (await previewResponse.Content.ReadFromJsonAsync<ActionPreviewDto>(JsonOptions))!;

        using var executeRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action-runs")
        {
            Content = JsonContent.Create(new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmation = new { confirmed = true }
            })
        };
        executeRequest.Headers.Add("X-CSRF-Token", csrfToken);
        executeRequest.Headers.Add("Idempotency-Key", $"durability-{Guid.NewGuid():N}");
        using var executeResponse = await client.SendAsync(executeRequest);
        Assert.Equal(HttpStatusCode.Accepted, executeResponse.StatusCode);
        var run = (await executeResponse.Content.ReadFromJsonAsync<ActionRunDto>(JsonOptions))!;
        return new QueuedDisable(run, target);
    }

    private sealed record QueuedDisable(ActionRunDto Run, ManagedObjectSummaryDto Target);

    private sealed record InternalLease(Guid JobId, string LeaseId, long ProviderVersion);
}
